using Library.Core;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal static class EnvironmentSuite
{
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern uint QueryDosDevice(string name,StringBuilder target,int capacity);
    static string? Mapping(string drive)
    {
        var buffer=new StringBuilder(32768);if(QueryDosDevice(drive,buffer,buffer.Capacity)!=0)return buffer.ToString();
        int error=Marshal.GetLastWin32Error();if(error==2)return null;throw new Win32Exception(error);
    }
    static void Check(bool condition,string message){if(!condition)throw new InvalidDataException(message);}
    static async Task Subst(string drive,string target)
    {
        var start=new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),"subst.exe")){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};
        start.ArgumentList.Add(drive);start.ArgumentList.Add(target);using var process=Process.Start(start)!;string error=await process.StandardError.ReadToEndAsync();await process.WaitForExitAsync();Check(process.ExitCode==0,"Owned subst operation failed: "+error);
    }
    static async Task RemoveOwnedMapping(string drive,string target)
    {
        Check(Mapping(drive)==@"\??\"+Path.GetFullPath(target),"Drive mapping changed; refusing to remove it");await Subst(drive,"/D");Check(Mapping(drive)==null,"Owned drive mapping was not removed");
    }
    static object Stable(Store store)
    {
        using var c=store.Open();
        return new{
            works=Store.Read(c,"SELECT id,title,kind,description FROM Work ORDER BY id",r=>new{Id=r.GetString(0),Title=r.GetString(1),Kind=r.GetString(2),Description=r.GetString(3)}),
            media=Store.Read(c,"SELECT id,workId,title,ordinal FROM MediaItem ORDER BY id",r=>new{Id=r.GetString(0),Work=r.GetString(1),Title=r.GetString(2),Ordinal=r.GetInt32(3)}),
            artifacts=Store.Read(c,"SELECT id,sha256,bytes,format FROM Artifact ORDER BY id",r=>new{Id=r.GetString(0),Sha256=r.GetString(1),Bytes=r.GetInt64(2),Format=r.GetString(3)}),
            links=Store.Read(c,"SELECT workId,artifactId,releaseId FROM WorkArtifact ORDER BY workId,artifactId",r=>new{Work=r.GetString(0),Artifact=r.GetString(1),Release=r.IsDBNull(2)?null:r.GetString(2)}),
            tags=Store.Read(c,"SELECT id,name,normalized FROM Tag ORDER BY id",r=>new{Id=r.GetString(0),Name=r.GetString(1),Normalized=r.GetString(2)}),
            overrides=Store.Read(c,"SELECT targetType,targetId,tagId,action FROM TagOverride ORDER BY targetType,targetId,tagId",r=>new{Type=r.GetString(0),Target=r.GetString(1),Tag=r.GetString(2),Action=r.GetString(3)})
        };
    }
    static async Task<object> Offline(string root)
    {
        string input=Path.Combine(root,"drive-input"),clips=Path.Combine(input,"clips");Directory.CreateDirectory(clips);
        foreach(string name in new[]{"01.mp4","02.mp4"})File.Copy(Path.GetFullPath("artifacts/fixtures/ten-videos/"+name),Path.Combine(clips,name));
        string zip=Path.Combine(input,"ten-videos.zip");File.Copy(Path.GetFullPath("artifacts/fixtures/ten-videos.zip"),zip);string originalZipHash=await Files.Hash(zip);
        string drive=Enumerable.Range('T',7).Reverse().Select(letter=>((char)letter)+":").FirstOrDefault(name=>Mapping(name)==null&&!Directory.GetLogicalDrives().Contains(name+"\\",StringComparer.OrdinalIgnoreCase))??throw new IOException("No unused T–Z drive letter");
        bool mapped=false;var store=new Store(Path.Combine(root,"data"));var settings=store.GetSettings();settings.SevenZip=Path.GetFullPath(Environment.GetEnvironmentVariable("GAMELIBRARY_TEST_SEVENZIP")??throw new InvalidOperationException("Pinned test 7-Zip required"));store.SaveSettings(settings);var importer=new Importer(store);var catalog=new Catalog(store);
        try
        {
            await Subst(drive,input);mapped=true;Check(Mapping(drive)==@"\??\"+Path.GetFullPath(input),"Owned drive mapping differs");
            string mappedFolder=drive+@"\clips",mappedZip=drive+@"\ten-videos.zip";
            var folder=await importer.Import(mappedFolder);var archive=await importer.Import(mappedZip);string media=catalog.Detail(folder.WorkId).Media.First().Id;
            catalog.SetTag("work",[folder.WorkId,archive.WorkId],"所在復帰後も保持","add");catalog.SetTag("media",[media],"この一本だけ保持","add");
            string before=JsonSerializer.Serialize(Stable(store));await File.WriteAllTextAsync(Path.Combine(root,"registered-state.json"),before);
            var presence=new Presence(store);var initial=new[]{await presence.Refresh(folder.WorkId),await presence.Refresh(archive.WorkId)};
            Check(initial[0].State=="available"&&initial[1].State=="stored","Mounted copied inputs unavailable");
            await RemoveOwnedMapping(drive,input);mapped=false;Check(!new DriveInfo(drive).IsReady&&!File.Exists(mappedZip),"Temporary drive did not become absent");
            var offline=new[]{await presence.Refresh(folder.WorkId),await presence.Refresh(archive.WorkId)};
            Check(offline.All(row=>row.State=="offline"&&row.Error?.Contains("ドライブが不在") == true),"Drive absence reason not retained");
            var refusal=new List<string>();
            async Task Refuse(string name,Func<Task> action){try{await action();throw new InvalidDataException(name+" unexpectedly succeeded");}catch(FileNotFoundException e){refusal.Add(name+": "+e.Message);}}
            await Refuse("import",async()=>{await importer.Import(mappedZip);});await Refuse("expand",async()=>{await importer.Expand(archive.ArtifactId);});await Refuse("playback-path",async()=>{await importer.MediaPath(media);});
            Check(before==JsonSerializer.Serialize(Stable(store)),"Absence or refusal changed library identities/tags");
            await File.WriteAllTextAsync(Path.Combine(root,"offline-state.json"),JsonSerializer.Serialize(new{Stable=Stable(store),Presence=offline,Refusals=refusal},new JsonSerializerOptions{WriteIndented=true}));
            Check(Mapping(drive)==null,"Drive letter was reassigned externally; refusing reconnection");await Subst(drive,input);mapped=true;
            var reconnected=new[]{await presence.Refresh(folder.WorkId),await presence.Refresh(archive.WorkId)};var folderAgain=await importer.Import(mappedFolder);var archiveAgain=await importer.Import(mappedZip);
            Check(folderAgain.WorkId==folder.WorkId&&folderAgain.ArtifactId==folder.ArtifactId&&archiveAgain.WorkId==archive.WorkId&&archiveAgain.ArtifactId==archive.ArtifactId,"Reconnection changed fixed identities");
            Check(before==JsonSerializer.Serialize(Stable(store))&&reconnected[0].State=="available"&&reconnected[1].State=="stored","Reconnection changed tags/parent-child links or remained absent");
            Check(await Files.Hash(zip)==originalZipHash&&await importer.MediaPath(media)==Path.Combine(mappedFolder,"01.mp4"),"Copied archive or playback source changed");
            return new{scope="Actual Windows unused owned subst drive: connected/absent/reconnected. No H/E drive or physical disk disconnected; actual Core/SQLite/files and playback-path refusal, no external player/UI.",drive,input,originalZipHash,initial,offline,reconnected,refusal,folder,archive,media,Stable=Stable(store)};
        }
        finally{if(mapped)await RemoveOwnedMapping(drive,input);}
    }
    static async Task<object> Capacity(string root)
    {
        string workspace=Path.GetFullPath(Environment.GetEnvironmentVariable("GAMELIBRARY_TEST_WORKSPACE")??throw new InvalidOperationException("Explicit test workspace required"));
        Check(workspace.Equals(@"C:\Users\einn\makuro\GameLibrary",StringComparison.OrdinalIgnoreCase),"Capacity test workspace differs");
        string constrained=Path.Combine(workspace,"artifacts","capacity-preflight-"+Store.Id());
        long available=new DriveInfo("C:").AvailableFreeSpace,bytes=1024L*1024*1024;
        Check(available<bytes&&available>32L*1024*1024,"Safe existing C: capacity condition is unavailable; do not fill disk");
        string zip=Path.Combine(root,"one-gib.zip");byte[] zeros=new byte[1024*1024];using var digest=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using(var file=new FileStream(zip,FileMode.CreateNew))using(var archive=new ZipArchive(file,ZipArchiveMode.Create))
        {
            using var payload=archive.CreateEntry("payload.bin",CompressionLevel.Optimal).Open();for(int i=0;i<1024;i++){await payload.WriteAsync(zeros);digest.AppendData(zeros);}
        }
        string expected=Convert.ToHexString(digest.GetHashAndReset()),archiveHash=await Files.Hash(zip);Check(new FileInfo(zip).Length<16*1024*1024,"Capacity ZIP unexpectedly large");
        var store=new Store(Path.Combine(root,"data"));var settings=store.GetSettings();settings.SevenZip=Path.GetFullPath(Environment.GetEnvironmentVariable("GAMELIBRARY_TEST_SEVENZIP")??throw new InvalidOperationException("Pinned test 7-Zip required"));settings.ExpandedRoot=constrained;store.SaveSettings(settings);
        var importer=new Importer(store);var first=await importer.Import(zip);new Catalog(store).SetTag("work",[first.WorkId],"容量不足後も保持","add");string before=JsonSerializer.Serialize(Stable(store));
        importer.Boundary=phase=>{if(phase=="extracting")throw new InvalidOperationException("Free space changed; stopped before extraction to protect C:");};
        IOException? failure=null;try{await importer.Expand(first.ArtifactId);}catch(IOException e){failure=e;}
        Check(failure?.Message=="展開先の空き容量が不足しています。","Actual capacity preflight did not refuse; evidence retained");
        string stage;object failedJob;using(var c=store.Open())
        {
            var job=Store.Read(c,"SELECT id,state,phase,error,stagePath,outputPath FROM Job WHERE kind='expand' ORDER BY updatedUtc DESC LIMIT 1",r=>new{Id=r.GetString(0),State=r.GetString(1),Phase=r.GetString(2),Error=r.GetString(3),Stage=r.GetString(4),Output=r.GetString(5)}).Single();
            Check(job.State=="failed"&&job.Error==failure!.Message&&job.Stage.StartsWith(constrained+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase),"Failed capacity job/root/reason differs");stage=job.Stage;failedJob=job;
            Check(Convert.ToInt32(Store.Scalar(c,"SELECT COUNT(*) FROM Materialization"))==0,"Capacity rejection reported materialized success");
        }
        string copiedArchive=Path.Combine(Path.GetDirectoryName(stage)!,"input.zip");Check(!Directory.EnumerateFileSystemEntries(stage).Any()&&await Files.Hash(copiedArchive)==archiveHash&&before==JsonSerializer.Serialize(Stable(store)),"Capacity failure changed source/library or extracted payload");
        long freeAfterFailure=new DriveInfo("C:").AvailableFreeSpace;await File.WriteAllTextAsync(Path.Combine(root,"capacity-rejection.json"),JsonSerializer.Serialize(new{bytes,available,freeAfterFailure,constrained,failedJob,archiveHash,Stable=Stable(store)},new JsonSerializerOptions{WriteIndented=true}));
        settings.ExpandedRoot=Path.Combine(root,"sufficient-space");store.SaveSettings(settings);importer.Boundary=null;string expanded=await importer.Expand(first.ArtifactId);string payloadPath=Path.Combine(expanded,"payload.bin");
        Check(new FileInfo(payloadPath).Length==bytes&&await Files.Hash(payloadPath)==expected,"Actual D: expansion does not match the real one GiB ZIP payload");
        var again=await importer.Import(zip);Check(again.WorkId==first.WorkId&&again.ArtifactId==first.ArtifactId&&before==JsonSerializer.Serialize(Stable(store))&&await Files.Hash(zip)==archiveHash,"Capacity retry duplicated/changed identities, tags or original ZIP");
        return new{scope="Actual C: free space smaller than real ZIP payload; preflight rejects before extraction. No disk deliberately filled, no intermediate ERROR_DISK_FULL claim. Retry to owned D: extracts and verifies one GiB.",bytes,available,freeAfterFailure,constrained,failedJob,copiedArchive,archiveHash,payloadSha256=expected,expanded,first,again,Stable=Stable(store)};
    }
    public static async Task Run(string parent)
    {
        parent=Path.GetFullPath(parent);Check(parent.StartsWith(@"D:\GameLibraryNext-test-evidence\",StringComparison.OrdinalIgnoreCase),"Owned D: evidence root required");
        string root=Path.Combine(parent,"run-"+DateTime.UtcNow.ToString("yyyyMMdd-HHmmss")+"-"+Store.Id()[..8]);Directory.CreateDirectory(root);var results=new List<object>();int failed=0;
        foreach(var(name,test) in new(string,Func<string,Task<object>>)[]{("R04-owned-drive-absence",Offline),("R04-actual-capacity-preflight-retry",Capacity)})
        {
            string folder=Path.Combine(root,name);Directory.CreateDirectory(folder);
            try{object evidence=await test(folder);var store=new Store(Path.Combine(folder,"data"));using var c=store.Open();Check((string?)Store.Scalar(c,"PRAGMA integrity_check")=="ok"&&Store.Read(c,"PRAGMA foreign_key_check",r=>r.GetValue(0)).Count==0,"DB integrity/FK");results.Add(new{name,passed=true,evidence});Console.WriteLine("PASS "+name);}
            catch(Exception e){failed++;results.Add(new{name,passed=false,error=e.ToString()});Console.WriteLine("FAIL "+name+": "+e.Message);}
            await File.WriteAllTextAsync(Path.Combine(root,"results.json"),JsonSerializer.Serialize(results,new JsonSerializerOptions{WriteIndented=true}));
        }
        Console.WriteLine("Evidence: "+root);if(failed>0)throw new InvalidDataException("Environment acceptance failed");
    }
}
