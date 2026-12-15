using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

public static class CreateCloudflareScene
{
    [MenuItem("Ketch/Create Cloudflare Test Scene")]
    public static void Create()
    {
        if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;
        var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        new GameObject("Cloudflare Download Test").AddComponent<CloudflareDownloadDemo>();
        const string path = "Assets/Ketch/CloudflareTest.unity";
        EditorSceneManager.SaveScene(scene, path);
        EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(path, true) };
    }
}
