# Windows PowerShell 5.1 or PowerShell 7. No SDK, administrator rights or policy changes.
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
public sealed class GameLibraryToolDirectoryGuard : IDisposable {
    [StructLayout(LayoutKind.Sequential)] struct FileInfo {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern SafeFileHandle CreateFileW(string path,uint access,uint sharing,IntPtr security,uint mode,uint flags,IntPtr template);
    [DllImport("kernel32.dll", SetLastError=true)]
    static extern bool GetFileInformationByHandle(SafeFileHandle handle,out FileInfo info);
    readonly List<SafeFileHandle> handles=new List<SafeFileHandle>();
    public static GameLibraryToolDirectoryGuard Acquire(string path) {
        var result=new GameLibraryToolDirectoryGuard();
        try {
            var ancestors=new List<string>();
            for(var d=new DirectoryInfo(Path.GetFullPath(path));d!=null;d=d.Parent) ancestors.Add(d.FullName);
            ancestors.Reverse();
            foreach(string directory in ancestors) {
                var handle=CreateFileW(directory,0x80000000,1,IntPtr.Zero,3,0x02200000,IntPtr.Zero);
                if(handle.IsInvalid) {int error=Marshal.GetLastWin32Error();handle.Dispose();throw new IOException("Cannot protect tool directory: "+directory,new Win32Exception(error));}
                result.handles.Add(handle);FileInfo info;
                if(!GetFileInformationByHandle(handle,out info)) throw new IOException("Cannot inspect protected tool directory.",new Win32Exception(Marshal.GetLastWin32Error()));
                if((info.Attributes&0x400)!=0||(info.Attributes&0x10)==0) throw new IOException("Tool folders and their ancestors must be ordinary directories: "+directory);
            }
            return result;
        } catch {result.Dispose();throw;}
    }
    public void Dispose() {for(int i=handles.Count-1;i>=0;i--)handles[i].Dispose();handles.Clear();}
}
'@
$directoryGuards = @()
$fileLeases = @()
try {
$directoryGuards += [GameLibraryToolDirectoryGuard]::Acquire($PSScriptRoot)
$toolRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'tools'))
$destination = Join-Path $toolRoot 'ffmpeg'
$expected = @{ 'ffmpeg.exe'='3256173F3F8BFFD7DF12227C68ADF68025EDB1832273A9530688A7BB1ED8EDEC'; 'ffprobe.exe'='F0D36ECBBDD3BCFAC3EFA078C96C7271C2E68B3810595552AC3B7F17E9A65C52' }
$packageHash = '60F467265B1E312373DBCD92200C2618A74850F98D3D078E94296BB3FA2047BA'
$expectedAssets = @{} + $expected
$expectedAssets['LICENSE'] = '8CEB4B9EE5ADEDDE47B31E975C1D90C73AD27B6B165A1DCD80C7C545EB65B903'
$expectedAssets['README.txt'] = '0342DE6BB39DD421CBEC2C00D89AD274B640D75AD3F2CAB09FFD647CE2D8F949'
function Assert-VideoProvenance([string]$markerPath) {
    if ((Get-Item -LiteralPath $markerPath).Length -gt 65536) { throw 'Video provenance is oversized. The folder was retained.' }
    $record = Get-Content -Raw -LiteralPath $markerPath | ConvertFrom-Json
    if ($record.packageSha256 -ne $packageHash) { throw 'Video provenance differs. The folder was retained; use a fresh app folder or select verified tools manually.' }
    foreach ($assetName in $expectedAssets.Keys) {
        if ($record.assetSha256.$assetName -ne $expectedAssets[$assetName]) { throw ('Video provenance is incomplete or differs: ' + $assetName) }
    }
    foreach ($assetName in $expected.Keys) {
        if ($record.toolSha256.$assetName -ne $expected[$assetName]) { throw ('Video tool provenance differs: ' + $assetName) }
    }
}
if (Test-Path -LiteralPath $toolRoot) { $directoryGuards += [GameLibraryToolDirectoryGuard]::Acquire($toolRoot) }
if (Test-Path -LiteralPath $destination) {
    $directoryGuards += [GameLibraryToolDirectoryGuard]::Acquire($destination)
    if (-not (Test-Path -LiteralPath (Join-Path $destination 'provenance.json')) -or -not (Test-Path -LiteralPath (Join-Path $destination 'LICENSE')) -or -not (Test-Path -LiteralPath (Join-Path $destination 'README.txt'))) { throw 'Existing video setup is incomplete. It was retained; extract the app ZIP to a fresh folder and retry, or configure verified tools manually in settings.' }
    foreach ($name in @('provenance.json','ffmpeg.exe','ffprobe.exe','LICENSE','README.txt')) {
        $fileLeases += [IO.File]::Open((Join-Path $destination $name),[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
    }
    Assert-VideoProvenance (Join-Path $destination 'provenance.json')
    foreach ($name in $expectedAssets.Keys) {
        if ((Get-FileHash -LiteralPath (Join-Path $destination $name) -Algorithm SHA256).Hash -ne $expectedAssets[$name]) { throw 'Existing video assets differ. They were retained; use a fresh app folder or configure verified tools manually.' }
    }
    Write-Output 'Verified existing FFmpeg 9.0.2 and ffprobe. Restart GameLibrary to detect them.'
    return
}
New-Item -ItemType Directory -Path $toolRoot -Force | Out-Null
$directoryGuards += [GameLibraryToolDirectoryGuard]::Acquire($toolRoot)
$stage = Join-Path $toolRoot ('.ffmpeg-setup-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $stage | Out-Null
$directoryGuards += [GameLibraryToolDirectoryGuard]::Acquire($stage)
$url = 'https://www.gyan.dev/ffmpeg/builds/packages/ffmpeg-9.0.2-essentials_build.zip'
$package = Join-Path $stage 'ffmpeg-9.0.2.zip'
Write-Output 'Downloading the pinned FFmpeg package directly from its producer (about 109 MB).'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
Add-Type -AssemblyName System.Net.Http
$http=New-Object Net.Http.HttpClient
$deadline=New-Object Threading.CancellationTokenSource
$deadline.CancelAfter(180000)
try {
    $response=$http.GetAsync($url,[Net.Http.HttpCompletionOption]::ResponseHeadersRead,$deadline.Token).GetAwaiter().GetResult()
    try {
        $response.EnsureSuccessStatusCode() | Out-Null
        $incoming=$response.Content.ReadAsStreamAsync().GetAwaiter().GetResult()
        try {
            $download=[IO.File]::Open($package,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
            try {$null=$incoming.CopyToAsync($download,81920,$deadline.Token).GetAwaiter().GetResult();$download.Flush($true)} finally {$download.Dispose()}
        } finally {$incoming.Dispose()}
    } finally {$response.Dispose()}
} finally {$deadline.Dispose();$http.Dispose()}
$fileLeases += [IO.File]::Open($package,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
if ((Get-FileHash -LiteralPath $package -Algorithm SHA256).Hash -ne $packageHash) { throw 'Video package checksum mismatch. Nothing was published; the staging download was retained.' }
$ready = $destination
New-Item -ItemType Directory -Path $ready | Out-Null
$readyGuard=[GameLibraryToolDirectoryGuard]::Acquire($ready)
try {
Add-Type -AssemblyName System.IO.Compression.FileSystem
$assetHashes=@{}
$archive=[IO.Compression.ZipFile]::OpenRead($package)
try {
foreach ($name in @('ffmpeg.exe','ffprobe.exe','LICENSE','README.txt')) {
    $relative=if($name.EndsWith('.exe')){'bin/'+$name}else{$name}
    $matches=@($archive.Entries | Where-Object { $_.FullName -ceq ('ffmpeg-9.0.2-essentials_build/'+$relative) })
    if($matches.Count -ne 1){throw ('Expected exactly one producer ZIP entry: '+$name)}
    $input=$matches[0].Open()
    try {
        $sha=[Security.Cryptography.SHA256]::Create()
        try {$assetHashes[$name]=[BitConverter]::ToString($sha.ComputeHash($input)).Replace('-','')} finally {$sha.Dispose()}
    } finally {$input.Dispose()}
    $input=$matches[0].Open()
    try {
        $output=[IO.File]::Open((Join-Path $ready $name),[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
        try {$input.CopyTo($output);$output.Flush($true)} finally {$output.Dispose()}
    } finally {$input.Dispose()}
}
} finally {$archive.Dispose()}
foreach ($name in $assetHashes.Keys) {
    $file = Join-Path $ready $name
    $fileLeases += [IO.File]::Open($file,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
    if ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $assetHashes[$name] -or $assetHashes[$name] -ne $expectedAssets[$name]) { throw ('Extracted asset checksum mismatch: ' + $name) }
}
$provenance=@{ receivedUtc=[DateTimeOffset]::UtcNow.ToString('O'); powerShellVersion=$PSVersionTable.PSVersion.ToString(); url=$url; packageSha256=$packageHash; toolSha256=$expected; assetSha256=$assetHashes; source='https://www.gyan.dev/ffmpeg/builds/'; license='GPLv3; original producer LICENSE and README retained'; scope='Direct end-user download. FFmpeg binaries are not included in the GameLibrary distribution archive.' } | ConvertTo-Json -Depth 4
$provenanceBytes=([Text.UTF8Encoding]::new($false)).GetBytes($provenance)
$markerPath=Join-Path $ready 'provenance.json'
$marker=[IO.File]::Open($markerPath,[IO.FileMode]::CreateNew,[IO.FileAccess]::ReadWrite,[IO.FileShare]::Read)
$fileLeases += $marker
$marker.Write($provenanceBytes,0,$provenanceBytes.Length);$marker.Flush($true)
Assert-VideoProvenance $markerPath
} finally {$readyGuard.Dispose()}
Write-Output 'Verified FFmpeg 9.0.2 and ffprobe are ready. Restart GameLibrary to detect them. The original ZIP and staging files remain available.'
} finally {
    for($leaseIndex=$fileLeases.Count-1;$leaseIndex -ge 0;$leaseIndex--){$fileLeases[$leaseIndex].Dispose()}
    for($guardIndex=$directoryGuards.Count-1;$guardIndex -ge 0;$guardIndex--){$directoryGuards[$guardIndex].Dispose()}
}
