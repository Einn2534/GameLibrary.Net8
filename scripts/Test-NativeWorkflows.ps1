[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$Executable,[ValidateSet('ja','en')][string]$Language='ja')
$ErrorActionPreference='Stop'
$workspace=Split-Path -Parent $PSScriptRoot
$output=Join-Path $workspace ('artifacts/native-workflows-'+[DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss')+'-'+[Guid]::NewGuid().ToString('N').Substring(0,8))
New-Item -ItemType Directory -Path $output | Out-Null
if($Language -eq 'en'){
    & (Join-Path $env:USERPROFILE '.dotnet/dotnet.exe') run --project (Join-Path $workspace 'tools/Acceptance/Acceptance.csproj') -c Release --no-build -- set-language $output en
    if($LASTEXITCODE -ne 0){throw 'Owned workflow language fixture setup failed.'}
}
$hostExecutable=[IO.Path]::GetFullPath($Executable)
Get-FileHash -LiteralPath $hostExecutable,(Join-Path (Split-Path $hostExecutable) 'Library.Core.dll'),(Join-Path (Split-Path $hostExecutable) 'GameLibrary.Windows.dll') | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $output 'binary-hashes.json') -Encoding utf8
$hostArguments=@('--data-root',('"'+$output+'"'),'--verify-workflows','--verify-without-activation','--exit-after-benchmark')
$process=Start-Process -FilePath $hostExecutable -ArgumentList $hostArguments -WorkingDirectory $workspace -WindowStyle Hidden -PassThru
if(-not $process.WaitForExit(120000)){Stop-Process -Id $process.Id;throw 'Own workflow host timed out; copied files and evidence retained.'}
@{id=$process.Id;exitCode=$process.ExitCode;executable=$hostExecutable;withoutActivation=$true} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $output 'process.json') -Encoding utf8
if($process.ExitCode -ne 0){Get-Content -LiteralPath (Join-Path $output 'native-workflow-verification-error.txt') -ErrorAction SilentlyContinue;throw "Actual workflow failed; evidence retained: $output"}
$report=Get-Content -Raw -LiteralPath (Join-Path $output 'native-workflow-verification.json') | ConvertFrom-Json
if(-not $report.passed -or $report.inProgress -or $report.language -ne $Language -or @($report.results).Count -ne 11 -or @($report.results | Where-Object {-not $_.passed}).Count -ne 0){throw 'Workflow evidence is incomplete'}
$report.results | ForEach-Object {"PASS $($_.scenario)"}
Write-Output ('Evidence: '+$output+'/native-workflow-verification.json')
