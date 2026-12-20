using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.Scripting;

namespace Ketch.Unity
{
    public enum DownloadStatus { QUEUED, STARTED, PROGRESS, SUCCESS, CANCELLED, FAILED, PAUSED, DEFAULT }

    [Serializable] public sealed class DownloadInfo
    {
        public int id, progress;
        public long total, downloadedBytes, resumeOffset, timeQueued, lastModified;
        public bool supportPauseResume;
        // -1 means no declared length. A zero-byte file is valid.
        public long expectedLength;
        public string expectedMd5, expectedSha256;
        public float speedInBytePerMs;
        public string url, path, fileName, tag, status, eTag, metaData, failureReason;
        public DownloadStatus Status => Enum.TryParse(status, out DownloadStatus value) ? value : DownloadStatus.DEFAULT;
    }

    [Serializable] public sealed class KetchConfig
    {
        public bool useUnityWebRequestOnWindows; // Defaults to HttpClient.
        public bool notifications = true, showSpeed = true, showSize = true, showTime = true, logs;
        public long connectTimeoutMs = 30000, readTimeoutMs = 30000;
        public string channelName = "Downloads", channelDescription = "Background downloads";
        public int importance = 2;
    }

    public sealed class DownloadRequest
    {
        public string Url, Path, FileName, Tag = "", MetaData = "";
        public bool SupportPauseResume = true;
        public long? ExpectedLength;
        public string ExpectedMd5, ExpectedSha256;
        public readonly Dictionary<string, string> Headers = new Dictionary<string, string>();
    }

    public sealed partial class KetchClient
    {
        const string Bridge = "com.ketch.unity.UnityKetchBridge";
        readonly SynchronizationContext main;
        readonly int threadId;
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
        static WindowsKetchBackend windowsShared;
        readonly WindowsKetchBackend windows;
        readonly bool useWindowsUnityWebRequest;
#endif
        readonly HashSet<Callback> pending = new HashSet<Callback>();
        [Serializable] sealed class IdResult { public int id; }
        [Serializable] sealed class ItemsResult { public DownloadInfo[] items; }
        [Serializable] sealed class LengthResult { public long length; }
        [Serializable] sealed class ValidResult { public bool valid; }

        public KetchClient(KetchConfig config = null) : this(config, null, false) { }

