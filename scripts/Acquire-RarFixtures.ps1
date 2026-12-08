param([string]$Revision='d2f7df6fc843dae356fd6b0a85971dc36fd6e757')
$ErrorActionPreference='Stop'
if($Revision -notmatch '^[0-9a-f]{40}$'){throw 'Use a full pinned source commit.'}
$workspace=Split-Path -Parent $PSScriptRoot
$output=Join-Path $workspace ('artifacts/fixtures/external-rar-'+[DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss')+'-'+[Guid]::NewGuid().ToString('N').Substring(0,8))
New-Item -ItemType Directory -Path $output | Out-Null
$records=@()
foreach($relative in @('LICENSE','test/test_reading.py','test/files/rar5-solid.rar','test/files/rar5-solid.rar.exp','test/files/rar5-psw.rar','test/files/rar5-psw.rar.exp','test/files/rar5-hpsw.rar','test/files/rar5-hpsw.rar.exp','test/files/rar5-evil-symlink-traversal.rar','test/files/rar5-hlink.rar','test/files/rar5-symlink-win.rar')){
    $url='https://raw.githubusercontent.com/markokr/rarfile/'+$Revision+'/'+$relative
    $target=Join-Path $output ([IO.Path]::GetFileName($relative))
    & curl.exe --fail --location --max-time 20 --silent --show-error --output $target $url
    if($LASTEXITCODE -ne 0){throw "Fixture fetch failed; partial files retained: $url"}
    $records+=@{source=$url;file=[IO.Path]::GetFileName($target);bytes=(Get-Item -LiteralPath $target).Length;sha256=(Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash}
}
@{repository='https://github.com/markokr/rarfile';commit=$Revision;accessedUtc=[DateTime]::UtcNow.ToString('O');purpose='Benign public archive tests only; not bundled production content';passwordSource='Pinned test/test_reading.py uses literal password';records=$records} | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $output 'provenance.json') -Encoding utf8
$output | Set-Content -LiteralPath (Join-Path $workspace 'artifacts/rar-fixtures-latest.txt') -Encoding utf8
"Evidence: $output"
