#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Ketch.Unity
{
    // Scheduler state and final publication belong to the Unity main thread.
    internal sealed partial class WindowsKetchBackend
    {
        const int MaxConcurrent = 3;
        readonly SynchronizationContext main;
        readonly HttpClient client;
        readonly PcHttpDownloadTransport transport;
        readonly PcUnityWebRequestTransport unityTransport;
        readonly Dictionary<int, Job> jobs = new Dictionary<int, Job>();
        readonly Dictionary<string, int> published = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        Action changed;
        bool notificationPending;
        int nextId, running;

        enum Command { Pause, Resume, Cancel, Retry, Clear }

        sealed class Job
        {
            public DownloadInfo Info;
            public Dictionary<string, string> Headers;
            public Uri Url;
            public string Destination, Stage, Md5, Sha;
            public long? ExpectedLength;
            public long Bytes;
            public bool UseUwr, CanPause, Hidden, Delete, DiscardStage, Restart;
            public TaskCompletionSource<bool> Drained;
            public CancellationTokenSource Run;
        }

        public WindowsKetchBackend(SynchronizationContext main, KetchConfig config, string journalRoot = null, HttpClient testClient = null)
        {
            this.main = main;
            client = testClient ?? new HttpClient(new HttpClientHandler {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.None
            });
            if (testClient == null) client.Timeout = TimeSpan.FromMilliseconds(Math.Max(1, Math.Min(int.MaxValue, config.connectTimeoutMs)));
            unityTransport = new PcUnityWebRequestTransport(main, config.connectTimeoutMs, config.readTimeoutMs);
            transport = new PcHttpDownloadTransport(client, (int)Math.Max(1, Math.Min(int.MaxValue, config.readTimeoutMs)));
            if (journalRoot != null)
            {
                journal = new WindowsKetchJournal(journalRoot);
                try { Restore(); }
                catch { journal.Dispose(); throw; }
                Pump();
            }
        }

        static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        static void Set(Job job, DownloadStatus status, string error = null)
        {
            job.Info.status = status.ToString();
            job.Info.failureReason = error;
            job.Info.lastModified = Now();
            if (status != DownloadStatus.PROGRESS) job.Info.speedInBytePerMs = 0;
        }

        public int Enqueue(DownloadRequest request, bool useUwr)
        {
            CheckJournal();
            if (request == null) throw new ArgumentNullException(nameof(request));
            var url = WebUri(request.Url);
            if (request.ExpectedLength < 0) throw new ArgumentOutOfRangeException(nameof(request.ExpectedLength));
            string name = request.FileName;
            if (string.IsNullOrWhiteSpace(name) || name == "." || name == ".." ||
                name.IndexOfAny(new[] { '/', '\\', ':', '*', '?', '"', '<', '>', '|' }) != -1 ||
                name.IndexOfAny(Path.GetInvalidFileNameChars()) != -1 || name.EndsWith(".") || name.EndsWith(" "))
                throw new ArgumentException("FileName must be a single Windows file name.", nameof(request));
            string dir = Path.GetFullPath(request.Path);
            string destination = Path.Combine(dir, name);
            if (jobs.Values.Any(j => SamePath(j.Destination, destination) && (j.Run != null || IsPending(j.Info.Status))))
                throw new InvalidOperationException("A download already owns this destination. Cancel it and wait for it to stop.");

            string md5 = NormalizeHash(request.ExpectedMd5, 32);
            string sha = NormalizeHash(request.ExpectedSha256, 64);
            var id = checked(++nextId);
            string identity = HashText(name + "\n" + url.AbsoluteUri + "\n" +
                request.ExpectedLength?.ToString(CultureInfo.InvariantCulture) + "\n" + md5 + "\n" + sha);
            var job = new Job {
                Url = url, Destination = destination, ExpectedLength = request.ExpectedLength,
                Headers = new Dictionary<string, string>(request.Headers, StringComparer.OrdinalIgnoreCase),
                Stage = Path.Combine(dir, ".ketch-" + identity + ".part"),
                UseUwr = useUwr, Md5 = md5, Sha = sha, CanPause = request.SupportPauseResume,
                Info = new DownloadInfo { id = id, url = request.Url, path = dir, fileName = name,
                    tag = request.Tag ?? "", metaData = request.MetaData, total = request.ExpectedLength ?? -1, timeQueued = Now(),
                    expectedLength = request.ExpectedLength ?? -1, expectedMd5 = md5, expectedSha256 = sha, supportPauseResume = request.SupportPauseResume }
            };
            Set(job, DownloadStatus.QUEUED);
            jobs.Add(id, job);
            Persist();
            Notify();
            Pump();
            return id;
        }

        static bool IsPending(DownloadStatus status) =>
            status == DownloadStatus.QUEUED || status == DownloadStatus.STARTED ||
            status == DownloadStatus.PROGRESS || status == DownloadStatus.PAUSED;

        void Pump()
        {
            if (journalFault != null) return;
            foreach (Job job in jobs.Values.OrderBy(j => j.Info.id).ToArray())
            {
                if (running >= MaxConcurrent) break;
                if (job.Hidden || job.Run != null || job.Info.Status != DownloadStatus.QUEUED) continue;
                if (jobs.Values.Any(j => j != job && j.Run != null && SamePath(j.Destination, job.Destination))) continue;
                running++;
                var run = new CancellationTokenSource();
                job.Run = run;
                job.Drained = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Set(job, DownloadStatus.STARTED);
                bool restart = job.Restart || !job.CanPause;
                job.Restart = false;
                Notify();
                _ = Task.Run(() => Transfer(job, run, restart));
            }
        }

        async Task Transfer(Job job, CancellationTokenSource run, bool restart)
        {
            Exception error = null;
            long length = -1;
            try
            {
                CancellationToken token = run.Token;
                token.ThrowIfCancellationRequested();
                if (restart) DeleteStage(job);
                length = job.ExpectedLength ?? await (job.UseUwr ? unityTransport.ContentLength(job.Url, job.Headers, token) : ProbeLength(job.Url, job.Headers, token)).ConfigureAwait(false);
                long total = length;
                var progress = new TransferProgress(n => main.Post(_ => Report(job, run, n, total), null));
                Action<long, string> accept =
                    (offset, tag) => main.Post(_ => {
                        if (job.Run == run && !run.IsCancellationRequested)
                        {
                            job.Info.resumeOffset = offset;
                            job.Info.eTag = tag;
                            job.Bytes = offset;
                        }
                    }, null);
                if (job.UseUwr) await unityTransport.DownloadToStagingAsync(job.Url, job.Stage, length, job.Headers, progress, token, accept).ConfigureAwait(false);
                else await transport.DownloadToStagingAsync(job.Url, job.Stage, length, job.Headers, progress, token, accept).ConfigureAwait(false);
                try { CheckFile(job, length, token); }
                catch (InvalidDataException) { DeleteStage(job); throw; }
                token.ThrowIfCancellationRequested();
            }
            catch (Exception e) { error = e; }
            main.Post(_ => Finish(job, run, length, error), null);
        }

        void Report(Job job, CancellationTokenSource run, long bytes, long total)
        {
            if (job.Run != run || run.IsCancellationRequested || job.Hidden) return;
            long now = Now();
            long elapsed = Math.Max(1, now - job.Info.lastModified);
            float speed = (float)Math.Max(0, bytes - job.Bytes) / elapsed;
            job.Bytes = bytes;
            job.Info.downloadedBytes = bytes;
            job.Info.total = total;
            job.Info.progress = total > 0 ? (int)Math.Min(99, bytes * 100.0 / total) : 0;
            Set(job, DownloadStatus.PROGRESS);
            job.Info.speedInBytePerMs = speed;
            Notify();
        }

        void Finish(Job job, CancellationTokenSource run, long length, Exception error)
        {
            if (job.Run != run) return;
            job.Run = null;
            var drained = job.Drained;
            job.Drained = null;
            running--;
            bool stopped = run.IsCancellationRequested;
            run.Dispose();
            if (!stopped && !job.Hidden && journalFault == null)
            {
                try
                {
                    if (error != null) throw error;
                    if (File.Exists(job.Destination)) File.Replace(job.Stage, job.Destination, null);
                    else File.Move(job.Stage, job.Destination);
                    published[job.Destination] = job.Info.id;
                    job.Info.progress = 100;
                    job.Info.downloadedBytes = length;
                    job.Info.total = length;
                    Set(job, DownloadStatus.SUCCESS);
                }
                catch (Exception e) { job.Restart |= e is InvalidDataException; Set(job, DownloadStatus.FAILED, e.Message); }
            }
            if (job.Hidden || job.Info.Status == DownloadStatus.CANCELLED)
            {
                try { Cleanup(job); }
                catch (Exception e) { if (!job.Hidden) Set(job, DownloadStatus.CANCELLED, e.Message); }
            }
            if (job.Hidden) jobs.Remove(job.Info.id);
            try
            {
                if (journalFault == null) Persist();
                drained.TrySetResult(true);
            }
            catch (Exception e)
            {
                Set(job, DownloadStatus.FAILED, "Cannot save Windows download state.");
                drained.TrySetException(e);
                UnityEngine.Debug.LogError("Ketch: could not commit Windows download state.");
            }
            Notify();
            Pump();
        }

        public async Task<DownloadInfo> ControlAndWait(string method, int id, bool deleteFile = false)
        {
            jobs.TryGetValue(id, out Job job);
            Task wait = job?.Drained?.Task;
            Control(method, method == "clear" ? new object[] { id, deleteFile } : new object[] { id });
            if (wait != null && (method == "pause" || method == "cancel" || method == "clear"))
                await wait;
            return Find(id);
        }

        public void Control(string method, object[] args)
        {
            CheckJournal();
            string suffix;
            Command cmd;
            if (method.StartsWith("pause", StringComparison.Ordinal)) { cmd = Command.Pause; suffix = method.Substring(5); }
            else if (method.StartsWith("resume", StringComparison.Ordinal)) { cmd = Command.Resume; suffix = method.Substring(6); }
            else if (method.StartsWith("cancel", StringComparison.Ordinal)) { cmd = Command.Cancel; suffix = method.Substring(6); }
            else if (method.StartsWith("retry", StringComparison.Ordinal)) { cmd = Command.Retry; suffix = method.Substring(5); }
            else if (method.StartsWith("clear", StringComparison.Ordinal)) { cmd = Command.Clear; suffix = method.Substring(5); }
            else throw new NotSupportedException(method);

            Func<Job, bool> filter;
            switch (suffix)
            {
                case "": filter = j => j.Info.id == (int)args[0]; break;
                case "Tag": filter = j => j.Info.tag == ((string)args[0] ?? ""); break;
                case "Before": filter = j => j.Info.lastModified < (long)args[0]; break;
                case "All": filter = _ => true; break;
                default: throw new NotSupportedException(method);
            }
            bool delete = cmd == Command.Clear && (bool)args[args.Length - 1];
            foreach (Job job in jobs.Values.Where(j => !j.Hidden && filter(j)).OrderByDescending(j => j.Info.id).ToArray())
            {
                var status = job.Info.Status;
                switch (cmd)
                {
                    case Command.Pause:
                        if (!job.CanPause || !IsPending(status) || status == DownloadStatus.PAUSED) continue;
                        Set(job, DownloadStatus.PAUSED);
                        Persist();
                        job.Run?.Cancel();
                        break;
                    case Command.Resume:
                    case Command.Retry:
                        if (cmd == Command.Resume ? status != DownloadStatus.PAUSED :
                            status != DownloadStatus.FAILED && status != DownloadStatus.CANCELLED) continue;
                        if (jobs.Values.Any(j => j != job && SamePath(j.Destination, job.Destination) &&
                            (j.Info.id > job.Info.id || j.Run != null || IsPending(j.Info.Status)))) continue;
                        job.Restart |= status == DownloadStatus.CANCELLED;
                        Set(job, DownloadStatus.QUEUED);
                        break;
                    case Command.Cancel:
                        if (!IsPending(status) && status != DownloadStatus.FAILED) continue;
                        Set(job, DownloadStatus.CANCELLED);
                        job.Delete = true;
                        Persist();
                        job.Run?.Cancel();
                        if (job.Run == null) Cleanup(job);
                        break;
                    case Command.Clear:
                        job.Delete = delete;
                        job.DiscardStage = true;
                        job.Hidden = true;
                        Persist();
                        job.Run?.Cancel();
                        if (job.Run == null) { Cleanup(job); jobs.Remove(job.Info.id); }

                        break;
                }
            }
            Persist();
            Notify();
            Pump();
        }

        static bool SamePath(string a, string b) => StringComparer.OrdinalIgnoreCase.Equals(a, b);

        void Cleanup(Job job)
        {
            if (!job.Delete && !job.DiscardStage) return;
            if (!jobs.Values.Any(j => j != job && j.Info.id > job.Info.id && SamePath(j.Stage, job.Stage)))
                DeleteStage(job);
            if (job.Delete && published.TryGetValue(job.Destination, out int id) && id == job.Info.id)
            {
                File.Delete(job.Destination);
                published.Remove(job.Destination);
            }
        }

        static void DeleteStage(Job job)
        {
            File.Delete(job.Stage + ".resume");
            File.Delete(job.Stage);
            PcUnityWebRequestTransport.DeleteCandidate(job.Stage);
        }

        public DownloadInfo[] Snapshot(Func<DownloadInfo, bool> filter = null) =>
            jobs.Values.Where(j => !j.Hidden && (filter == null || filter(j.Info)))
                .OrderBy(j => j.Info.id).Select(j => Copy(j.Info)).ToArray();

        public DownloadInfo Find(int id) =>
            jobs.TryGetValue(id, out Job job) && !job.Hidden ? Copy(job.Info) : null;

        static DownloadInfo Copy(DownloadInfo x) => new DownloadInfo {
            id = x.id, progress = x.progress, total = x.total, timeQueued = x.timeQueued, lastModified = x.lastModified,
            downloadedBytes = x.downloadedBytes, resumeOffset = x.resumeOffset, supportPauseResume = x.supportPauseResume,
            expectedLength = x.expectedLength, expectedMd5 = x.expectedMd5, expectedSha256 = x.expectedSha256,
            speedInBytePerMs = x.speedInBytePerMs, url = x.url, path = x.path, fileName = x.fileName,
            tag = x.tag, status = x.status, eTag = x.eTag, metaData = x.metaData, failureReason = x.failureReason
        };

        public IDisposable Subscribe(Action<DownloadInfo[]> update, Action<Exception> fail)
        {
            var subscription = new Subscription(() => update(Snapshot()), fail, this);
            changed += subscription.Emit;
            main.Post(_ => subscription.Emit(), null);
            return subscription;
        }

        void Notify()
        {
            if (notificationPending || changed == null) return;
            notificationPending = true;
            main.Post(_ => { notificationPending = false; changed?.Invoke(); }, null);
        }

        sealed class Subscription : IDisposable
        {
            readonly Action update;
            readonly Action<Exception> fail;
            WindowsKetchBackend owner;
            public Subscription(Action update, Action<Exception> fail, WindowsKetchBackend owner)
            { this.update = update; this.fail = fail; this.owner = owner; }
            public void Emit()
            {
                if (owner == null) return;
                try { update(); }
                catch (Exception e) { Dispose(); fail?.Invoke(e); }
            }
            public void Dispose()
            {
                if (owner == null) return;
                owner.changed -= Emit;
                owner = null;
            }
        }

        sealed class TransferProgress : IProgress<long>
        {
            readonly Action<long> callback;
            readonly Stopwatch watch = Stopwatch.StartNew();
            long last = -100;
            public TransferProgress(Action<long> callback) { this.callback = callback; }
            public void Report(long n)
            {
                long now = watch.ElapsedMilliseconds;
                if (now - last < 100) return;
                last = now;
                callback(n);
            }
        }

        public Task<long> ContentLength(string url, Dictionary<string, string> headers, bool useUwr) =>
            useUwr ? unityTransport.ContentLength(WebUri(url), headers, CancellationToken.None)
                   : ProbeLength(WebUri(url), headers, CancellationToken.None);

        async Task<long> ProbeLength(Uri url, Dictionary<string, string> headers, CancellationToken token)
        {
            using (var response = await Probe(HttpMethod.Head, url, headers, null, token).ConfigureAwait(false))
            {
                if (response.IsSuccessStatusCode && response.Content.Headers.ContentLength is long length)
                    return length;
            }
            using (var response = await Probe(HttpMethod.Get, url, headers, null, token).ConfigureAwait(false))
            {
                if (response.StatusCode == HttpStatusCode.OK && response.Content.Headers.ContentLength is long length)
                    return length;
                throw new InvalidDataException("Unknown resource length; set DownloadRequest.ExpectedLength.");
            }
        }

        public async Task<bool> ContentValid(string url, string tag, Dictionary<string, string> headers, bool useUwr)
        {
            if (useUwr) return await unityTransport.ContentValid(WebUri(url), tag, headers).ConfigureAwait(false);
            if (!EntityTagHeaderValue.TryParse(tag, out var expected) || expected.Tag == "*") return false;
            using (var response = await Probe(HttpMethod.Get, WebUri(url), headers, expected, CancellationToken.None).ConfigureAwait(false))
                return response.StatusCode == HttpStatusCode.NotModified ||
                    (response.StatusCode == HttpStatusCode.OK && expected.Equals(response.Headers.ETag));
        }

        async Task<HttpResponseMessage> Probe(HttpMethod method, Uri url, Dictionary<string, string> headers,
            EntityTagHeaderValue tag, CancellationToken token)
        {
            using (var request = new HttpRequestMessage(method, url))
            {
                PcHttpDownloadTransport.ApplyHeaders(request, headers);
                if (tag != null) request.Headers.IfNoneMatch.Add(tag);
                return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            }
        }

        static Uri WebUri(string value)
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                throw new ArgumentException("An absolute HTTP(S) URI is required.", nameof(value));
            return uri;
        }

        static string NormalizeHash(string value, int digits)
        {
            if (string.IsNullOrEmpty(value)) return null;
            if (value.Length != digits || !value.All(Uri.IsHexDigit)) throw new ArgumentException("Invalid expected hash.");
            return value.ToLowerInvariant();
        }

        static string Hex(byte[] bytes) => BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
        static string HashText(string text)
        {
            using (var hash = SHA256.Create()) return Hex(hash.ComputeHash(Encoding.UTF8.GetBytes(text)));
        }

        static void CheckFile(Job job, long length, CancellationToken token)
        {
            using (var file = File.OpenRead(job.Stage))
            using (var md5 = job.Md5 == null ? null : MD5.Create())
            using (var sha = job.Sha == null ? null : SHA256.Create())
            {
                if (file.Length != length) throw new InvalidDataException("Downloaded file length mismatch.");
                if (md5 == null && sha == null) return;
                var buffer = new byte[64 * 1024];
                int count;
                while ((count = file.Read(buffer, 0, buffer.Length)) != 0)
                {
                    token.ThrowIfCancellationRequested();
                    md5?.TransformBlock(buffer, 0, count, null, 0);
                    sha?.TransformBlock(buffer, 0, count, null, 0);
                }
                md5?.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                sha?.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                if ((md5 != null && Hex(md5.Hash) != job.Md5) || (sha != null && Hex(sha.Hash) != job.Sha))
                    throw new InvalidDataException("Downloaded file hash mismatch.");
            }
        }
    }
}
#endif
