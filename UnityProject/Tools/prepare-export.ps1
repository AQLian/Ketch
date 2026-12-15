param([Parameter(Mandatory=$true)][string]$ExportPath)
$ErrorActionPreference = 'Stop'
$root = Join-Path $ExportPath 'build.gradle'
$s = Get-Content $root -Raw
if ($s -notmatch "com.android.tools.build:gradle:") { throw 'Unrecognized Unity root Gradle template' }
$s = $s -replace 'com.android.tools.build:gradle:[0-9.]+','com.android.tools.build:gradle:8.5.2'
if ($s -notmatch 'kotlin-gradle-plugin') {
    $s = $s -replace '(?m)^([ \t]*dependencies\s*\{)',('$1' + "`n        classpath 'org.jetbrains.kotlin:kotlin-gradle-plugin:2.0.0'`n        classpath 'org.jetbrains.kotlin:kotlin-serialization:2.0.0'`n        classpath 'com.google.devtools.ksp:symbol-processing-gradle-plugin:2.0.0-1.0.23'")
}
Set-Content $root $s -Encoding UTF8
foreach ($module in @('launcher','unityLibrary')) {
    $file = Join-Path $ExportPath "$module/build.gradle"
    $manifest = Join-Path $ExportPath "$module/src/main/AndroidManifest.xml"
    $s = Get-Content $file -Raw
    if ($s -notmatch '(?m)^\s*namespace\b') {
        [xml]$xml = Get-Content $manifest -Raw
        $ns = $xml.manifest.package
        if (!$ns) { throw "Missing namespace for $module; configure manually" }
        $s = $s -replace '(?m)^([ \t]*android\s*\{)',('$1' + "`n    namespace '$ns'")
    }
    $s = $s -replace '(?m)compileSdkVersion\s+\d+','compileSdkVersion 34'
    Set-Content $file $s -Encoding UTF8
}
Write-Host 'Initial migration applied; inspect additional modules and run build-export.ps1.'
