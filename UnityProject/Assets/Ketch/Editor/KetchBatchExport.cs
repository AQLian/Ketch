using System;
using System.IO;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;

public static class KetchBatchExport
{
    public static void Export()
    {
        var args = Environment.GetCommandLineArgs();
        var index = Array.IndexOf(args, "-ketchExportPath");
        if (index < 0 || index + 1 >= args.Length)
            throw new ArgumentException("Supply -ketchExportPath");
        var target = Path.GetFullPath(args[index + 1]);
        var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        new GameObject("Cloudflare Download Test").AddComponent<CloudflareDownloadDemo>();
        const string scenePath = "Assets/Ketch/CloudflareTest.unity";
        if (!EditorSceneManager.SaveScene(scene, scenePath))
            throw new InvalidOperationException("Cannot save test scene");
        EditorUserBuildSettings.exportAsGoogleAndroidProject = true;
        PlayerSettings.SetApplicationIdentifier(BuildTargetGroup.Android, "com.ketch.unity.demo");
        PlayerSettings.Android.minSdkVersion = AndroidSdkVersions.AndroidApiLevel23;
        var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions {
            scenes = new[] { scenePath },
            locationPathName = target,
            target = BuildTarget.Android,
            options = BuildOptions.AcceptExternalModificationsToPlayer
        });
        if (report.summary.result != BuildResult.Succeeded)
            throw new InvalidOperationException("Unity export failed: " + report.summary.result);
    }
}
