[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$PublishedDirectory)
$ErrorActionPreference='Stop'
$workspace=Split-Path -Parent $PSScriptRoot
$output='D:/GameLibraryNext-test-evidence/environment/run-'+[DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss')+'-'+[Guid]::NewGuid().ToString('N').Substring(0,8)
$runner=Join-Path $output 'runner'
$fixtures=Join-Path $output 'artifacts/fixtures'
New-Item -ItemType Directory -Path $runner,(Join-Path $fixtures 'ten-videos') | Out-Null
Get-ChildItem -LiteralPath (Join-Path $workspace 'tools/Acceptance/bin/Release/net10.0') | Copy-Item -Destination $runner -Recurse
Copy-Item -LiteralPath (Join-Path $PublishedDirectory 'Library.Core.dll') -Destination (Join-Path $runner 'Library.Core.dll')
Copy-Item -LiteralPath (Join-Path $workspace 'artifacts/fixtures/ten-videos.zip') -Destination $fixtures
foreach($name in @('01.mp4','02.mp4')){Copy-Item -LiteralPath (Join-Path $workspace ('artifacts/fixtures/ten-videos/'+$name)) -Destination (Join-Path $fixtures 'ten-videos')}
$coreHash=(Get-FileHash -LiteralPath (Join-Path $PublishedDirectory 'Library.Core.dll')).Hash
if((Get-FileHash -LiteralPath (Join-Path $runner 'Library.Core.dll')).Hash -ne $coreHash){throw 'Actual packaged Core copy mismatch'}
$candidate=(Get-Content -LiteralPath (Join-Path $workspace 'artifacts/distribution-latest.txt')).Trim()
$seven=Join-Path $candidate 'GameLibrary/tools/7zip/7z.exe'
if((Get-FileHash -LiteralPath $seven).Hash -ne '6EE3C0ED0B27663C1B948AE85A7C0BB073AED1498983182F3F0DF1F6A8C30B2F'){throw 'Pinned 7-Zip mismatch'}
@{published=$PublishedDirectory;coreSha256=$coreHash;sevenZip=$seven;sevenZipSha256=(Get-FileHash -LiteralPath $seven).Hash;scope='Exact packaged Core, real Windows drive absence using an unused owned subst letter, and real insufficient capacity preflight without filling a disk. No real H/E disk disconnect, no intermediate ERROR_DISK_FULL, no native UI or SDK-free separate Windows proof.'} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $output 'binary-proof.json') -Encoding utf8
$priorWorkspace=$env:GAMELIBRARY_TEST_WORKSPACE;$priorSeven=$env:GAMELIBRARY_TEST_SEVENZIP
Push-Location -LiteralPath $output
try{
    $env:GAMELIBRARY_TEST_WORKSPACE=$workspace;$env:GAMELIBRARY_TEST_SEVENZIP=$seven
    & (Join-Path $env:USERPROFILE '.dotnet/dotnet.exe') (Join-Path $runner 'Acceptance.dll') environment (Join-Path $output 'artifacts/environment')
    if($LASTEXITCODE -ne 0){throw 'Owned environment test failed; all evidence retained.'}
}finally{$env:GAMELIBRARY_TEST_WORKSPACE=$priorWorkspace;$env:GAMELIBRARY_TEST_SEVENZIP=$priorSeven;Pop-Location}
Write-Output ('Evidence: '+$output)
