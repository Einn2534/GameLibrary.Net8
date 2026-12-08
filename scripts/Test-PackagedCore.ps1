[CmdletBinding()]
param([string]$PublishedDirectory,[string]$EvidenceParent='D:/GameLibraryNext-test-evidence/packaged-core',[ValidateSet('organization','safety','archives','recovery','saves','storage','completion','downloads','pipeline','browse','releases','metadata','media','routing')][string[]]$Suites=@('organization','safety','archives','recovery','saves','storage','completion'))
$ErrorActionPreference='Stop'
$workspace=Split-Path -Parent $PSScriptRoot
$EvidenceParent=[IO.Path]::GetFullPath($EvidenceParent)
if(-not $EvidenceParent.StartsWith('D:\GameLibraryNext-test-evidence\',[StringComparison]::OrdinalIgnoreCase)){throw 'Use the dedicated owned D: test evidence area.'}
$output=Join-Path $EvidenceParent ('run-'+[DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss')+'-'+[Guid]::NewGuid().ToString('N').Substring(0,8))
$runner=Join-Path $output 'runner'
$fixtureRoot=Join-Path $output 'artifacts/fixtures'
New-Item -ItemType Directory -Path $runner,$fixtureRoot | Out-Null
Get-ChildItem -LiteralPath (Join-Path $workspace 'tools/Acceptance/bin/Release/net10.0') | Copy-Item -Destination $runner -Recurse
Copy-Item -LiteralPath (Join-Path $PublishedDirectory 'Library.Core.dll') -Destination (Join-Path $runner 'Library.Core.dll')
Get-ChildItem -LiteralPath (Join-Path $workspace 'artifacts/fixtures') | Copy-Item -Destination $fixtureRoot -Recurse
Copy-Item -LiteralPath (Join-Path $workspace 'artifacts/vendor-latest.txt') -Destination (Join-Path $output 'artifacts/vendor-latest.txt')
Copy-Item -LiteralPath (Join-Path $workspace 'artifacts/rar-fixtures-latest.txt') -Destination (Join-Path $output 'artifacts/rar-fixtures-latest.txt')
$originalCoreHash=(Get-FileHash -LiteralPath (Join-Path $PublishedDirectory 'Library.Core.dll')).Hash
$runnerCoreHash=(Get-FileHash -LiteralPath (Join-Path $runner 'Library.Core.dll')).Hash
if($originalCoreHash -ne $runnerCoreHash){throw 'Packaged Core differs from runner copy.'}
@{published=$PublishedDirectory;packagedCoreSha256=$originalCoreHash;runnerCoreSha256=$runnerCoreHash;scope='Exact distributed Core DLL in an isolated acceptance runner on the development Windows host. Uses real copied files, tools, SQLite and process kills; this is not physical host input or SDK-free separate Windows proof.'} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $output 'binary-proof.json') -Encoding utf8
$runtime=Join-Path $env:USERPROFILE '.dotnet/dotnet.exe'
$priorLocation=Get-Location
try {
    Set-Location -LiteralPath $output
    foreach($suite in $Suites) {
        & $runtime (Join-Path $runner 'Acceptance.dll') $suite (Join-Path $output ('artifacts/'+$suite))
        if($LASTEXITCODE -ne 0){throw ('Exact packaged Core suite failed: '+$suite)}
    }
} finally {Set-Location -LiteralPath $priorLocation.Path}
@{passed=$true;suites=$Suites;coreSha256=$originalCoreHash;completedUtc=[DateTimeOffset]::UtcNow.ToString('O');scope='All requested runner processes exited with code zero. Suite report scope still applies.'} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $output 'run-outcome.json') -Encoding utf8
Write-Output ('Evidence: '+$output)
