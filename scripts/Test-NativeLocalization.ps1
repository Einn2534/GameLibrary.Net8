param([Parameter(Mandatory=$true)][string]$Executable,[switch]$WithoutActivation)
$ErrorActionPreference='Stop'
$workspace=Split-Path -Parent $PSScriptRoot
$output=Join-Path $workspace ('artifacts/native-localization-'+[DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss')+'-'+[Guid]::NewGuid().ToString('N').Substring(0,8))
New-Item -ItemType Directory -Path $output | Out-Null
& (Join-Path $env:USERPROFILE '.dotnet/dotnet.exe') run --project (Join-Path $workspace 'tools/Acceptance/Acceptance.csproj') -c Release --no-build -- set-language $output en
if($LASTEXITCODE -ne 0){throw 'Localization fixture setup failed.'}
$hostExecutable=if([IO.Path]::IsPathRooted($Executable)){[IO.Path]::GetFullPath($Executable)}else{[IO.Path]::GetFullPath((Join-Path $workspace $Executable))}
Get-FileHash -LiteralPath $hostExecutable,(Join-Path (Split-Path $hostExecutable) 'Library.Core.dll'),(Join-Path (Split-Path $hostExecutable) 'GameLibrary.Windows.dll') | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $output 'binary-hashes.json') -Encoding utf8
$hostArguments=@('--data-root',('"'+$output+'"'),'--verify-localization','--exit-after-benchmark');if($WithoutActivation){$hostArguments+='--verify-without-activation'}
$hostProcess=Start-Process -FilePath $hostExecutable -ArgumentList $hostArguments -WorkingDirectory $workspace -WindowStyle Hidden -PassThru
if(-not $hostProcess.WaitForExit(45000)){Stop-Process -Id $hostProcess.Id;throw 'Own localization test timed out; evidence retained.'}
@{id=$hostProcess.Id;exitCode=$hostProcess.ExitCode;executable=$hostExecutable;withoutActivation=[bool]$WithoutActivation} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $output 'process.json') -Encoding utf8
if($hostProcess.ExitCode -ne 0){Get-Content -LiteralPath (Join-Path $output 'native-localization-verification-error.txt') -ErrorAction SilentlyContinue;throw 'Native localization verification failed.'}
Get-Content -LiteralPath (Join-Path $output 'native-localization-verification.json') -TotalCount 9
"Evidence: $output/native-localization-verification.json"
