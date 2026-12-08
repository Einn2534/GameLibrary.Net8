param([string]$Destination = (Join-Path $PSScriptRoot '../artifacts/fixtures'))
$ErrorActionPreference='Stop'
$fixtureRoot=[IO.Path]::GetFullPath($Destination)
New-Item -ItemType Directory -Path $fixtureRoot -Force | Out-Null
$tenRoot=Join-Path $fixtureRoot 'ten-videos'
New-Item -ItemType Directory -Path $tenRoot -Force | Out-Null
for($index=1;$index -le 10;$index++) {
 $clip=Join-Path $tenRoot ('{0:D2}.mp4' -f $index)
 if(-not (Test-Path -LiteralPath $clip)) {
  & ffmpeg -hide_banner -loglevel error -f lavfi -i 'testsrc=size=320x180:rate=15' -t 15 -c:v libx264 -pix_fmt yuv420p -metadata "title=GameLibrary fixture $index" -y $clip
  if($LASTEXITCODE -ne 0){throw 'Fixture media generation failed'}
 }
}
Set-Content -LiteralPath (Join-Path $tenRoot '01.srt') -Encoding utf8 -Value "1`n00:00:00,000 --> 00:00:10,000`nGameLibrary fixture subtitle"
$zip=Join-Path $fixtureRoot 'ten-videos.zip'
if(-not (Test-Path -LiteralPath $zip)){Compress-Archive -LiteralPath (Get-ChildItem -LiteralPath $tenRoot -File).FullName -DestinationPath $zip}
Get-FileHash -LiteralPath $zip -Algorithm SHA256 | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $fixtureRoot 'ten-videos.provenance.json') -Encoding utf8
Write-Output $zip
