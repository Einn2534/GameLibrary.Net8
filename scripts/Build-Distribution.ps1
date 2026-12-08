[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$PublishedDirectory,[string]$DistributionParent='')
$ErrorActionPreference='Stop'
$workspace=Split-Path -Parent $PSScriptRoot
$published=if([IO.Path]::IsPathRooted($PublishedDirectory)){[IO.Path]::GetFullPath($PublishedDirectory)}else{[IO.Path]::GetFullPath((Join-Path $workspace $PublishedDirectory))}
if (-not (Test-Path -LiteralPath (Join-Path $published 'GameLibrary.Windows.exe'))) { throw 'Publish the self-contained native host first.' }
if($DistributionParent.Length -eq 0){$DistributionParent=Join-Path $workspace 'artifacts/distribution'}
$DistributionParent=[IO.Path]::GetFullPath($DistributionParent)
if(-not $DistributionParent.StartsWith([IO.Path]::GetFullPath((Join-Path $workspace 'artifacts'))+[IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase) -and -not $DistributionParent.StartsWith('D:\GameLibraryNext-test-evidence\',[StringComparison]::OrdinalIgnoreCase)){throw 'Use an owned artifact/test evidence folder.'}
$distribution=Join-Path $DistributionParent ('candidate-'+[DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss')+'-'+[Guid]::NewGuid().ToString('N').Substring(0,8))
$app=Join-Path $distribution 'GameLibrary'
New-Item -ItemType Directory -Path $app | Out-Null
Get-ChildItem -LiteralPath $published | Copy-Item -Destination $app -Recurse
$seven=Join-Path $app 'tools/7zip'
$licenses=Join-Path $app 'third-party/licenses'
$sources=Join-Path $app 'third-party/sources'
New-Item -ItemType Directory -Path $seven,$licenses,$sources | Out-Null
$vendor=Join-Path $workspace 'artifacts/vendor/run-20261004-025344-baf9eeeb/7zip-26.03'
foreach ($name in @('7z.exe','7z.dll','License.txt','readme.txt','History.txt')) { Copy-Item -LiteralPath (Join-Path $vendor $name) -Destination $seven }
$sevenExpected=@{'7z.exe'='6EE3C0ED0B27663C1B948AE85A7C0BB073AED1498983182F3F0DF1F6A8C30B2F';'7z.dll'='65E4C1F855F9EF6E8F0F5DF8E3F27D9EB5F07311408639DA0A1CA0B8F4871B0D'}
foreach ($name in $sevenExpected.Keys) { if ((Get-FileHash -LiteralPath (Join-Path $seven $name) -Algorithm SHA256).Hash -ne $sevenExpected[$name]) { throw 'Bundled 7-Zip differs from pinned official binaries.' } }
$inputs=Join-Path $workspace 'artifacts/distribution-inputs'
$sevenSource=Join-Path $inputs 'sources/7z2603-src.7z'
if ((Get-FileHash -LiteralPath $sevenSource -Algorithm SHA256).Hash -ne '41E2A7C0E9F838351C625E01F0F581A2188BB3DDA10C8E0B4A852DA26546FFE2') { throw 'Official 7-Zip corresponding source checksum mismatch.' }
Copy-Item -LiteralPath $sevenSource -Destination $sources
Get-ChildItem -LiteralPath (Join-Path $inputs 'licenses') -File | Copy-Item -Destination $licenses
$nuget=Join-Path $env:USERPROFILE '.nuget/packages'
Copy-Item -LiteralPath (Join-Path $nuget 'microsoft.netcore.app.runtime.win-x64/10.0.10/LICENSE.TXT') -Destination (Join-Path $licenses 'dotnet-runtime-LICENSE.txt')
Copy-Item -LiteralPath (Join-Path $nuget 'microsoft.netcore.app.runtime.win-x64/10.0.10/THIRD-PARTY-NOTICES.TXT') -Destination (Join-Path $licenses 'dotnet-runtime-THIRD-PARTY-NOTICES.txt')
Copy-Item -LiteralPath (Join-Path $nuget 'microsoft.windowsdesktop.app.runtime.win-x64/10.0.10/LICENSE') -Destination (Join-Path $licenses 'dotnet-WindowsDesktop-LICENSE.txt')
Copy-Item -LiteralPath (Join-Path $nuget 'sqlite/3.53.4/LICENSE.txt') -Destination (Join-Path $licenses 'SQLite-LICENSE.txt')
Copy-Item -LiteralPath (Join-Path $nuget 'system.security.cryptography.protecteddata/10.0.10/THIRD-PARTY-NOTICES.TXT') -Destination (Join-Path $licenses 'ProtectedData-THIRD-PARTY-NOTICES.txt')
Copy-Item -LiteralPath (Join-Path $nuget 'system.security.cryptography.protecteddata/10.0.10/system.security.cryptography.protecteddata.nuspec') -Destination (Join-Path $licenses 'ProtectedData-package.nuspec')
Copy-Item -LiteralPath (Join-Path $vendor 'License.txt') -Destination (Join-Path $licenses '7-Zip-License.txt')
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Install-VideoTools.ps1') -Destination $app
$startHere=Get-Content -Raw -LiteralPath (Join-Path $workspace 'docs/distribution-ja.md')
$startHere.Replace('](first-use-ja.md)','](docs/first-use-ja.md)').Replace('](recovery-ja.md)','](docs/recovery-ja.md)') | Set-Content -LiteralPath (Join-Path $app 'START-HERE-ja.md') -Encoding utf8
Copy-Item -LiteralPath (Join-Path $workspace 'docs/third-party.md') -Destination (Join-Path $app 'THIRD-PARTY.md')
Copy-Item -LiteralPath (Join-Path $workspace 'docs') -Destination $app -Recurse
$manifest=@{createdUtc=[DateTimeOffset]::UtcNow.ToString('O');status='development candidate; incomplete mandatory acceptance';host='self-contained Windows x64 .NET 10.0.10 WPF';sourcePublish=$published;bundledTools='7-Zip 26.03 unmodified official binaries and corresponding source';videoTools='FFmpeg 9.0.2 direct producer download at first use; binaries not redistributed in this archive';files=@(Get-ChildItem -LiteralPath $app -Recurse -File | ForEach-Object { @{path=$_.FullName.Substring($app.Length+1).Replace('\','/');bytes=$_.Length;sha256=(Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash} })}
$manifest | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $app 'release-manifest.json') -Encoding utf8
$zip=Join-Path $distribution 'GameLibrary-win-x64-candidate.zip'
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($app,$zip,[IO.Compression.CompressionLevel]::Optimal,$false)
@{directory=$app;zip=$zip;zipBytes=(Get-Item -LiteralPath $zip).Length;zipSha256=(Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash;manifestSha256=(Get-FileHash -LiteralPath (Join-Path $app 'release-manifest.json') -Algorithm SHA256).Hash} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $distribution 'package.json') -Encoding utf8
Set-Content -LiteralPath (Join-Path $workspace 'artifacts/distribution-latest.txt') -Value $distribution
Write-Output ('Distribution candidate: '+$distribution)
