# External Android build

Use JDK 17 and Gradle 8.7. Export the Unity project first. Before running build-export.ps1, migrate the exported Gradle project to AGP 8.5.2, declare Kotlin Android and serialization 2.0.0 and KSP 2.0.0-1.0.23, and assign namespaces to all Android modules. Install Android SDK 34. This script runs the actual build and propagates errors; it does not perform that migration.

Android 13+ notification permission must be requested at runtime by the Unity application. Manifest declaration alone is insufficient. Android 14+ dataSync foreground service permission is declared by the Ketch library. Device and target SDK restrictions still apply.

No successful build has been verified yet.
