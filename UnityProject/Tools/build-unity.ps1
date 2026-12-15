param(
    [Parameter(Mandatory=$true)][string]$UnityExe,
    [Parameter(Mandatory=$true)][string]$ExportPath,
    [Parameter(Mandatory=$true)][string]$GradleHome,
    [Parameter(Mandatory=$true)][string]$JavaHome
)
$ErrorActionPreference = 'Stop'
$project = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$ExportPath = [IO.Path]::GetFullPath($ExportPath)
if (Test-Path $ExportPath) { throw 'Use a fresh export directory' }
$log = "$ExportPath-unity.log"
$p = Start-Process -FilePath $UnityExe -ArgumentList @('-batchmode','-nographics','-quit','-projectPath',"`"$project`"",' -buildTarget'.Trim(),'Android','-executeMethod','KetchBatchExport.Export','-ketchExportPath',"`"$ExportPath`"",' -logFile'.Trim(),"`"$log`"") -Wait -PassThru
if ($p.ExitCode -ne 0) { throw "Unity export failed; see $log" }
& "$PSScriptRoot/prepare-export.ps1" -ExportPath $ExportPath
& "$PSScriptRoot/build-export.ps1" -ExportPath $ExportPath -GradleHome $GradleHome -JavaHome $JavaHome
Get-ChildItem "$ExportPath/launcher/build/outputs/apk" -Recurse -Filter *.apk
