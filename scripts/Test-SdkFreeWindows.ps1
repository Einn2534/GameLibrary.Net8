[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$PackageZip,
    [string]$EvidenceParent='',
    [switch]$ConfirmSdkFreeEnvironment,
    [switch]$DevelopmentTest,
    [switch]$PreflightOnly
)
$ErrorActionPreference='Stop'
if($ConfirmSdkFreeEnvironment -and $DevelopmentTest){throw 'Select SDK-free attestation or development test, not both.'}
if(-not [Environment]::Is64BitOperatingSystem -or -not [Environment]::Is64BitProcess){throw 'Use Windows x64 PowerShell.'}

function Assert-NoLinkAncestors([string]$Path){
    $cursor=[IO.Path]::GetFullPath($Path)
    while($cursor){
        if(Test-Path -LiteralPath $cursor){
            $item=Get-Item -LiteralPath $cursor -Force
            if(($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0){throw ('Link ancestor rejected: '+$cursor)}
        }
        $parent=[IO.Path]::GetDirectoryName($cursor)
        if($parent -eq $cursor){break}
        $cursor=$parent
    }
}
function Get-TextSha256([string]$Value){
    $hasher=[Security.Cryptography.SHA256]::Create()
    try{return ([BitConverter]::ToString($hasher.ComputeHash([Text.Encoding]::UTF8.GetBytes($Value)))).Replace('-','')}
    finally{$hasher.Dispose()}
}
function Write-Report($Value,[string]$Path){
    [IO.File]::WriteAllText($Path,($Value | ConvertTo-Json -Depth 10),[Text.UTF8Encoding]::new($false))
}

Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
public sealed class GameLibrarySdkFreeDirectoryGuard : IDisposable {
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
    public static GameLibrarySdkFreeDirectoryGuard Acquire(string path) {
        var result=new GameLibrarySdkFreeDirectoryGuard();
        try {
            var ancestors=new List<string>();
            for(var d=new DirectoryInfo(Path.GetFullPath(path));d!=null;d=d.Parent) ancestors.Add(d.FullName);
            ancestors.Reverse();
            foreach(string directory in ancestors) {
                var handle=CreateFileW(directory,0x80000000,1,IntPtr.Zero,3,0x02200000,IntPtr.Zero);
                if(handle.IsInvalid) {int error=Marshal.GetLastWin32Error();handle.Dispose();throw new IOException("Cannot protect verification directory: "+directory,new Win32Exception(error));}
                result.handles.Add(handle);FileInfo info;
                if(!GetFileInformationByHandle(handle,out info)) throw new IOException("Cannot inspect protected verification directory.",new Win32Exception(Marshal.GetLastWin32Error()));
                if((info.Attributes&0x400)!=0||(info.Attributes&0x10)==0) throw new IOException("Verification folders and ancestors must be ordinary directories: "+directory);
            }
            return result;
        } catch {result.Dispose();throw;}
    }
    public void Dispose() {for(int i=handles.Count-1;i>=0;i--)handles[i].Dispose();handles.Clear();}
}
'@

$kit=Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'sdk-free-kit.json') | ConvertFrom-Json
if((Get-FileHash -LiteralPath $PSCommandPath -Algorithm SHA256).Hash -ne $kit.scriptSha256){throw 'Verification script differs from kit metadata.'}
if(@($kit.fixtures).Count -ne 2){throw 'The kit requires exactly two fixed MP4 fixtures.'}
foreach($fixture in $kit.fixtures){
    if($fixture.name -isnot [string] -or $fixture.path -isnot [string] -or $fixture.sha256 -isnot [string] -or $fixture.sha256 -notmatch '^[0-9A-Fa-f]{64}$'){throw 'Kit fixture fields must be plain names, paths and SHA256 strings.'}
}
foreach($fixtureName in @('01.mp4','02.mp4')){
    $matches=@($kit.fixtures | Where-Object {$_.name -ceq $fixtureName})
    if($matches.Count -ne 1 -or $matches[0].path -cne ('fixtures/'+$fixtureName)){throw 'Kit fixture names and paths must match the two fixed MP4 files.'}
}
$zip=[IO.Path]::GetFullPath($PackageZip)
Assert-NoLinkAncestors $zip
if($EvidenceParent.Length -eq 0){$EvidenceParent=Join-Path $env:LOCALAPPDATA 'GameLibraryNext-SdkFree-Evidence'}
$EvidenceParent=[IO.Path]::GetFullPath($EvidenceParent)
Assert-NoLinkAncestors $EvidenceParent
$output=Join-Path $EvidenceParent ('run-'+[DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss')+'-'+[Guid]::NewGuid().ToString('N').Substring(0,8))
if(Test-Path -LiteralPath $output){throw 'Evidence output already exists.'}
New-Item -ItemType Directory -Path $output | Out-Null
Assert-NoLinkAncestors $output
$reportPath=Join-Path $output 'result.json'
$report=[ordered]@{
    createdUtc=[DateTimeOffset]::UtcNow.ToString('o'); passed=$false; sdkFreeProof=$false;
    mode=if($DevelopmentTest){'development-only'}else{'separate-sdk-free'};
    sdkFreeEnvironmentAttested=[bool]$ConfirmSdkFreeEnvironment;
    scope='Pinned ZIP validation and actual minimized WPF controls process. No physical IME, foreground focus, dialogs, game/audio/player, performance or full acceptance claim. SDK absence is the operator attestation plus the explicitly recorded directory search; hidden custom SDK installs are not exhaustively disproved.';
    output=$output; status='preflight'; error=$null
}
$zipLease=$null
$directoryGuards=@()
$fileLeases=@()
try{
    $os=Get-CimInstance -ClassName Win32_OperatingSystem
    $machineGuid=(Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Cryptography' -Name MachineGuid).MachineGuid
    $fingerprint=Get-TextSha256 ([string]$machineGuid)
    $report.environment=@{osCaption=$os.Caption;osVersion=$os.Version;osBuild=$os.BuildNumber;osArchitecture=$os.OSArchitecture;powerShellVersion=$PSVersionTable.PSVersion.ToString();osInstallationFingerprintSha256=$fingerprint;separateInstallation=($fingerprint -ne $kit.developmentInstallationFingerprintSha256)}
    $sdkDirectories=@()
    foreach($value in @($env:ProgramFiles,${env:ProgramFiles(x86)})){if($value){$sdkDirectories+=Join-Path $value 'dotnet/sdk'}}
    if($env:USERPROFILE){$sdkDirectories+=Join-Path $env:USERPROFILE '.dotnet/sdk'}
    foreach($value in @($env:DOTNET_ROOT,$env:DOTNET_ROOT_X64,${env:DOTNET_ROOT(x86)})){if($value){$sdkDirectories+=Join-Path $value 'sdk'}}
    $dotnetCommands=@(Get-Command dotnet -All -ErrorAction SilentlyContinue)
    $unknownCommands=@($dotnetCommands | Where-Object {$_.CommandType -ne 'Application'})
    foreach($command in @($dotnetCommands | Where-Object {$_.CommandType -eq 'Application'})){$sdkDirectories+=Join-Path (Split-Path -Parent $command.Source) 'sdk'}
    $sdkSearch=@();$sdkFound=@()
    foreach($directory in @($sdkDirectories | Sort-Object -Unique)){
        $exists=Test-Path -LiteralPath $directory
        $children=@();if($exists){$children=@(Get-ChildItem -LiteralPath $directory -Force | Select-Object -ExpandProperty Name)}
        $sdkSearch+=@{directory=$directory;exists=$exists;entries=$children}
        if($children.Count -gt 0){$sdkFound+=$directory}
    }
    $report.sdkObservation=@{searchedDirectories=$sdkSearch;detectedSdkDirectories=$sdkFound;unknownDotnetCommands=@($unknownCommands | ForEach-Object {$_.CommandType.ToString()});dotnetExecutablePaths=@($dotnetCommands | Where-Object {$_.CommandType -eq 'Application'} | Select-Object -ExpandProperty Source);sdkDetected=($sdkFound.Count -gt 0)}
    $zipLease=[IO.File]::Open($zip,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
    $zipHash=(Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash
    $report.package=@{zipSha256=$zipHash;zipBytes=$zipLease.Length;expectedManifestSha256=$kit.manifestSha256}
    if($zipHash -ne $kit.zipSha256 -or $zipLease.Length -ne $kit.zipBytes){throw 'Package ZIP differs from pinned candidate.'}
    $prerequisites=($report.environment.separateInstallation -and $ConfirmSdkFreeEnvironment -and $sdkFound.Count -eq 0 -and $unknownCommands.Count -eq 0)
    $report.sdkFreePrerequisitesSatisfied=$prerequisites
    if($PreflightOnly){$report.status='preflight-only';Write-Report $report $reportPath;Write-Output ('Evidence: '+$reportPath);return}
    if(-not $DevelopmentTest -and -not $prerequisites){throw 'Separate SDK-free prerequisites are unproved; see environment/sdkObservation. No app was launched.'}
    $app=Join-Path $output 'app'
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $directoryGuards += [GameLibrarySdkFreeDirectoryGuard]::Acquire($output)
    [IO.Compression.ZipFile]::ExtractToDirectory($zip,$app)
    $directoryGuards += [GameLibrarySdkFreeDirectoryGuard]::Acquire($app)
    $manifestPath=Join-Path $app 'release-manifest.json'
    $fileLeases += [IO.File]::Open($manifestPath,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
    if((Get-FileHash -LiteralPath $manifestPath -Algorithm SHA256).Hash -ne $kit.manifestSha256){throw 'Release manifest differs from pinned candidate.'}
    $manifest=Get-Content -Raw -Encoding UTF8 -LiteralPath $manifestPath | ConvertFrom-Json
    $prefix=$app+[IO.Path]::DirectorySeparatorChar
    $paths=@{}
    $protectedDirectories=@{}
    foreach($entry in $manifest.files){
        $file=[IO.Path]::GetFullPath((Join-Path $app $entry.path))
        if(-not $file.StartsWith($prefix,[StringComparison]::OrdinalIgnoreCase) -or $paths.ContainsKey($file)){throw 'Manifest path escaped or duplicated.'}
        $paths[$file]=$true;Assert-NoLinkAncestors $file
        $parentDirectory=[IO.Path]::GetDirectoryName($file)
        if(-not $protectedDirectories.ContainsKey($parentDirectory)){
            $directoryGuards += [GameLibrarySdkFreeDirectoryGuard]::Acquire($parentDirectory)
            $protectedDirectories[$parentDirectory]=$true
        }
        $fileLeases += [IO.File]::Open($file,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
        if((Get-Item -LiteralPath $file).Length -ne $entry.bytes -or (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $entry.sha256){throw ('Package file mismatch: '+$entry.path)}
    }
    if($paths.Count -ne $kit.manifestFiles -or @(Get-ChildItem -LiteralPath $app -Recurse -File -Force).Count -ne ($paths.Count+1)){throw 'Unexpected package file count.'}
    $report.checkedFiles=$paths.Count
    $fixtureFolder=Join-Path $output 'artifacts/fixtures/ten-videos'
    New-Item -ItemType Directory -Path $fixtureFolder | Out-Null
    $directoryGuards += [GameLibrarySdkFreeDirectoryGuard]::Acquire($fixtureFolder)
    $directoryGuards += [GameLibrarySdkFreeDirectoryGuard]::Acquire((Join-Path $PSScriptRoot 'fixtures'))
    foreach($fixture in $kit.fixtures){
        $source=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot $fixture.path))
        if(-not $source.StartsWith($PSScriptRoot+[IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase)){throw 'Fixture path escaped kit.'}
        Assert-NoLinkAncestors $source
        if((Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash -ne $fixture.sha256){throw 'Kit fixture differs from recorded SHA.'}
        $target=[IO.Path]::GetFullPath((Join-Path $fixtureFolder $fixture.name))
        if(-not $target.StartsWith($fixtureFolder+[IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase) -or [IO.Path]::GetDirectoryName($target) -ne $fixtureFolder){throw 'Fixture destination escaped the fresh fixture folder.'}
        Assert-NoLinkAncestors $target
        $sourceLease=[IO.File]::Open($source,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
        try{
            if((Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash -ne $fixture.sha256){throw 'Protected fixture differs from recorded SHA.'}
            $targetLease=[IO.File]::Open($target,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
            try{$sourceLease.CopyTo($targetLease);$targetLease.Flush($true)}
            finally{$targetLease.Dispose()}
        }
        finally{$sourceLease.Dispose()}
        $fileLeases += [IO.File]::Open($target,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
        if((Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -ne $fixture.sha256){throw 'Fixture copy differs.'}
    }
    $data=Join-Path $output 'artifacts/fresh-empty-library'
    $candidate=Join-Path $app 'GameLibrary.Windows.exe'
    foreach($entry in $manifest.files){
        $file=[IO.Path]::GetFullPath((Join-Path $app $entry.path))
        if((Get-Item -LiteralPath $file).Length -ne $entry.bytes -or (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $entry.sha256){throw 'Protected package changed before launch.'}
    }
    $hostArguments='--data-root "'+$data+'" --verify-drafts --verify-without-activation --exit-after-benchmark'
    $process=Start-Process -FilePath $candidate -ArgumentList $hostArguments -WorkingDirectory $output -WindowStyle Hidden -PassThru
    $report.processId=$process.Id
    if(-not $process.WaitForExit(45000)){
        if(-not $process.HasExited){Stop-Process -Id $process.Id}
        throw 'Owned WPF verification host timed out; evidence retained.'
    }
    $report.exitCode=$process.ExitCode
    if($process.ExitCode -ne 0){throw 'Actual packaged WPF process failed.'}
    $controlledPath=Join-Path $data 'native-draft-verification.json'
    $controlled=Get-Content -LiteralPath $controlledPath -Raw -Encoding UTF8 | ConvertFrom-Json
    if(@($controlled.results).Count -ne $kit.controlledCases -or @($controlled.results | Where-Object {-not $_.passed}).Count -ne 0){throw 'Actual WPF controlled checks incomplete or failed.'}
    $nonActivation=Get-Content -LiteralPath (Join-Path $data 'nonactivating-verification.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    if($nonActivation.showActivated -or $nonActivation.showInTaskbar -or $nonActivation.windowState -ne 'Minimized'){throw 'Host did not use the required nonactivating mode.'}
    $report.controlled=$controlled
    $report.controlledReportSha256=(Get-FileHash -LiteralPath $controlledPath -Algorithm SHA256).Hash
    $report.database=@{path=(Join-Path $data 'library.sqlite');sha256=(Get-FileHash -LiteralPath (Join-Path $data 'library.sqlite') -Algorithm SHA256).Hash;scope='Actual DB retained after normal host exit. Host checks integrity/FKs before producing its successful controlled report; this script does not independently query SQLite.'}
    $report.binarySha256=@{core=(Get-FileHash -LiteralPath (Join-Path $app 'Library.Core.dll') -Algorithm SHA256).Hash;native=(Get-FileHash -LiteralPath (Join-Path $app 'GameLibrary.Windows.dll') -Algorithm SHA256).Hash;exe=(Get-FileHash -LiteralPath $candidate -Algorithm SHA256).Hash}
    foreach($entry in $manifest.files){
        $file=[IO.Path]::GetFullPath((Join-Path $app $entry.path))
        if((Get-Item -LiteralPath $file).Length -ne $entry.bytes -or (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $entry.sha256){throw 'Protected package changed during host execution.'}
    }
    if((Get-FileHash -LiteralPath $manifestPath -Algorithm SHA256).Hash -ne $kit.manifestSha256){throw 'Protected manifest changed during host execution.'}
    $report.packageProtection=@{fileLeases=$fileLeases.Count;directoryGuards=$directoryGuards.Count;scope='Share-read file and directory handles held from validation through actual host exit and final revalidation.'}
    $report.passed=$true;$report.sdkFreeProof=([bool]$prerequisites -and -not $DevelopmentTest);$report.status='controlled-host-complete'
    Write-Report $report $reportPath
    Write-Output ('Evidence: '+$reportPath)
}
catch{
    $report.status='failed-or-unproved';$report.error=$_.Exception.Message
    Write-Report $report $reportPath
    throw
}
finally{
    for($leaseIndex=$fileLeases.Count-1;$leaseIndex -ge 0;$leaseIndex--){$fileLeases[$leaseIndex].Dispose()}
    for($guardIndex=$directoryGuards.Count-1;$guardIndex -ge 0;$guardIndex--){$directoryGuards[$guardIndex].Dispose()}
    if($zipLease){$zipLease.Dispose()}
}
