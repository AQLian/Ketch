# Local Windows Unity runner

Use a dedicated trusted Windows machine or isolated VM. Do not attach a personal machine to a public repository runner: untrusted workflow code can execute locally. Prefer a private repository with restricted write access. This workflow is manual only and checks the integration branch; that check alone is not a security boundary.

In repository Settings > Actions > Runners, add a Windows x64 runner with custom label ketch-unity. Follow GitHub's generated registration commands. Run interactively as the Windows user whose Unity Personal license is activated, not as a service account. Install Unity 2021.3.45f1 with Android Build Support, SDK/NDK and OpenJDK, plus external JDK 17 and Gradle 8.7. Set repository Actions variables UNITY_EXE, GRADLE_HOME, JAVA_HOME to actual local paths. No Unity credentials are required by this workflow.

Run Unity Android APK (local Windows) on Porting-to-Unity if available in Actions. GitHub requires a manually dispatched workflow to exist on the default branch; if it is not available, use the local build-unity.ps1 script instead until a trusted default-branch workflow is authorized. Do not modify master without approval.

Download ketch-unity-debug-apk from successful run artifacts. Build and device testing remain unverified.
