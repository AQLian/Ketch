#if !UNITY_IOS
using System;
using System.IO;
using UnityEditor.Android;
using UnityEngine;

namespace Ketch.Unity.Editor
{
    public sealed class KetchGradleExport : IPostGenerateGradleAndroidProject
    {
        public int callbackOrder => 1000;
        public void OnPostGenerateGradleAndroidProject(string path)
        {
            var root = Directory.GetParent(path).FullName;
            var source = Path.GetFullPath(Path.Combine(Application.dataPath, "../../ketch"));
            if (!Directory.Exists(source)) throw new DirectoryNotFoundException(source);
            var target = Path.Combine(root, "ketch");
            if (Directory.Exists(target)) Directory.Delete(target, true);
            Copy(Path.Combine(source, "src", "main"), Path.Combine(target, "src", "main"));
            File.Copy(Path.Combine(source, "consumer-rules.pro"), Path.Combine(target, "consumer-rules.pro"), true);
            File.WriteAllText(Path.Combine(target, "build.gradle"), @"plugins {
    id 'com.android.library'
    id 'org.jetbrains.kotlin.android'
    id 'org.jetbrains.kotlin.plugin.serialization'
    id 'com.google.devtools.ksp'
}
android {
    namespace 'com.ketch'
    compileSdk 34
    defaultConfig { minSdk 21; consumerProguardFiles 'consumer-rules.pro' }
    compileOptions { sourceCompatibility JavaVersion.VERSION_11; targetCompatibility JavaVersion.VERSION_11 }
    kotlinOptions { jvmTarget = '11' }
}
dependencies {
    implementation 'androidx.core:core-ktx:1.13.1'
    implementation 'androidx.work:work-runtime-ktx:2.9.1'
    implementation 'com.squareup.retrofit2:retrofit:2.9.0'
    implementation 'org.jetbrains.kotlinx:kotlinx-serialization-json:1.7.1'
    implementation 'androidx.room:room-runtime:2.6.1'
    implementation 'androidx.room:room-ktx:2.6.1'
    ksp 'androidx.room:room-compiler:2.6.1'
}
");
            AppendOnce(Path.Combine(root, "settings.gradle"), "include ':ketch'");
            AppendOnce(Path.Combine(path, "build.gradle"), "dependencies { implementation project(':ketch') }");
            AppendOnce(Path.Combine(root, "gradle.properties"), "android.useAndroidX=true");
            Debug.Log("Ketch sources copied into exported Gradle project. Complete toolchain setup per Ketch README.");
        }
        static void AppendOnce(string path, string line)
        {
            var text = File.ReadAllText(path);
            if (!text.Contains(line)) File.AppendAllText(path, "\n" + line + "\n");
        }
        static void Copy(string source, string target)
        {
            Directory.CreateDirectory(target);
            foreach (var file in Directory.GetFiles(source))
                File.Copy(file, Path.Combine(target, Path.GetFileName(file)), true);
            foreach (var dir in Directory.GetDirectories(source))
                Copy(dir, Path.Combine(target, Path.GetFileName(dir)));
        }
    }
}
#endif
