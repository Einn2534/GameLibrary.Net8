[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$Executable)
$ErrorActionPreference='Stop'
$workspace=Split-Path -Parent $PSScriptRoot
$hostExecutable=[IO.Path]::GetFullPath($Executable)
$output='D:/GameLibraryNext-test-evidence/native-nonactivation/run-'+[DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss')+'-'+[Guid]::NewGuid().ToString('N').Substring(0,8)
New-Item -ItemType Directory -Path $output | Out-Null
$fixtures=Join-Path $workspace ('artifacts/native-nonactivation-'+[Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $fixtures | Out-Null
$results=@()
$cases=@(
    @{name='outside-artifacts-root';root=(Join-Path $output 'outside-root');flags=@('--verify-drafts','--exit-after-benchmark')},
    @{name='benchmark-only';root=(Join-Path $fixtures 'benchmark');flags=@('--benchmark-ui','--exit-after-benchmark')},
    @{name='automatic-exit-required';root=(Join-Path $fixtures 'no-exit');flags=@('--verify-drafts')},
    @{name='topmost-rejected';root=(Join-Path $fixtures 'topmost');flags=@('--verify-drafts','--exit-after-benchmark','--always-on-top')},
    @{name='benchmark-with-controls-rejected';root=(Join-Path $fixtures 'benchmark-controls');flags=@('--verify-drafts','--exit-after-benchmark','--benchmark-ui')},
    @{name='background-with-controls-rejected';root=(Join-Path $fixtures 'background-controls');flags=@('--verify-drafts','--exit-after-benchmark','--benchmark-background')}
)
foreach($case in $cases){
    if(Test-Path -LiteralPath $case.root){throw 'Keep existing test root intact'}
    $arguments=@('--data-root',('"'+$case.root+'"'),'--verify-without-activation')+$case.flags
    $process=Start-Process -FilePath $hostExecutable -ArgumentList $arguments -WorkingDirectory $workspace -WindowStyle Hidden -PassThru
    if(-not $process.WaitForExit(10000)){Stop-Process -Id $process.Id;throw 'Own invalid-startup process did not exit'}
    if($process.ExitCode -ne 1 -or (Test-Path -LiteralPath $case.root)){throw ('Invalid nonactivating mode changed its target: '+$case.name)}
    $results+=@{name=$case.name;passed=$true;root=$case.root;exitCode=$process.ExitCode;rootNotCreated=$true;processId=$process.Id}
}
foreach($case in @(
    @{name='empty-data-root';arguments=@('--data-root','""','--verify-drafts','--exit-after-benchmark','--verify-without-activation')},
    @{name='missing-data-root-value';arguments=@('--verify-drafts','--exit-after-benchmark','--verify-without-activation','--data-root')}
)){
    $process=Start-Process -FilePath $hostExecutable -ArgumentList $case.arguments -WorkingDirectory $fixtures -WindowStyle Hidden -PassThru
    if(-not $process.WaitForExit(10000)){Stop-Process -Id $process.Id;throw 'Own malformed-startup process did not exit'}
    if($process.ExitCode -ne 1 -or @(Get-ChildItem -LiteralPath $fixtures -Force).Count -ne 0){throw ('Malformed startup escaped the early rejection: '+$case.name)}
    $results+=@{name=$case.name;passed=$true;exitCode=$process.ExitCode;processId=$process.Id;workingDirectoryUnchanged=$true;scope='Actual empty/missing argv rejected before root normalization or library creation'}
}
$protected=Join-Path $output 'owned-protected-link-target'
New-Item -ItemType Directory -Path $protected | Out-Null
Set-Content -LiteralPath (Join-Path $protected 'native-startup-error.txt') -Value 'owned sentinel diagnostic must not be overwritten' -Encoding utf8
Set-Content -LiteralPath (Join-Path $protected 'protected.txt') -Value 'owned input stays unchanged' -Encoding utf8
$before=@(Get-ChildItem -LiteralPath $protected -File | ForEach-Object {@{path=$_.Name;bytes=$_.Length;sha256=(Get-FileHash -LiteralPath $_.FullName).Hash}})
$junction=Join-Path $fixtures 'owned-junction'
New-Item -ItemType Junction -Path $junction -Target $protected | Out-Null
$arguments=@('--data-root',('"'+$junction+'"'),'--verify-drafts','--exit-after-benchmark','--verify-without-activation')
$process=Start-Process -FilePath $hostExecutable -ArgumentList $arguments -WorkingDirectory $workspace -WindowStyle Hidden -PassThru
if(-not $process.WaitForExit(10000)){Stop-Process -Id $process.Id;throw 'Own junction-startup process did not exit'}
$after=@(Get-ChildItem -LiteralPath $protected -File)
if($process.ExitCode -ne 1 -or $before.Count -ne $after.Count){throw 'Rejected junction target changed'}
foreach($file in $before){$path=Join-Path $protected $file.path;if((Get-Item -LiteralPath $path).Length -ne $file.bytes -or (Get-FileHash -LiteralPath $path).Hash -ne $file.sha256){throw 'Rejected link target file was overwritten'}}
$results+=@{name='junction-refused-without-diagnostic-write';passed=$true;root=$junction;target=$protected;exitCode=$process.ExitCode;processId=$process.Id;before=$before;allFilesUnchanged=$true}
$binaries=@(Get-FileHash -LiteralPath $hostExecutable,(Join-Path (Split-Path $hostExecutable) 'Library.Core.dll'),(Join-Path (Split-Path $hostExecutable) 'GameLibrary.Windows.dll') | Select-Object Path,Hash)
@{passed=$true;results=$results;binaries=$binaries;scope='Actual self-contained WPF executable rejects invalid nonactivating verification options before library startup. Owned junction/copies only; no physical input, foreground focus, performance or separate SDK-free environment proof.'} | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $output 'result.json') -Encoding utf8
Write-Output ('Evidence: '+$output+'/result.json')
