#if UNITY_IOS && !UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using Cysharp.Threading.Tasks;

namespace Ketch.Unity
{
    public sealed partial class KetchClient
    {
        [DllImport("__Internal")] static extern IntPtr KetchIosSend(string method, string payload);
        [DllImport("__Internal")] static extern void KetchIosFree(IntPtr value);

        static string IosSend(string method, string payload)
        {
            var ptr = KetchIosSend(method, payload);
            if (ptr == IntPtr.Zero) throw new InvalidOperationException("Tiercel returned no response.");
            try
            {
                // Native strings are UTF-8 on iOS. Prefix errors separately from JSON.
                string reply = Marshal.PtrToStringAnsi(ptr);
                if (reply.StartsWith("!", StringComparison.Ordinal))
                    throw new InvalidOperationException(reply.Substring(1));
                return reply;
            }
            finally { KetchIosFree(ptr); }
        }

        static string IosValue(object arg)
        {
            if (arg == null || arg is string) return Quote((string)arg);
            if (arg is bool flag) return flag ? "true" : "false";
            if (arg is Array array) return IosArguments(array.Cast<object>().ToArray());
            return Convert.ToString(arg, CultureInfo.InvariantCulture);
        }

        static string IosArguments(object[] args) => "[" + string.Join(",", args.Select(IosValue)) + "]";

        static async UniTask<T> IosInvoke<T>(string method, Func<string,T> parse, object[] args)
        {
            if (method == "contentLength" || method == "contentValid")
                return parse(await ProbeIos(method, args));
            return parse(IosSend(method, method == "download" ? (string)args[0] : IosArguments(args)));
        }

        static readonly HttpClient Probes = new HttpClient();
        static async UniTask<string> ProbeIos(string method, object[] args)
        {
            using (var request = new HttpRequestMessage(HttpMethod.Head, (string)args[0]))
            {
                var headers = (Dictionary<string,string>)args[args.Length - 1];
                if (headers != null)
                    foreach (var field in headers) request.Headers.Add(field.Key, field.Value);
                using (var response = await Probes.SendAsync(request, HttpCompletionOption.ResponseHeadersRead))
                {
                    response.EnsureSuccessStatusCode();
                    if (method == "contentLength")
                        return "{\"length\":" + (response.Content?.Headers.ContentLength ?? -1) + "}";
                    var etag = response.Headers.ETag;
                    return "{\"valid\":" + (etag != null && etag.ToString() == (string)args[1] ? "true" : "false") + "}";
                }
            }
        }

        // Only observation depends on the Unity context. Transfers live in the native session.
        sealed class IosSubscription : IDisposable
        {
            bool disposed;
            public IosSubscription(Action<DownloadInfo[]> changed, Action<Exception> failed)
            {
                Observe(changed, failed).Forget();
            }

            async UniTask Observe(Action<DownloadInfo[]> changed, Action<Exception> failed)
            {
                await UniTask.Yield();
                string previous = null;
                try
                {
                    while (!disposed)
                    {
                        string json = IosSend("queryAll", "[]");
                        if (json != previous) changed(ParseItems(json));
                        previous = json;
                        await UniTask.Delay(300, ignoreTimeScale: true);
                    }
                }
                catch (Exception e) { disposed = true; if (failed != null) failed(e); else UnityEngine.Debug.LogException(e); }
            }

            public void Dispose() { disposed = true; }
        }
    }
}
#endif
