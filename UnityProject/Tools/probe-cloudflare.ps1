$ErrorActionPreference = 'Stop'
$url = 'https://speed.cloudflare.com/__down?bytes=1000000'
$dir = Join-Path ([System.IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString())
New-Item -ItemType Directory $dir | Out-Null
try {
    foreach ($name in @('full','repeat','range')) {
        $argsList = @('-sS','-L','--max-time','60','-D',"$dir/$name.headers",'-o',"$dir/$name.bin",'-w','%{http_code}')
        if ($name -eq 'range') { $argsList += @('-H','Range: bytes=100-199') }
        $status = & curl.exe @argsList $url
        if ($LASTEXITCODE -ne 0) { throw "curl failed: $name" }
        $length = (Get-Item "$dir/$name.bin").Length
        Write-Host "$name HTTP $status bytes=$length"
        Get-Content "$dir/$name.headers"
        if ($name -ne 'range' -and ($status -ne '200' -or $length -ne 1000000)) { throw "Unexpected full response" }
        if ($name -eq 'range') {
            if ($status -eq '206' -and $length -eq 100 -and (Get-Content "$dir/$name.headers" | Select-String '^Content-Range: bytes 100-199/1000000\s*$')) { Write-Host 'Range response valid' }
            elseif ($status -eq '200' -and $length -eq 1000000) { Write-Host 'Range ignored: restart required' }
            else { throw 'Unexpected range response' }
        }
    }
    $a = (Get-FileHash "$dir/full.bin" -Algorithm SHA256).Hash
    $b = (Get-FileHash "$dir/repeat.bin" -Algorithm SHA256).Hash
    Write-Host "Repeated content equal: $($a -eq $b)"
    Write-Host "SHA256 first response: $a"
} finally { Remove-Item -Recurse -Force $dir }
