param([Parameter(Mandatory=$true)][string]$Executable,[switch]$Background,[int]$Runs=3,[string]$DataSource='', [ValidateSet('ja','en')][string]$Language='ja')
$ErrorActionPreference='Stop'
if($Runs -lt 1 -or $Runs -gt 5){throw 'Use 1 through 5 startup samples.'}
$workspace=Split-Path -Parent $PSScriptRoot
$output=Join-Path $workspace ('artifacts/native-performance-'+[DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss')+'-'+[Guid]::NewGuid().ToString('N').Substring(0,8))
$dataRoot=Join-Path $output 'data'
New-Item -ItemType Directory -Path $output | Out-Null
$runtime=Join-Path $env:USERPROFILE '.dotnet/dotnet.exe'
if($DataSource.Length -gt 0){& python (Join-Path $PSScriptRoot 'copy_performance_fixture.py') $DataSource $dataRoot}else{& $runtime run --project (Join-Path $workspace 'tools/Acceptance/Acceptance.csproj') -c Release --no-build -- seed $dataRoot}
if($LASTEXITCODE -ne 0){throw 'Isolated fixture seed/copy failed.'}
& $runtime run --project (Join-Path $workspace 'tools/Acceptance/Acceptance.csproj') -c Release --no-build -- set-language $dataRoot $Language
if($LASTEXITCODE -ne 0){throw 'Isolated fixture language setting failed.'}
$hostExecutable=if([IO.Path]::IsPathRooted($Executable)){[IO.Path]::GetFullPath($Executable)}else{[IO.Path]::GetFullPath((Join-Path $workspace $Executable))}
Get-FileHash -LiteralPath $hostExecutable,(Join-Path (Split-Path $hostExecutable) 'GameLibrary.Windows.dll'),(Join-Path (Split-Path $hostExecutable) 'Library.Core.dll') | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $output 'binary-hashes.json') -Encoding utf8
@{startedUtc=[DateTime]::UtcNow.ToString('O');cpu=(Get-CimInstance Win32_Processor | Select-Object Name,NumberOfCores,NumberOfLogicalProcessors);os=(Get-CimInstance Win32_OperatingSystem | Select-Object Caption,Version,BuildNumber,TotalVisibleMemorySize,FreePhysicalMemory);disks=(Get-PhysicalDisk | Select-Object FriendlyName,MediaType,Size);runningProcesses=(Get-Process | Select-Object Id,ProcessName,CPU);conditions='Fresh seeded SQLite: 10000 Work / 100000 Media / 1000 tagged Work, synthetic absent archive references. Real self-contained WPF rendering; 5 queries x31 iterations, first warmup excluded. Includes 60 ms input debounce and ContextIdle render. Other user processes remain running; no claim of isolated hardware or cold OS disk cache.';background=[bool]$Background} | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $output 'environment.json') -Encoding utf8
$startup=@();$results=@()
for($sample=1;$sample -le $Runs;$sample++){
    $arguments=@('--data-root',('"'+$dataRoot+'"'),'--benchmark-ui','--exit-after-benchmark');if($Background){$arguments+='--benchmark-background'}
    $hostProcess=Start-Process -FilePath $hostExecutable -ArgumentList $arguments -WorkingDirectory $workspace -WindowStyle Hidden -PassThru
    if(-not $hostProcess.WaitForExit(60000)){Stop-Process -Id $hostProcess.Id;throw 'Own benchmark host timed out; evidence retained.'}
    @{id=$hostProcess.Id;exitCode=$hostProcess.ExitCode;sample=$sample;executable=$hostExecutable} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $output "run-$sample-process.json") -Encoding utf8
    if($hostProcess.ExitCode -ne 0){if(Test-Path -LiteralPath (Join-Path $dataRoot 'native-ui-benchmark-error.txt')){Get-Content -LiteralPath (Join-Path $dataRoot 'native-ui-benchmark-error.txt')};throw 'Own benchmark host reported failure.'}
    Copy-Item -LiteralPath (Join-Path $dataRoot 'native-ui-benchmark.json') -Destination (Join-Path $output "run-$sample-ui.json")
    $metrics=Get-Content -LiteralPath (Join-Path $dataRoot 'native-metrics.jsonl') | Select-Object -Last 1 | ConvertFrom-Json
    $startup+=$metrics;$queries=Get-Content -Raw -LiteralPath (Join-Path $dataRoot 'native-ui-benchmark.json') | ConvertFrom-Json;$results+=@{sample=$sample;startup=$metrics;queries=$queries}
    "Sample $sample : startup $($metrics.startupMilliseconds) ms; maximum query p95 $((($queries | Measure-Object p95 -Maximum).Maximum)) ms"
    if($Background){Copy-Item -LiteralPath (Join-Path $dataRoot 'native-background-benchmark.json') -Destination (Join-Path $output "run-$sample-background.json")}
}
$passed=@($startup | Where-Object { $_.startupMilliseconds -gt 3000 -or -not $_.keyboardFocus }).Count -eq 0 -and @($results | ForEach-Object { $_.queries } | Where-Object { $_.p95 -gt 300 }).Count -eq 0
@{passed=$passed;language=$Language;results=$results;thresholds=@{startupMilliseconds=3000;queryP95Milliseconds=300};scope='Measured WPF build and controlled corpus only. Mandatory latest physical host interaction, final release and SDK-free separate environment remain independent.'} | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $output 'result.json') -Encoding utf8
"Evidence: $output/result.json"
if(-not $passed){throw 'Native performance acceptance threshold failed.'}
