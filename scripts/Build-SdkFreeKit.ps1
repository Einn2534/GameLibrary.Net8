[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$PackageDirectory,[string]$EvidenceParent='')
$ErrorActionPreference='Stop'
$workspace=Split-Path -Parent $PSScriptRoot
$package=Get-Content -LiteralPath (Join-Path $PackageDirectory 'package.json') -Raw -Encoding UTF8 | ConvertFrom-Json
if((Get-FileHash -LiteralPath $package.zip -Algorithm SHA256).Hash -ne $package.zipSha256){throw 'Candidate ZIP changed.'}
$manifest=Get-Content -LiteralPath (Join-Path $package.directory 'release-manifest.json') -Raw -Encoding UTF8 | ConvertFrom-Json
if((Get-FileHash -LiteralPath (Join-Path $package.directory 'release-manifest.json') -Algorithm SHA256).Hash -ne $package.manifestSha256){throw 'Candidate manifest changed.'}
if($EvidenceParent.Length -eq 0){$EvidenceParent=Join-Path $workspace 'artifacts/sdk-free-kit'}
$EvidenceParent=[IO.Path]::GetFullPath($EvidenceParent)
$owned=[IO.Path]::GetFullPath((Join-Path $workspace 'artifacts'))+[IO.Path]::DirectorySeparatorChar
if(-not $EvidenceParent.StartsWith($owned,[StringComparison]::OrdinalIgnoreCase) -and -not $EvidenceParent.StartsWith('D:\GameLibraryNext-test-evidence\',[StringComparison]::OrdinalIgnoreCase)){throw 'Use an owned artifact or dedicated evidence folder.'}
$cursor=$EvidenceParent
while($cursor){
    if((Test-Path -LiteralPath $cursor) -and ((Get-Item -LiteralPath $cursor -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)){throw 'Evidence link ancestor rejected.'}
    $cursor=[IO.Path]::GetDirectoryName($cursor)
}
$output=Join-Path $EvidenceParent ('kit-'+[DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss')+'-'+[Guid]::NewGuid().ToString('N').Substring(0,8))
if(Test-Path -LiteralPath $output){throw 'Kit output already exists.'}
$kit=Join-Path $output 'verification-kit'
New-Item -ItemType Directory -Path (Join-Path $kit 'fixtures') | Out-Null
$scriptTarget=Join-Path $kit 'Test-SdkFreeWindows.ps1'
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Test-SdkFreeWindows.ps1') -Destination $scriptTarget
Copy-Item -LiteralPath (Join-Path $workspace 'docs/sdk-free-check-ja.md') -Destination (Join-Path $kit 'README-ja.md')
$fixtures=@()
foreach($name in @('01.mp4','02.mp4')){
    $source=Join-Path $workspace ('artifacts/fixtures/ten-videos/'+$name)
    $target=Join-Path $kit ('fixtures/'+$name)
    $hash=(Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash
    Copy-Item -LiteralPath $source -Destination $target
    if((Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -ne $hash){throw 'Fixture copy changed.'}
    $fixtures+=@{name=$name;path=('fixtures/'+$name);bytes=(Get-Item -LiteralPath $source).Length;sha256=$hash;scope='Copied generated integration MP4; not user media.'}
}
$machineGuid=(Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Cryptography' -Name MachineGuid).MachineGuid
$hasher=[Security.Cryptography.SHA256]::Create()
try{$fingerprint=([BitConverter]::ToString($hasher.ComputeHash([Text.Encoding]::UTF8.GetBytes([string]$machineGuid)))).Replace('-','')}
finally{$hasher.Dispose()}
$metadata=@{createdUtc=[DateTimeOffset]::UtcNow.ToString('o');zipSha256=$package.zipSha256;zipBytes=$package.zipBytes;manifestSha256=$package.manifestSha256;manifestFiles=@($manifest.files).Count;controlledCases=16;developmentInstallationFingerprintSha256=$fingerprint;scriptSha256=(Get-FileHash -LiteralPath $scriptTarget -Algorithm SHA256).Hash;fixtures=$fixtures;scope='External verification kit. Product ZIP remains unchanged. Target environment and actual SDK-free run remain unproved until performed.'}
[IO.File]::WriteAllText((Join-Path $kit 'sdk-free-kit.json'),($metadata | ConvertTo-Json -Depth 6),[Text.UTF8Encoding]::new($false))
Add-Type -AssemblyName System.IO.Compression.FileSystem
$kitZip=Join-Path $output 'GameLibrary-sdk-free-verification-kit.zip'
[IO.Compression.ZipFile]::CreateFromDirectory($kit,$kitZip,[IO.Compression.CompressionLevel]::Optimal,$false)
$proof=@{createdUtc=[DateTimeOffset]::UtcNow.ToString('o');directory=$kit;zip=$kitZip;zipBytes=(Get-Item -LiteralPath $kitZip).Length;zipSha256=(Get-FileHash -LiteralPath $kitZip -Algorithm SHA256).Hash;productZipSha256=$package.zipSha256;scriptSha256=$metadata.scriptSha256;scope='Prepared kit; not target environment proof.'}
[IO.File]::WriteAllText((Join-Path $output 'kit-package.json'),($proof | ConvertTo-Json -Depth 4),[Text.UTF8Encoding]::new($false))
Write-Output ('Verification kit: '+$output)
