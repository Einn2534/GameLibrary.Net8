[CmdletBinding()]
param([string]$PackageDirectory='',[switch]$InstallVideoTools,[switch]$PartialVideoTools,[switch]$JunctionVideoTools,[switch]$SavedManagedVideoTools,[string]$VerifiedVideoToolsDirectory='',[string]$EvidenceParent='',[switch]$WithoutActivation,[string]$LaunchProbe='')
$ErrorActionPreference='Stop'
$workspace=Split-Path -Parent $PSScriptRoot
if(([int][bool]$InstallVideoTools+[int][bool]$PartialVideoTools+[int][bool]$JunctionVideoTools+[int]($VerifiedVideoToolsDirectory.Length -gt 0)) -gt 1){throw 'Select only one video-tool fixture mode.'}
if($SavedManagedVideoTools -and -not ($PartialVideoTools -or $JunctionVideoTools)){throw 'Saved managed settings require an incomplete or junction fixture.'}
if ($PackageDirectory.Length -eq 0) { $PackageDirectory=(Get-Content -LiteralPath (Join-Path $workspace 'artifacts/distribution-latest.txt')).Trim() }
$package=Get-Content -Raw -LiteralPath (Join-Path $PackageDirectory 'package.json') | ConvertFrom-Json
if ((Get-FileHash -LiteralPath $package.zip -Algorithm SHA256).Hash -ne $package.zipSha256) { throw 'Package ZIP differs from the recorded SHA.' }
if ($EvidenceParent.Length -eq 0) { $EvidenceParent=Join-Path $workspace 'artifacts/distribution-tests' }
$EvidenceParent=[IO.Path]::GetFullPath($EvidenceParent)
$localBoundary=[IO.Path]::GetFullPath((Join-Path $workspace 'artifacts'))+[IO.Path]::DirectorySeparatorChar
if (-not $EvidenceParent.StartsWith($localBoundary,[StringComparison]::OrdinalIgnoreCase) -and -not $EvidenceParent.StartsWith('D:\GameLibraryNext-test-evidence\',[StringComparison]::OrdinalIgnoreCase)) { throw 'Use an owned workspace artifact or the dedicated D: test evidence folder.' }
$output=Join-Path $EvidenceParent ('run-'+[DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss')+'-'+[Guid]::NewGuid().ToString('N').Substring(0,8))
$app=Join-Path $output 'app'
New-Item -ItemType Directory -Path $output | Out-Null
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::ExtractToDirectory($package.zip,$app)
$manifestFile=Join-Path $app 'release-manifest.json'
if ((Get-FileHash -LiteralPath $manifestFile -Algorithm SHA256).Hash -ne $package.manifestSha256) { throw 'Release manifest differs from the recorded SHA.' }
$manifest=Get-Content -Raw -LiteralPath $manifestFile | ConvertFrom-Json
foreach ($entry in $manifest.files) {
    $file=[IO.Path]::GetFullPath((Join-Path $app $entry.path))
    if (-not $file.StartsWith($app+[IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase)) { throw 'Manifest path escaped the fresh app folder.' }
    if ((Get-Item -LiteralPath $file).Length -ne $entry.bytes -or (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $entry.sha256) { throw ('Package file mismatch: '+$entry.path) }
}
if (Test-Path -LiteralPath (Join-Path $app 'tools/ffmpeg')) { throw 'Unexpected FFmpeg binaries in the archive.' }
if ($PartialVideoTools -or $JunctionVideoTools) {
    $partial=if($JunctionVideoTools){Join-Path $output 'junction-tool-target'}else{Join-Path $app 'tools/ffmpeg'}
    New-Item -ItemType Directory -Path $partial | Out-Null
    foreach($name in @('ffmpeg.exe','ffprobe.exe')) {Copy-Item -LiteralPath (Join-Path $workspace ('artifacts/vendor/run-20261004-025344-baf9eeeb/ffmpeg-9.0.2/'+$name)) -Destination $partial}
    [IO.File]::WriteAllText((Join-Path $partial 'provenance.json'),'{')
    if($JunctionVideoTools){New-Item -ItemType Junction -Path (Join-Path $app 'tools/ffmpeg') -Target $partial | Out-Null}
}
if($VerifiedVideoToolsDirectory.Length -gt 0){
    $verifiedSource=[IO.Path]::GetFullPath($VerifiedVideoToolsDirectory)
    if(-not $verifiedSource.StartsWith('D:\GameLibraryNext-test-evidence\',[StringComparison]::OrdinalIgnoreCase)){throw 'Use the owned real-producer setup evidence folder.'}
    $verifiedTarget=Join-Path $app 'tools/ffmpeg';New-Item -ItemType Directory -Path $verifiedTarget | Out-Null
    $copyProof=@();foreach($name in @('ffmpeg.exe','ffprobe.exe','LICENSE','README.txt','provenance.json')){
        $sourceFile=Join-Path $verifiedSource $name;$targetFile=Join-Path $verifiedTarget $name
        $hash=(Get-FileHash -LiteralPath $sourceFile).Hash;Copy-Item -LiteralPath $sourceFile -Destination $targetFile
        if((Get-FileHash -LiteralPath $targetFile).Hash -ne $hash){throw 'Verified setup evidence copy mismatch.'}
        $copyProof+=@{source=$sourceFile;destination=$targetFile;sha256=$hash}
    }
    $copyProof | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $output 'verified-tool-copy.json') -Encoding utf8
}
if ($InstallVideoTools) {
    $stockPowerShell=Join-Path $env:SystemRoot 'System32/WindowsPowerShell/v1.0/powershell.exe'
    & $stockPowerShell -NoProfile -File (Join-Path $app 'Install-VideoTools.ps1')
    if ($LASTEXITCODE -ne 0) { throw 'Stock Windows PowerShell video setup failed; staged evidence retained.' }
}
$fixtureFolder=Join-Path $output 'artifacts/fixtures/ten-videos'
New-Item -ItemType Directory -Path $fixtureFolder | Out-Null
foreach ($name in @('01.mp4','02.mp4')) { Copy-Item -LiteralPath (Join-Path $workspace ('artifacts/fixtures/ten-videos/'+$name)) -Destination $fixtureFolder }
if($LaunchProbe.Length -gt 0){$probeFile=[IO.Path]::GetFullPath($LaunchProbe);if(-not $probeFile.StartsWith([IO.Path]::GetFullPath((Join-Path $workspace 'artifacts'))+[IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase)){throw 'Launch probe must be an owned artifacts fixture.'};Copy-Item -LiteralPath $probeFile -Destination (Join-Path (Split-Path $fixtureFolder -Parent) 'OwnedLaunchProbe.exe')}
$data=Join-Path $output 'artifacts/fresh-empty-library'
$candidate=Join-Path $app 'GameLibrary.Windows.exe'
if($SavedManagedVideoTools){
    $runtime=Join-Path $env:USERPROFILE '.dotnet/dotnet.exe'
    Push-Location -LiteralPath $output
    try{& $runtime run --project (Join-Path $workspace 'tools/Acceptance/Acceptance.csproj') -c Release --no-build -- set-language $data ja}
    finally{Pop-Location}
    if($LASTEXITCODE -ne 0){throw 'Owned empty settings fixture initialization failed.'}
    & python (Join-Path $PSScriptRoot 'preset_managed_video_tools.py') $data $app
    if($LASTEXITCODE -ne 0){throw 'Owned saved managed settings fixture failed.'}
}
$oldPath=$env:PATH
$oldRoot=$env:DOTNET_ROOT
$oldRootX64=$env:DOTNET_ROOT_X64
$oldLookup=$env:DOTNET_MULTILEVEL_LOOKUP
try {
    $env:PATH=''
    $env:DOTNET_ROOT=Join-Path $output 'absent-dotnet'
    $env:DOTNET_ROOT_X64=$env:DOTNET_ROOT
    $env:DOTNET_MULTILEVEL_LOOKUP='0'
    $hostArguments=@('--data-root',('"'+$data+'"'),'--verify-drafts','--exit-after-benchmark');if($WithoutActivation){$hostArguments+='--verify-without-activation'}
    $hostProcess=Start-Process -FilePath $candidate -ArgumentList $hostArguments -WorkingDirectory $output -WindowStyle Hidden -PassThru
    if (-not $hostProcess.WaitForExit(45000)) { Stop-Process -Id $hostProcess.Id; throw 'Own candidate verification host timed out.' }
    if ($hostProcess.ExitCode -ne 0) { throw 'Self-contained package host reported failure. Evidence retained.' }
} finally { $env:PATH=$oldPath; $env:DOTNET_ROOT=$oldRoot; $env:DOTNET_ROOT_X64=$oldRootX64; $env:DOTNET_MULTILEVEL_LOOKUP=$oldLookup }
$controlled=Get-Content -Raw -LiteralPath (Join-Path $data 'native-draft-verification.json') | ConvertFrom-Json
if (@($controlled.results).Count -eq 0 -or @($controlled.results | Where-Object { -not $_.passed }).Count -ne 0) { throw 'Native controlled verification failed.' }
& python (Join-Path $PSScriptRoot 'snapshot_db.py') $data (Join-Path $output 'database.json')
if ($LASTEXITCODE -ne 0) { throw 'Read-only package DB snapshot failed.' }
$database=Get-Content -Raw -LiteralPath (Join-Path $output 'database.json') | ConvertFrom-Json
$settings=($database.Setting | Where-Object key -eq 'settings').value | ConvertFrom-Json
if ($database.integrity_check -ne 'ok' -or @($database.foreign_key_check).Count -ne 0) { throw 'Package DB integrity failed.' }
if ([IO.Path]::GetFullPath($settings.SevenZip) -ne [IO.Path]::GetFullPath((Join-Path $app 'tools/7zip/7z.exe'))) { throw 'Fresh package did not detect bundled 7-Zip.' }
if ($settings.AutoOrganize -or $settings.AutoDeleteOld) { throw 'Unsafe automatic defaults.' }
if ($InstallVideoTools -or $VerifiedVideoToolsDirectory.Length -gt 0) {
    if ([IO.Path]::GetFullPath($settings.Ffmpeg) -ne [IO.Path]::GetFullPath((Join-Path $app 'tools/ffmpeg/ffmpeg.exe')) -or [IO.Path]::GetFullPath($settings.Ffprobe) -ne [IO.Path]::GetFullPath((Join-Path $app 'tools/ffmpeg/ffprobe.exe'))) { throw 'Fresh package did not detect installed video tools.' }
} elseif ($settings.Ffmpeg.Length -ne 0 -or $settings.Ffprobe.Length -ne 0) { throw 'Fresh package unexpectedly used video tools outside the package.' }
@{passed=$true;packageSha256=$package.zipSha256;checkedFiles=$manifest.files.Count;appRoot=$app;dataRoot=$data;processId=$hostProcess.Id;exitCode=$hostProcess.ExitCode;environment=@{PATH='';DOTNET_ROOT='absent path';DOTNET_ROOT_X64='absent path';DOTNET_MULTILEVEL_LOOKUP='0'};withoutActivation=[bool]$WithoutActivation;installedVideoTools=[bool]$InstallVideoTools;verifiedProducerToolsCopied=($VerifiedVideoToolsDirectory.Length -gt 0);partialVideoToolsIgnored=[bool]$PartialVideoTools;junctionVideoToolsIgnored=[bool]$JunctionVideoTools;savedManagedVideoSettingsRechecked=[bool]$SavedManagedVideoTools;settings=$settings;controlled=$controlled;scope='Fresh ZIP extraction and actual self-contained WPF process on the development Windows host, with SDK/runtime/PATH discovery disabled. Install mode uses stock Windows PowerShell 5.1 and the real producer download. Verified-copy mode reuses SHA-identical assets from recorded producer setup, without claiming a new HTTP acquisition. Partial/junction modes use owned real pinned binary copies and a truncated marker; saved-setting mode starts with persisted managed paths in an empty test DB. Nonactivating verification uses a minimized WPF window and does not prove physical input, foreground focus, layout or performance. This is not the mandatory separate Windows without SDK proof.'} | ConvertTo-Json -Depth 7 | Set-Content -LiteralPath (Join-Path $output 'result.json') -Encoding utf8
Write-Output ('Evidence: '+$output+'/result.json')
