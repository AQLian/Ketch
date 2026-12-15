# Unity APK CI

For the current Unity license-file workflow, configure UNITY_LICENSE, UNITY_EMAIL and UNITY_PASSWORD in repository Settings > Secrets and variables > Actions. Use a valid license compatible with the Unity version and GameCI; consult https://game.ci/docs/github/activation/ for your license type. Never commit credentials or paste them into chat. Other license types may require adjusting the workflow.

Pushes to Porting-to-Unity affecting the Unity project, Ketch or this workflow trigger the APK build. After success, download ketch-unity-debug-apk from the run's Artifacts section. No APK has yet been verified. The workflow checks credentials before starting Unity; passing that check does not prove activation succeeds.
