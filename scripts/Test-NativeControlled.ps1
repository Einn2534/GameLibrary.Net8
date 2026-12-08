param([Parameter(Mandatory=$true)][string]$Executable,[string]$EvidenceParent='artifacts',[switch]$WithoutActivation)
$ErrorActionPreference='Stop'
$workspace=Split-Path -Parent $PSScriptRoot
$artifactRoot=[IO.Path]::GetFullPath((Join-Path $workspace 'artifacts'))+[IO.Path]::DirectorySeparatorChar
$parentPath=[IO.Path]::GetFullPath((Join-Path $workspace $EvidenceParent))
if($parentPath.TrimEnd('\') -ne $artifactRoot.TrimEnd('\') -and -not $parentPath.StartsWith($artifactRoot,[StringComparison]::OrdinalIgnoreCase)){throw 'Controlled tests require an owned artifacts directory.'}
$testRoot=Join-Path $parentPath ('native-controlled-'+[DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss')+'-'+[Guid]::NewGuid().ToString('N').Substring(0,8))
New-Item -ItemType Directory -Path $testRoot | Out-Null
$hostExecutable=if([IO.Path]::IsPathRooted($Executable)){[IO.Path]::GetFullPath($Executable)}else{[IO.Path]::GetFullPath((Join-Path $workspace $Executable))}
Get-FileHash -LiteralPath $hostExecutable,(Join-Path (Split-Path $hostExecutable) 'Library.Core.dll'),(Join-Path (Split-Path $hostExecutable) 'GameLibrary.Windows.dll') | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $testRoot 'binary-hashes.json') -Encoding utf8
$hostArguments=@('--data-root',('"'+$testRoot+'"'),'--verify-drafts','--exit-after-benchmark');if($WithoutActivation){$hostArguments+='--verify-without-activation'}
$testProcess=Start-Process -FilePath $hostExecutable -ArgumentList $hostArguments -WorkingDirectory $workspace -WindowStyle Hidden -PassThru
$finished=$testProcess.WaitForExit(45000)
if(-not $finished){Stop-Process -Id $testProcess.Id;throw 'Owned controlled test exceeded 45 seconds; evidence retained.'}
@{id=$testProcess.Id;exitCode=$testProcess.ExitCode;root=$testRoot;executable=$hostExecutable;withoutActivation=[bool]$WithoutActivation;scope='Self-contained real WPF handlers, SQLite and copied files. Nonactivating mode is minimized and makes no physical input, foreground focus, layout, performance or SDK-free separate environment claim.'} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $testRoot 'process.json') -Encoding utf8
$report=Join-Path $testRoot 'native-draft-verification.json'
if(-not (Test-Path -LiteralPath $report)){if(Test-Path -LiteralPath (Join-Path $testRoot 'native-draft-verification-error.txt')){Get-Content -LiteralPath (Join-Path $testRoot 'native-draft-verification-error.txt')};throw "Controlled host failed: $testRoot"}
$verification=Get-Content -Raw -LiteralPath $report | ConvertFrom-Json
$verification.results | ForEach-Object { "$(if($_.passed){'PASS'}else{'FAIL'}) $($_.scenario)" }
"Evidence: $report"
if($testProcess.ExitCode -ne 0 -or @($verification.results | Where-Object { -not $_.passed }).Count -ne 0){throw 'Controlled host verification failed.'}
