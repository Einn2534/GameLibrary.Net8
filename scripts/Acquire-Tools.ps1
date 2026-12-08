$ErrorActionPreference = 'Stop'
$workspace = Split-Path -Parent $PSScriptRoot
$vendor = Join-Path $workspace ('artifacts/vendor/run-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + [guid]::NewGuid().ToString().Substring(0,8))
New-Item -ItemType Directory -Path $vendor | Out-Null
$bootstrap = 'C:\Users\einn\scoop\apps\7zip\current\7z.exe'
if (-not (Test-Path -LiteralPath $bootstrap)) { throw 'Existing 7-Zip bootstrap is required for this acquisition script.' }
$packages = @(
    @{ Name='7z2603-x64.exe'; Url='https://github.com/ip7z/7zip/releases/download/26.03/7z2603-x64.exe'; Hash='0859c524b8a63551848f0c246abddcb1d0b7b656b0fbfe879f8d85e61a9e6edd'; Authority='https://api.github.com/repos/ip7z/7zip/releases/tags/26.03' },
    @{ Name='ffmpeg-9.0.2-essentials_build.7z'; Url='https://www.gyan.dev/ffmpeg/builds/packages/ffmpeg-9.0.2-essentials_build.7z'; Hash='4705843ccaaf54257c16ad90f3e952ece33c17df964ecf7bfdbb0f49c7171077'; Authority='https://www.gyan.dev/ffmpeg/builds/packages/ffmpeg-9.0.2-essentials_build.7z.sha256' }
)
foreach ($package in $packages) {
    $destination = Join-Path $vendor $package.Name
    & curl.exe --fail --location --connect-timeout 15 --max-time 180 --retry 2 --retry-delay 2 --output $destination $package.Url
    if ($LASTEXITCODE -ne 0) { throw ("Vendor download failed: " + $package.Url) }
    $actual = (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash
    if ($actual -ne $package.Hash) { throw ('Downloaded checksum mismatch: ' + $package.Name) }
    Write-Output ('Verified vendor package: ' + $package.Name)
}
$seven = Join-Path $vendor '7zip-26.03'
$ffmpeg = Join-Path $vendor 'ffmpeg-9.0.2'
New-Item -ItemType Directory -Path $seven,$ffmpeg | Out-Null
& $bootstrap e (Join-Path $vendor '7z2603-x64.exe') '7z.exe' '7z.dll' 'License.txt' 'readme.txt' 'History.txt' ('-o' + $seven) '-y' | Out-File (Join-Path $vendor '7zip-extraction.txt')
if ($LASTEXITCODE -ne 0) { throw '7-Zip package extraction failed. Installer was not executed.' }
& $bootstrap e (Join-Path $vendor 'ffmpeg-9.0.2-essentials_build.7z') '*/bin/ffmpeg.exe' '*/bin/ffprobe.exe' '*/LICENSE' '*/README.txt' '-r' ('-o' + $ffmpeg) '-y' | Out-File (Join-Path $vendor 'ffmpeg-extraction.txt')
if ($LASTEXITCODE -ne 0) { throw 'FFmpeg package extraction failed.' }
foreach ($file in @((Join-Path $seven '7z.exe'),(Join-Path $seven '7z.dll'),(Join-Path $ffmpeg 'ffmpeg.exe'),(Join-Path $ffmpeg 'ffprobe.exe'))) { if (-not (Test-Path -LiteralPath $file)) { throw ('Required executable missing: ' + $file) } }
& (Join-Path $seven '7z.exe') i | Out-File (Join-Path $vendor '7zip-version.txt')
& (Join-Path $ffmpeg 'ffmpeg.exe') '-version' | Out-File (Join-Path $vendor 'ffmpeg-version.txt')
& (Join-Path $ffmpeg 'ffprobe.exe') '-version' | Out-File (Join-Path $vendor 'ffprobe-version.txt')
@{ capturedUtc=[DateTimeOffset]::UtcNow.ToString('O'); packages=$packages; extractedHashes=(Get-ChildItem -LiteralPath $seven,$ffmpeg -File | Get-FileHash -Algorithm SHA256); note='Portable tools extracted without installation. Redistribution source/license packaging is not yet verified.' } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $vendor 'provenance.json')
Set-Content -LiteralPath (Join-Path $workspace 'artifacts/vendor-latest.txt') -Value $vendor
Write-Output ('Portable vendor tools: ' + $vendor)
