#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine.Networking;

namespace Ketch.Unity
{
    // UnityWebRequest and its native file handler run on Unity's main thread.
    // A response is written to a separate candidate, never appended to the old .part by Unity.
    internal sealed class PcUnityWebRequestTransport
    {
        readonly SynchronizationContext main;
        readonly long connectTimeoutMs, readTimeoutMs;

        public PcUnityWebRequestTransport(SynchronizationContext main, long connectTimeoutMs, long readTimeoutMs)
        {
            this.main = main;
            this.connectTimeoutMs = Math.Max(1, connectTimeoutMs);
            this.readTimeoutMs = Math.Max(1, readTimeoutMs);
        }

        sealed class Reply
        {
            public long Code;
            public string Length, Range, Tag, Encoding, Error;
            public bool Success;
        }

        Task<T> OnMain<T>(Func<Task<T>> work)
        {
            var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            main.Post(async _ =>
            {
                try { result.TrySetResult(await work()); }
                catch (OperationCanceledException) { result.TrySetCanceled(); }
                catch (Exception e) { result.TrySetException(e); }
            }, null);
            return result.Task;
        }

        public async Task DownloadToStagingAsync(Uri url, string part, long length,
            Dictionary<string, string> headers, IProgress<long> progress, CancellationToken token,
            Action<long, string> accepted)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(part));
            string candidate = part + ".uwr";
            string identity = PcHttpDownloadTransport.Fingerprint(url, length);
            RecoverCandidate(part, length, identity);
            long offset = File.Exists(part) ? new FileInfo(part).Length : 0;
            var saved = offset > 0 && offset < length ? PcHttpDownloadTransport.ReadStrongTag(part + ".resume", identity) : null;
            if (saved == null) offset = 0;
            try
            {
                var reply = await OnMain(() => Send(url, UnityWebRequest.kHttpVerbGET, headers, candidate,
                    offset, length, saved?.ToString(), null, progress, token,
                    observed =>
                    {
                        // Capture only validated headers, while the separate native candidate is still being written.
                        if (!EntityTagHeaderValue.TryParse(observed.Tag, out var strong) ||
                            !PcHttpDownloadTransport.IsStrong(strong)) return false;
                        long start;
                        try { start = Validate(observed, length, offset, saved, out _); }
                        catch (InvalidDataException) { return false; }
                        WriteSmall(candidate + ".meta", identity + "\n" + start.ToString(CultureInfo.InvariantCulture) + "\n" + strong);
                        return true;
                    })).ConfigureAwait(false);
                if (reply.Code != 200 && reply.Code != 206)
                {
                    token.ThrowIfCancellationRequested();
                    throw new IOException("UnityWebRequest HTTP " + reply.Code + ": " + reply.Error);
                }

                long startOffset = Validate(reply, length, offset, saved, out var tag);
                long remaining = length - startOffset;
                long received = File.Exists(candidate) ? new FileInfo(candidate).Length : 0;
                if (received > remaining || (reply.Success && received != remaining))
                    throw new InvalidDataException("The response body does not match the expected byte count.");

                if (reply.Success || (received > 0 && PcHttpDownloadTransport.IsStrong(tag)))
                {
                    accepted?.Invoke(startOffset, reply.Tag);
                    MergeCandidate(part, candidate, identity, startOffset, tag, false);
                }
                token.ThrowIfCancellationRequested();
                if (!reply.Success) throw new IOException(reply.Error ?? "UnityWebRequest transfer failed.");
                File.Delete(part + ".resume");
            }
            catch (Exception) when (token.IsCancellationRequested && File.Exists(candidate + ".meta"))
            {
                // Some Unity versions clear response headers on Abort; the earlier validated receipt is enough.
                RecoverCandidate(part, length, identity);
                token.ThrowIfCancellationRequested();
                throw;
            }
            finally { DeleteCandidate(part); }
        }

        static long Validate(Reply reply, long length, long offset, EntityTagHeaderValue saved, out EntityTagHeaderValue tag)
        {
            if (reply.Code != 200 && reply.Code != 206) throw new InvalidDataException("Not a file response.");
            if (!string.IsNullOrEmpty(reply.Encoding) &&
                !string.Equals(reply.Encoding, "identity", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Non-identity response encoding.");
            EntityTagHeaderValue.TryParse(reply.Tag, out tag);
            if (reply.Code == 206)
            {
                if (offset == 0 || !ContentRangeHeaderValue.TryParse(reply.Range, out var range) ||
                    !string.Equals(range.Unit, "bytes", StringComparison.OrdinalIgnoreCase) ||
                    range.From != offset || range.To != length - 1 || range.Length != length ||
                    !PcHttpDownloadTransport.IsStrong(tag) || !saved.Equals(tag))
                    throw new InvalidDataException("206 response does not match requested range/ETag.");
            }
            else
            {
                if (!string.IsNullOrEmpty(reply.Range)) throw new InvalidDataException("Unexpected Content-Range on HTTP 200.");
                offset = 0;
            }
            if (!string.IsNullOrEmpty(reply.Length) &&
                (!long.TryParse(reply.Length, NumberStyles.None, CultureInfo.InvariantCulture, out long declared) ||
                    declared != length - offset))
                throw new InvalidDataException("Content-Length does not match expected response bytes.");
            return offset;
        }

        static void RecoverCandidate(string part, long length, string identity)
        {
            string candidate = part + ".uwr";
            string meta = candidate + ".meta";
            if (File.Exists(meta) && File.Exists(candidate))
            {
                string[] lines = File.ReadAllLines(meta);
                long received = new FileInfo(candidate).Length;
                if (lines.Length == 3 && lines[0] == identity &&
                    long.TryParse(lines[1], NumberStyles.None, CultureInfo.InvariantCulture, out long start) &&
                    start >= 0 && start < length && received > 0 && received <= length - start &&
                    EntityTagHeaderValue.TryParse(lines[2], out var tag) && PcHttpDownloadTransport.IsStrong(tag))
                {
                    long existing = File.Exists(part) ? new FileInfo(part).Length : 0;
                    var oldTag = PcHttpDownloadTransport.ReadStrongTag(part + ".resume", identity);
                    if (start == 0 || (existing >= start && existing <= start + received && tag.Equals(oldTag)))
                        MergeCandidate(part, candidate, identity, start, tag, true);
                }
            }
            DeleteCandidate(part);
        }

        static void MergeCandidate(string part, string candidate, string identity, long start,
            EntityTagHeaderValue tag, bool recovering)
        {
            string state = part + ".resume";
            if (start == 0)
            {
                File.Delete(state);
                if (File.Exists(part)) File.Replace(candidate, part, null);
                else File.Move(candidate, part);
                if (PcHttpDownloadTransport.IsStrong(tag)) WriteSmall(state, identity + "\n" + tag);
            }
            else
            {
                using (var output = new FileStream(part, FileMode.Open, FileAccess.Write, FileShare.None))
                using (var input = File.OpenRead(candidate))
                {
                    if (output.Length < start || (!recovering && output.Length != start))
                        throw new IOException("Staging file changed during the download.");
                    // Replay from the recorded offset rather than concatenating a candidate twice after a crash.
                    output.SetLength(start);
                    output.Position = start;
                    input.CopyTo(output);
                    output.Flush(true);
                }
            }
        }

        static void WriteSmall(string path, string text)
        {
            string temp = path + ".tmp";
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes(text);
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(true);
            }
            if (File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
        }

        internal static void DeleteCandidate(string part)
        {
            File.Delete(part + ".uwr.meta");
            File.Delete(part + ".uwr.meta.tmp");
            File.Delete(part + ".uwr");
        }

        public async Task<long> ContentLength(Uri url, Dictionary<string, string> headers, CancellationToken token)
        {
            var reply = await OnMain(() => Send(url, UnityWebRequest.kHttpVerbHEAD, headers, null,
                0, 0, null, null, null, token)).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (reply.Success && long.TryParse(reply.Length, NumberStyles.None, CultureInfo.InvariantCulture, out long length))
                return length;
            throw new InvalidDataException("Unknown resource length; set DownloadRequest.ExpectedLength.");
        }

        public async Task<bool> ContentValid(Uri url, string tag, Dictionary<string, string> headers)
        {
            if (!EntityTagHeaderValue.TryParse(tag, out var expected) || expected.Tag == "*") return false;
            var reply = await OnMain(() => Send(url, UnityWebRequest.kHttpVerbHEAD, headers, null,
                0, 0, null, tag, null, CancellationToken.None)).ConfigureAwait(false);
            return reply.Code == 304 || (reply.Code == 200 &&
                EntityTagHeaderValue.TryParse(reply.Tag, out var actual) && expected.Equals(actual));
        }

        async Task<Reply> Send(Uri uri, string method, Dictionary<string, string> headers, string file,
            long offset, long total, string resumeTag, string compareTag, IProgress<long> progress, CancellationToken token,
            Func<Reply, bool> checkpoint = null)
        {
            token.ThrowIfCancellationRequested();
            using (var request = new UnityWebRequest(uri.AbsoluteUri, method))
            {
                request.redirectLimit = 0;
                if (file != null) request.downloadHandler = new DownloadHandlerFile(file) { removeFileOnAbort = false };
                if (headers != null)
                    foreach (var h in headers)
                    {
                        PcHttpDownloadTransport.ValidateUserHeader(h.Key);
                        request.SetRequestHeader(h.Key, h.Value);
                    }
                if (resumeTag != null)
                {
                    request.SetRequestHeader("Range", "bytes=" + offset.ToString(CultureInfo.InvariantCulture) +
                        "-" + (total - 1).ToString(CultureInfo.InvariantCulture));
                    request.SetRequestHeader("If-Range", resumeTag);
                }
                if (compareTag != null) request.SetRequestHeader("If-None-Match", compareTag);
                var operation = request.SendWebRequest();
                bool overflow = false, timedOut = false, recorded = false;
                ulong lastBytes = 0;
                var idle = System.Diagnostics.Stopwatch.StartNew();
                while (!operation.isDone)
                {
                    if (token.IsCancellationRequested) { request.Abort(); break; }
                    long available = request.responseCode == 206 ? total - offset : total;
                    ulong bytes = request.downloadedBytes;
                    if (bytes != lastBytes) { lastBytes = bytes; idle.Restart(); }
                    if (idle.ElapsedMilliseconds > (request.responseCode == 0 ? connectTimeoutMs : readTimeoutMs))
                    { timedOut = true; request.Abort(); break; }
                    if (file != null && bytes > (ulong)available)
                    {
                        overflow = true; request.Abort(); break;
                    }
                    if (file != null && !recorded && bytes > 0 && checkpoint != null)
                        recorded = checkpoint(ReadHeaders(request, false));
                    if (file != null) progress?.Report((request.responseCode == 206 ? offset : 0) + (long)bytes);
                    await Task.Yield();
                }
                // Wait until Unity has closed its native writer before inspecting or moving the candidate.
                while (!operation.isDone) await Task.Yield();
                if (overflow) throw new InvalidDataException("UnityWebRequest response exceeded the allowed length.");
                return ReadHeaders(request, timedOut);
            }
        }

        static Reply ReadHeaders(UnityWebRequest request, bool timedOut) => new Reply {
            Code = request.responseCode, Success = request.result == UnityWebRequest.Result.Success,
            Length = request.GetResponseHeader("Content-Length"), Range = request.GetResponseHeader("Content-Range"),
            Tag = request.GetResponseHeader("ETag"), Encoding = request.GetResponseHeader("Content-Encoding"),
            Error = timedOut ? "UnityWebRequest timed out." : request.error
        };
    }
}
#endif
