[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$PublishedDirectory,[switch]$CompleteDownload)
$ErrorActionPreference='Stop'
$workspace=Split-Path -Parent $PSScriptRoot
$output=Join-Path 'D:/GameLibraryNext-test-evidence/article-gateway' ('run-'+[DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss')+'-'+[Guid]::NewGuid().ToString('N').Substring(0,8))
$runner=Join-Path $output 'runner'
New-Item -ItemType Directory -Path $runner | Out-Null
Get-ChildItem -LiteralPath (Join-Path $workspace 'tools/Acceptance/bin/Release/net10.0') | Copy-Item -Destination $runner -Recurse
Copy-Item -LiteralPath (Join-Path $PublishedDirectory 'Library.Core.dll') -Destination (Join-Path $runner 'Library.Core.dll')
$coreHash=(Get-FileHash -LiteralPath (Join-Path $PublishedDirectory 'Library.Core.dll')).Hash
if((Get-FileHash -LiteralPath (Join-Path $runner 'Library.Core.dll')).Hash -ne $coreHash){throw 'Core copy differs.'}
@{published=$PublishedDirectory;packagedCoreSha256=$coreHash;runnerCoreSha256=$coreHash;scope='Exact published Core, anonymous actual article stages 2-7. Observation, not an automatic acceptance pass.'} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $output 'binary-proof.json') -Encoding utf8
$prior=Get-Location
try{
    Set-Location -LiteralPath $output
    $mode=if($CompleteDownload){'article-gateway-complete'}else{'article-gateway'}
    & (Join-Path $env:USERPROFILE '.dotnet/dotnet.exe') (Join-Path $runner 'Acceptance.dll') $mode (Join-Path $output 'artifacts/article-gateway')
    if($LASTEXITCODE -ne 0){throw 'Article observation failed; evidence retained.'}
}finally{Set-Location -LiteralPath $prior.Path}
if($CompleteDownload){
    $reports=@(Get-ChildItem -LiteralPath (Join-Path $output 'artifacts/article-gateway') -Recurse -File -Filter 'results.json')
    if($reports.Count -ne 1){throw 'Complete article observation report is missing or ambiguous.'}
    $observation=Get-Content -Raw -LiteralPath $reports[0].FullName | ConvertFrom-Json
    if(-not $observation.final -or -not $observation.completeDownload -or -not $observation.articleDownloadSucceeded -or @($observation.reservations | Where-Object {$_.State -eq 'complete'}).Count -eq 0){throw 'The complete article receipt/registration did not finish; inspect the retained report.'}
}
Write-Output ('Evidence: '+$output)
