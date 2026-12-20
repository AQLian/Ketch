# Ketch Unity source integration (work in progress)

## UniTask client

Unity Package Manager resolves UniTask 2.5.11 from the Git dependency in Packages/manifest.json. Call KetchClient on the Unity main thread. Async methods return UniTask or UniTask<T>. Await each operation once. DownloadAsync returns the accepted job ID. Observe SubscribeAll or QueryAsync for completion.

```csharp
using Cysharp.Threading.Tasks;
using Ketch.Unity;

static class DownloadExample
{
    public static async UniTask<DownloadInfo> Queue(KetchClient client, DownloadRequest request)
    {
        int id = await client.DownloadAsync(request);
        return await client.QueryAsync(id);
    }
}
```

Windows Editor and Player default to HttpClient. Set KetchConfig.useUnityWebRequestOnWindows to true to select UnityWebRequest. Both transports use the same Windows journal. Windows uses .NET tasks internally for I/O. The public client adapts those operations to UniTask.

Mobile async controls use existing native commands and wait for observable state changes (30 second timeout). This does not guarantee the OS has released all handles. ClearAsync defaults to retaining published files. ReconcileAsync refreshes the snapshot. The Windows-specific transfer counters are not populated by every mobile bridge.

[iOS / Tiercel setup and device checks](iOS-Tiercel.md) — Unity 2021.3, iOS 12+, Swift Package Manager. The following build notes cover Android.

Open UnityProject in Unity 2021.3.45f1. Install Android Build Support and export an Android Gradle project. The editor postprocessor copies the repository's ketch/src/main into a separate Gradle module and adds a project dependency to unityLibrary. No precompiled AAR is required for this approach.

**Important:** Unity 2021.3's bundled Gradle/AGP is older than the upstream Ketch toolchain (AGP 8.5.2, Kotlin 2.0, KSP). This scaffold is not yet build-ready. The exported project must be migrated to a compatible external JDK 17 / Gradle 8.7 / AGP 8.5.2 toolchain, with Kotlin Android and serialization 2.0.0 and KSP 2.0.0-1.0.23 declared at root, Google and Maven Central repositories, and namespaces for Unity modules. Do not assume the stock Unity Build button works yet.

The source module is copied at export time from the same checkout, so Kotlin fixes are not duplicated. Android API 34 SDK is required. Compilation, manifest permission review, test scene and device validation remain outstanding.
