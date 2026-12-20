#if UNITY_IOS
using System.IO;
using UnityEditor;
using UnityEditor.Callbacks;
using UnityEditor.iOS.Xcode;
using UnityEngine;

namespace Ketch.Unity.Editor
{
    public static class KetchIosExport
    {
        const string Repository = "https://github.com/Danie1s/Tiercel.git";
        const string Revision = "2c025a7937ab65bc5b110c62c35ec1f2f72d4b5d";

        [PostProcessBuild(300)]
        public static void Export(BuildTarget target, string output)
        {
            if (target != BuildTarget.iOS) return;
            Install(Path.GetFullPath(Path.Combine(Application.dataPath, "../iOS")), output);
        }

        public static void Install(string source, string output)
        {
            var path = PBXProject.GetPBXProjectPath(output);
            var project = new PBXProject();
            project.ReadFromFile(path);
            var framework = project.GetUnityFrameworkTargetGuid();
            var app = project.GetUnityMainTargetGuid();
            Directory.CreateDirectory(Path.Combine(output, "KetchIOS"));
            foreach (var name in new[] { "KetchTiercel.swift", "KetchBackground.mm" })
            {
                var relative = "KetchIOS/" + name;
                File.Copy(Path.Combine(source, name), Path.Combine(output, relative), true);
                if (!string.IsNullOrEmpty(project.FindFileGuidByProjectPath(relative))) continue;
                var guid = project.AddFile(relative, relative, PBXSourceTree.Source);
                project.AddFileToBuild(framework, guid);
            }

            if (!File.ReadAllText(path).Contains(Repository))
            {
                var package = project.AddRemotePackageReferenceAtRevision(Repository, Revision);
                project.AddRemotePackageFrameworkToProject(framework, "Tiercel", package, false);
            }
            foreach (var target in new[] { project.ProjectGuid(), app, framework })
            foreach (var name in project.BuildConfigNames())
            {
                var config = project.BuildConfigByName(target, name);
                if (string.IsNullOrEmpty(config)) continue;
                const string key = "IPHONEOS_DEPLOYMENT_TARGET";
                string value = project.GetBuildPropertyForConfig(config, key);
                if (!string.IsNullOrEmpty(value) && int.TryParse(value.Split('.')[0], out var major) && major < 12)
                    project.SetBuildPropertyForConfig(config, key, "12.0");
            }
            project.SetBuildProperty(framework, "SWIFT_VERSION", "5.0");
            project.SetBuildProperty(framework, "CLANG_ENABLE_MODULES", "YES");
            project.SetBuildProperty(app, "ALWAYS_EMBED_SWIFT_STANDARD_LIBRARIES", "YES");
            project.WriteToFile(path);
        }
    }
}
#endif