        internal KetchClient(KetchConfig config, string journalRoot, bool isolated)
        {
            main = SynchronizationContext.Current ?? throw new InvalidOperationException("Initialize on Unity main thread.");
            threadId = Thread.CurrentThread.ManagedThreadId;
#if UNITY_IOS && !UNITY_EDITOR
            IosSend("initialize", JsonUtility.ToJson(config ?? new KetchConfig()));
#elif UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            useWindowsUnityWebRequest = config?.useUnityWebRequestOnWindows ?? false;
            windows = isolated
                ? new WindowsKetchBackend(main, config ?? new KetchConfig(), journalRoot)
                : SharedWindows(config);
#else
            if (Application.platform != RuntimePlatform.Android)
                throw new PlatformNotSupportedException("Ketch requires Windows, Android or iOS.");
            using (var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer"))
            using (var activity = player.GetStatic<AndroidJavaObject>("currentActivity"))
            {
                if (activity == null) throw new InvalidOperationException("UnityPlayer.currentActivity is unavailable.");
                try
                {
                    using (var bridge = new AndroidJavaClass(Bridge))
                    {
                        bridge.CallStatic("initialize", activity, JsonUtility.ToJson(config ?? new KetchConfig()));
                    }
                }
                catch (AndroidJavaException e)
                {
                    throw new InvalidOperationException("Failed to initialize " + Bridge + " from :ketch. " + e.Message, e);
                }
            }
#endif
        }

#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
        WindowsKetchBackend SharedWindows(KetchConfig config) =>
            windowsShared ?? (windowsShared = new WindowsKetchBackend(main, config ?? new KetchConfig(),
                System.IO.Path.Combine(Application.persistentDataPath, "KetchWindows", "v1")));
#endif

        void CheckThread()
        {
            if (Thread.CurrentThread.ManagedThreadId != threadId)
                throw new InvalidOperationException("Call Ketch on Unity main thread.");
        }

        void Call(string method, params object[] args)
        {
            CheckThread();
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            windows.Control(method, args);
#elif UNITY_IOS && !UNITY_EDITOR
            IosSend(method, IosArguments(args));
#else
            using (var bridge = new AndroidJavaClass(Bridge)) bridge.CallStatic(method, args);
#endif
        }

        [Preserve] sealed class Callback : AndroidJavaProxy
        {
            readonly Action<string, Exception> complete;
            public Callback(Action<string, Exception> complete) : base(Bridge + "$Callback") { this.complete = complete; }
            [Preserve] public void onSuccess(string json) => complete(json, null);
            [Preserve] public void onError(string message) => complete(null, new InvalidOperationException(message));
        }

        UniTask<T> Invoke<T>(string method, Func<string,T> parse, params object[] args)
        {
            if (Thread.CurrentThread.ManagedThreadId != threadId)
                throw new InvalidOperationException("Call Ketch on Unity main thread.");
#if UNITY_IOS && !UNITY_EDITOR
            return IosInvoke(method, parse, args);
#else
            var tcs = new UniTaskCompletionSource<T>();
            Callback cb = null;
            cb = new Callback((json, error) => main.Post(_ =>
            {
                if (!pending.Remove(cb)) return;
                if (error != null) { tcs.TrySetException(error); return; }
                try { tcs.TrySetResult(parse(json)); } catch (Exception e) { tcs.TrySetException(e); }
            }, null));
            pending.Add(cb);
            var all = new object[args.Length + 1];
            Array.Copy(args, all, args.Length);
            all[args.Length] = cb;
            try { Call(method, all); }
            catch (Exception e) { pending.Remove(cb); tcs.TrySetException(e); }
            return tcs.Task;
#endif
        }

        static string Quote(string value)
        {
            if (value == null) return "null";
            var b = new System.Text.StringBuilder();
            b.Append('"');
            foreach (char c in value)
            {
                if (c == '"' || c == '\\') { b.Append('\\'); b.Append(c); }
                else if (c < 32) b.Append("\\u").Append(((int)c).ToString("x4"));
                else b.Append(c);
            }
            return b.Append('"').ToString();
        }
        static string HeaderJson(Dictionary<string,string> headers)
        {
            var fields = new List<string>();
            if (headers != null) foreach (var pair in headers) fields.Add(Quote(pair.Key) + ":" + Quote(pair.Value));
            return "{" + string.Join(",", fields) + "}";
        }
        public UniTask<int> DownloadAsync(DownloadRequest r)
        {
            if (r == null) throw new ArgumentNullException(nameof(r));
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            {
                CheckThread();
                try { return UniTask.FromResult(windows.Enqueue(r, useWindowsUnityWebRequest)); }
                catch (Exception e) { return UniTask.FromException<int>(e); }
            }
#else
            var json = "{\"url\":" + Quote(r.Url) + ",\"path\":" + Quote(r.Path)
                + ",\"fileName\":" + Quote(r.FileName) + ",\"tag\":" + Quote(r.Tag)
                + ",\"metaData\":" + Quote(r.MetaData) + ",\"headers\":" + HeaderJson(r.Headers)
                + ",\"supportPauseResume\":" + (r.SupportPauseResume ? "true" : "false")
                + ",\"expectedLength\":" + (r.ExpectedLength?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null")
                + ",\"expectedMd5\":" + Quote(r.ExpectedMd5) + ",\"expectedSha256\":" + Quote(r.ExpectedSha256) + "}";
            return Invoke("download", s => JsonUtility.FromJson<IdResult>(s).id, json);
#endif
        }

        public void Pause(int id) => Call("pause", id);
        public void Resume(int id) => Call("resume", id);
        public UniTask<DownloadInfo> PauseAsync(int id) => ControlAsync("pause", id);
        public UniTask<DownloadInfo> ResumeAsync(int id) => ControlAsync("resume", id);
        public UniTask<DownloadInfo> CancelAsync(int id) => ControlAsync("cancel", id);
        public UniTask<DownloadInfo> RetryAsync(int id) => ControlAsync("retry", id);
        public async UniTask ClearAsync(int id, bool deleteFile = false)
        {
            await ControlAsync("clear", id, deleteFile);
        }

        public async UniTask ReconcileAsync()
        {
            CheckThread();
            await QueryAllAsync();
        }

        async UniTask<DownloadInfo> ControlAsync(string command, int id, bool deleteFile = false)
        {
            CheckThread();
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            return await windows.ControlAndWait(command, id, deleteFile);
#else
            // The mobile bridges acknowledge commands through their observable state.
            var before = await QueryAsync(id);
            if (before == null) return null;
            if (command == "retry" && before.Status != DownloadStatus.FAILED &&
                before.Status != DownloadStatus.CANCELLED) return before;
            if (command == "clear") Clear(id, deleteFile);
            else Call(command, id);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                var current = await QueryAsync(id);
                if (current == null) return null;
                var status = current.Status;
                if (command == "pause" && (status == DownloadStatus.PAUSED || IsTerminal(status))) return current;
                if (command == "cancel" && IsTerminal(status)) return current;
                if (command == "resume" && status != DownloadStatus.PAUSED) return current;
                if (command == "retry" && (status != before.Status || current.lastModified != before.lastModified ||
                    (status != DownloadStatus.FAILED && status != DownloadStatus.CANCELLED))) return current;
                if (clock.ElapsedMilliseconds >= 30000)
                    throw new TimeoutException($"No confirmation for {command} on download {id}.");
                await UniTask.Delay(100, ignoreTimeScale: true);
            }
#endif
        }

        static bool IsTerminal(DownloadStatus status) => status == DownloadStatus.SUCCESS ||
            status == DownloadStatus.FAILED || status == DownloadStatus.CANCELLED;

        public void Cancel(int id) => Call("cancel", id);
        public void Retry(int id) => Call("retry", id);
        public void Pause(string tag) => Call("pauseTag", tag);
        public void Resume(string tag) => Call("resumeTag", tag);
        public void Cancel(string tag) => Call("cancelTag", tag);
        public void Retry(string tag) => Call("retryTag", tag);
        public void PauseAll() => Call("pauseAll");
        public void ResumeAll() => Call("resumeAll");
        public void CancelAll() => Call("cancelAll");
        public void RetryAll() => Call("retryAll");
        public void Clear(int id, bool deleteFile = true) => Call("clear", id, deleteFile);
        public void Clear(string tag, bool deleteFile = true) => Call("clearTag", tag, deleteFile);
        public void ClearBefore(long unixMs, bool deleteFile = true) => Call("clearBefore", unixMs, deleteFile);
        public void ClearAll(bool deleteFile = true) => Call("clearAll", deleteFile);
        static DownloadInfo[] ParseItems(string s) => JsonUtility.FromJson<ItemsResult>(s).items;
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
        UniTask<T> WindowsResult<T>(Func<T> action)
        {
            CheckThread();
            return UniTask.FromResult(action());
        }

        public UniTask<DownloadInfo[]> QueryAllAsync() => WindowsResult(() => windows.Snapshot());
        public UniTask<DownloadInfo> QueryAsync(int id) => WindowsResult(() => windows.Find(id));
        public UniTask<DownloadInfo[]> QueryAsync(string tag) => WindowsResult(() => windows.Snapshot(x => x.tag == (tag ?? "")));
        public UniTask<DownloadInfo[]> QueryAsync(DownloadStatus status) => WindowsResult(() => windows.Snapshot(x => x.Status == status));
        public UniTask<DownloadInfo[]> QueryAsync(int[] ids) => WindowsResult(() => windows.Snapshot(x => ids.Contains(x.id)));
        public UniTask<DownloadInfo[]> QueryAsync(string[] tags) => WindowsResult(() => windows.Snapshot(x => tags.Contains(x.tag)));
        public UniTask<DownloadInfo[]> QueryAsync(DownloadStatus[] statuses) => WindowsResult(() => windows.Snapshot(x => statuses.Contains(x.Status)));

#else
        public UniTask<DownloadInfo[]> QueryAllAsync() => Invoke("queryAll", ParseItems);
        public UniTask<DownloadInfo> QueryAsync(int id) => Invoke("queryId", s => s == "null" ? null : JsonUtility.FromJson<DownloadInfo>(s), id);
        public UniTask<DownloadInfo[]> QueryAsync(string tag) => Invoke("queryTag", ParseItems, tag);
        public UniTask<DownloadInfo[]> QueryAsync(DownloadStatus status) => Invoke("queryStatus", ParseItems, status.ToString());
        public UniTask<DownloadInfo[]> QueryAsync(int[] ids) => Invoke("queryIds", ParseItems, (object)ids);
        public UniTask<DownloadInfo[]> QueryAsync(string[] tags) => Invoke("queryTags", ParseItems, (object)tags);
        public UniTask<DownloadInfo[]> QueryAsync(DownloadStatus[] statuses) => Invoke("queryStatuses", ParseItems, (object)Array.ConvertAll(statuses, x => x.ToString()));
#endif
        static object ProbeHeaders(Dictionary<string,string> headers)
        {
#if UNITY_IOS && !UNITY_EDITOR
            return headers;
#else
            return HeaderJson(headers);
#endif
        }

        public async UniTask<long> ContentLengthAsync(string url, Dictionary<string,string> headers = null)
        {
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            CheckThread();
            return await windows.ContentLength(url, headers, useWindowsUnityWebRequest);
#else
            return await Invoke("contentLength", x => JsonUtility.FromJson<LengthResult>(x).length, url, ProbeHeaders(headers));
#endif
        }

        public async UniTask<bool> ContentValidAsync(string url, string etag, Dictionary<string,string> headers = null)
        {
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            CheckThread();
            return await windows.ContentValid(url, etag, headers, useWindowsUnityWebRequest);
#else
            return await Invoke("contentValid", x => JsonUtility.FromJson<ValidResult>(x).valid, url, etag, ProbeHeaders(headers));
#endif
        }

        // Emits complete download snapshots, including the initial state.
        // Dispose on the Unity main thread to stop observation, not downloads.
        public IDisposable SubscribeAll(Action<DownloadInfo[]> onChanged, Action<Exception> onError = null)
        {
            if (onChanged == null) throw new ArgumentNullException(nameof(onChanged));
            if (Thread.CurrentThread.ManagedThreadId != threadId)
                throw new InvalidOperationException("Subscribe on Unity main thread.");
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            return windows.Subscribe(onChanged, onError);
#elif UNITY_IOS && !UNITY_EDITOR
            return new IosSubscription(onChanged, onError);
#else
            var subscription = new Subscription(this, onChanged, onError);
            subscription.Start();
            return subscription;
#endif
        }

        sealed class Subscription : IDisposable
        {
            readonly KetchClient owner;
            readonly Action<DownloadInfo[]> changed;
            readonly Action<Exception> failed;
            Callback callback;
            long token;
            bool disposed;
            public Subscription(KetchClient owner, Action<DownloadInfo[]> changed, Action<Exception> failed)
            { this.owner = owner; this.changed = changed; this.failed = failed; }

            public void Start()
            {
                callback = new Callback((json, error) => owner.main.Post(_ =>
                {
                    if (disposed) return;
                    if (error != null)
                    {
                        Dispose();
                        failed?.Invoke(error);
                        return;
                    }
                    DownloadInfo[] items;
                    try { items = ParseItems(json); }
                    catch (Exception e) { Dispose(); failed?.Invoke(e); return; }
                    changed(items);
                }, null));
                owner.pending.Add(callback);
                try
                {
                    using (var bridge = new AndroidJavaClass(Bridge))
                        token = bridge.CallStatic<long>("subscribeAll", callback);
                }
                catch { owner.pending.Remove(callback); throw; }
            }

            public void Dispose()
            {
                if (disposed) return;
                if (Thread.CurrentThread.ManagedThreadId != owner.threadId)
                    throw new InvalidOperationException("Dispose on Unity main thread.");
                disposed = true;
                try { owner.Call("unsubscribe", token); }
                finally { owner.pending.Remove(callback); callback = null; }
            }
        }
    }
}
