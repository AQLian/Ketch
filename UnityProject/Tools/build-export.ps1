param(
    [Parameter(Mandatory=$true)][string]$ExportPath,
    [Parameter(Mandatory=$true)][string]$GradleHome,
    [Parameter(Mandatory=$true)][string]$JavaHome
)
$ErrorActionPreference = 'Stop'
$env:JAVA_HOME = $JavaHome
$gradle = Join-Path $GradleHome 'bin/gradle.bat'
if (!(Test-Path $gradle)) { throw "Gradle executable missing" }
if (!(Test-Path (Join-Path $ExportPath 'ketch/build.gradle'))) { throw "Export Unity project with Ketch first" }
Push-Location $ExportPath
try {
    & $gradle --version
    if ($LASTEXITCODE -ne 0) { throw "Gradle startup failed" }
    & $gradle :ketch:assembleDebug :launcher:assembleDebug --stacktrace
    if ($LASTEXITCODE -ne 0) { throw "Android build failed" }
} finally { Pop-Location }
