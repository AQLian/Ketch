using System;
using System.IO;
using UnityEngine;
using Ketch.Unity;
using Cysharp.Threading.Tasks;

public sealed class CloudflareDownloadDemo : MonoBehaviour
{
    const string Endpoint = "https://speed.cloudflare.com/__down?bytes=";
    KetchClient client;
    IDisposable subscription;
    DownloadInfo[] items = Array.Empty<DownloadInfo>();
    string message = "";
    Vector2 scroll;
    bool busy;

    void Start()
    {
        if (Application.platform != RuntimePlatform.Android && Application.platform != RuntimePlatform.IPhonePlayer &&
            Application.platform != RuntimePlatform.WindowsEditor && Application.platform != RuntimePlatform.WindowsPlayer)
        {
            message = "Run on Windows, Android or iOS.";
            return;
        }
        try {
            if (Application.platform == RuntimePlatform.Android)
            using (var version = new AndroidJavaClass("android.os.Build$VERSION"))
                if (version.GetStatic<int>("SDK_INT") >= 33 &&
                    !UnityEngine.Android.Permission.HasUserAuthorizedPermission("android.permission.POST_NOTIFICATIONS"))
                    UnityEngine.Android.Permission.RequestUserPermission("android.permission.POST_NOTIFICATIONS");
            client = new KetchClient();
            subscription = client.SubscribeAll(x => items = x ?? Array.Empty<DownloadInfo>(), e => message = e.Message);
        } catch (Exception e) { message = e.ToString(); }
    }

    async UniTask StartDownloads(int count, long bytes, bool wrongLength = false)
    {
        if (busy || client == null) return;
        busy = true;
        try {
            var dir = Path.Combine(Application.persistentDataPath, "KetchTests");
            Directory.CreateDirectory(dir);
            for (int i = 0; i < count; i++) {
                var id = await client.DownloadAsync(new DownloadRequest {
                    Url = Endpoint + bytes + (Application.platform == RuntimePlatform.IPhonePlayer ? "&job=" + Guid.NewGuid().ToString("N") : ""),
                    Path = dir,
                    FileName = Guid.NewGuid().ToString("N") + ".bin",
                    Tag = "cloudflare-test",
                    ExpectedLength = bytes + (wrongLength ? 1 : 0)
                });
                message = "Queued " + id;
            }
        } catch (Exception e) { message = e.ToString(); }
        finally { busy = false; }
    }

    void OnGUI()
    {
        GUILayout.BeginArea(new Rect(10, 10, Screen.width - 20, Screen.height - 20));
        GUI.skin.label.wordWrap = true;
        GUI.skin.label.fontSize = Mathf.Max(16, Screen.width / 38);
        GUI.skin.button.fontSize = Mathf.Max(16, Screen.width / 42);
        GUILayout.Label("Ketch / Cloudflare download test");
        GUILayout.Label("Endpoint: " + Endpoint);
        GUILayout.Label(message);
        if (client != null) {
            if (GUILayout.Button("Download 1 MB")) StartDownloads(1, 1000000).Forget();
            if (GUILayout.Button("Download 3 x 10 MB")) StartDownloads(3, 10000000).Forget();
            if (GUILayout.Button("Download 100 MB (pause/background test)")) StartDownloads(1, 100000000).Forget();
            if (GUILayout.Button("Reject wrong expected length")) StartDownloads(1, 1000000, true).Forget();
            scroll = GUILayout.BeginScrollView(scroll);
            foreach (var item in items) {
                if (item == null || item.tag != "cloudflare-test") continue;
                GUILayout.Label(item.id + " " + item.status + " " + item.progress + "% " + item.failureReason);
                GUILayout.Label("URL: " + item.url);
                GUILayout.Label("Total: " + item.total + " bytes | Approx. downloaded: " +
                    (long)(item.total * (Mathf.Clamp(item.progress, 0, 100) / 100.0)) + " bytes");
                GUILayout.Label("Speed: " + (item.speedInBytePerMs * 1000 / 1024).ToString("F1") + " KiB/s");
                var bar = GUILayoutUtility.GetRect(1, 24, GUILayout.ExpandWidth(true));
                GUI.Box(bar, "");
                GUI.Box(new Rect(bar.x, bar.y, bar.width * Mathf.Clamp01(item.progress / 100f), bar.height), "");
                GUI.Label(bar, item.progress + "%");
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("Pause")) client.Pause(item.id);
                if (GUILayout.Button("Resume")) client.Resume(item.id);
                if (GUILayout.Button("Cancel")) client.Cancel(item.id);
                if (GUILayout.Button("Retry")) client.Retry(item.id);
                GUILayout.EndHorizontal();
                if (item.Status == DownloadStatus.SUCCESS) {
                    var file = new FileInfo(Path.Combine(item.path, item.fileName));
                    GUILayout.Label(file.Exists ? "Actual bytes: " + file.Length : "Missing file");
                }
            }
            GUILayout.EndScrollView();
        }
        GUILayout.EndArea();
    }
    void OnDestroy() { subscription?.Dispose(); }
}
