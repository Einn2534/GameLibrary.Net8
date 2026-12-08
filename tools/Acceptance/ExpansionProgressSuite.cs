using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Library.Core;

internal static class ExpansionProgressSuite
{
    sealed class Capture<T>(Action<T> action):IProgress<T>{public void Report(T value)=>action(value);}
    static void Check(bool value,string message){if(!value)throw new InvalidDataException(message);}
    public static async Task Run(string parent)
    {
        parent=Path.GetFullPath(parent);if(!parent.StartsWith(Path.GetFullPath("artifacts")+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Owned artifacts required.");
        string root=Path.Combine(parent,"run-"+DateTime.UtcNow.ToString("yyyyMMdd-HHmmss")+"-"+Store.Id()[..8]);Directory.CreateDirectory(root);var results=new List<object>();int failures=0;
        async Task Test(string name,Func<Store,string,Task<object>> action)
        {
            string path=Path.Combine(root,name);Directory.CreateDirectory(path);var store=new Store(Path.Combine(path,"db"));var settings=store.GetSettings();settings.SevenZip=Path.Combine(File.ReadAllText("artifacts/vendor-latest.txt").Trim(),"7zip-26.03/7z.exe");store.SaveSettings(settings);
            try{var evidence=await action(store,path);using var c=store.Open();Check(Equals(Store.Scalar(c,"PRAGMA integrity_check"),"ok")&&Store.Read(c,"PRAGMA foreign_key_check",r=>r.GetValue(0)).Count==0,"DB integrity");results.Add(new{name,passed=true,evidence});Console.WriteLine("PASS "+name);}
            catch(Exception e){failures++;results.Add(new{name,passed=false,error=e.ToString()});Console.WriteLine("FAIL "+name+": "+e.Message);}
            await File.WriteAllTextAsync(Path.Combine(root,"results.json"),JsonSerializer.Serialize(new{scope="Owned ZIPs and inert exe bytes, real 7-Zip stdout streaming, byte/hash progress, actual file verification, cancellation and tampering. No user archives or game execution.",results},new JsonSerializerOptions{WriteIndented=true}));
        }
        static string Archive(string path,bool empty=false)
        {
            string zip=Path.Combine(path,"owned.zip");using var archive=ZipFile.Open(zip,ZipArchiveMode.Create);byte[] bytes=new byte[262144];for(int n=0;n<bytes.Length;n++)bytes[n]=(byte)(n%251);
            if(!empty)for(int i=0;i<12;i++){using var file=archive.CreateEntry(i==0?"game.exe":$"data/日本語-{i:D2}.bin",CompressionLevel.NoCompression).Open();file.Write(bytes);}
            using(var file=archive.CreateEntry(empty?"game.exe":"empty.txt").Open()){}return zip;
        }
        await Test("real-extraction-and-three-verification-stages-report-before-commit",async(store,path)=>
        {
            string zip=Archive(path);var importer=new Importer(store);var imported=await importer.Import(zip);var events=new ConcurrentQueue<ExpansionProgress>();store.ExpansionProgress=new Capture<ExpansionProgress>(events.Enqueue);bool premature=false;
            importer.Boundary=phase=>{if(phase is "verified" or "published")premature|=events.Any(p=>p.Phase=="complete");};
            string output=await importer.Expand(imported.ArtifactId);var all=events.ToArray();string[] phases=["checking-archive","copying","verifying-archive","inspecting","extracting","verifying-content","verifying-stage","verifying-output","committing","complete"];
            foreach(string phase in phases)Check(all.Any(p=>p.Phase==phase),"Missing phase "+phase);
            Check(!premature&&all[^1].Phase=="complete"&&all[^1].Percent==100&&all[^1].Files==13&&all[^1].Bytes==12*262144,"Completion did not wait for commit or lost exact totals");
            foreach(string phase in new[]{"verifying-content","verifying-stage","verifying-output"}){var p=all.Last(p=>p.Phase==phase);Check(p.Files==13&&p.TotalFiles==13&&p.Bytes==12*262144&&p.TotalBytes==12*262144,"Verification counts differ: "+phase);}
            Check(new Catalog(store).Detail(imported.WorkId).Installations.Length==1&&Directory.EnumerateFiles(output,"*",SearchOption.AllDirectories).Count()==13,"Actual extraction missing files");
            return new{phases=all.Select(p=>p.Phase).Distinct(),final=all[^1],events=all.Length,allThreeHashPassesReported=true};
        });
        await Test("7zip-stream-reports-file-counts-and-unicode-paths-without-directory-polling",async(store,path)=>
        {
            string zip=Archive(path);var tool=new ArchiveTool(store.GetSettings());var entries=await tool.List(zip,"",default);var events=new List<ArchiveExtractionProgress>();string output=Path.Combine(path,"out");await tool.Extract(zip,output,"",default,events.Add,entries);
            Check(events.Count>3&&events.Any(p=>p.Files is >0 and <13)&&events.Any(p=>p.File?.Contains("日本語",StringComparison.Ordinal)==true),"No streamed intermediate file/Unicode progress");
            Check(events[^1].Percent==100&&events[^1].Files==13&&events[^1].Bytes==12*262144,"Tool completion totals incorrect");
            Check(events.Zip(events.Skip(1),(a,b)=>a.Percent<=b.Percent&&a.Bytes<=b.Bytes&&a.Files<=b.Files).All(x=>x),"Streamed progress regressed");return new{events=events.Count,final=events[^1]};
        });
        await Test("real-rar-stream-and-cached-verification-report-progress",async(store,path)=>
        {
            string rar=Path.Combine(path,"owned-ten-videos.rar");File.Copy(Path.GetFullPath("artifacts/fixtures/ten-videos.rar"),rar);
            var tool=new ArchiveTool(store.GetSettings());var entries=await tool.List(rar,"",default);var streamed=new List<ArchiveExtractionProgress>();await tool.Extract(rar,Path.Combine(path,"raw-out"),"",default,streamed.Add,entries);
            Check(streamed.Any(p=>p.Files>0&&p.Files<11)&&streamed[^1].Files==11&&streamed[^1].Bytes==entries.Sum(e=>e.Bytes),"RAR stream counts incorrect");
            var importer=new Importer(store);var imported=await importer.Import(rar);var events=new List<ExpansionProgress>();store.ExpansionProgress=new Capture<ExpansionProgress>(events.Add);await importer.Expand(imported.ArtifactId);events.Clear();await importer.Expand(imported.ArtifactId);
            Check(events.Any(p=>p.Phase=="verifying-existing")&&events.Any(p=>p.Phase=="verifying-output")&&!events.Any(p=>p.Phase=="extracting")&&events[^1].Phase=="complete"&&events[^1].Files==11,"Cached verification reused stale extraction progress");return new{streamedUpdates=streamed.Count,cachedPhases=events.Select(p=>p.Phase).Distinct(),final=events[^1]};
        });
        await Test("hash-progress-is-real-bytes-and-preserves-digest-and-cancellation",async(store,path)=>
        {
            string file=Path.Combine(path,"owned.bin");byte[] data=new byte[1048576];for(int i=0;i<data.Length;i++)data[i]=(byte)(i%239);await File.WriteAllBytesAsync(file,data);var done=new List<long>();string hash=await Files.Hash(file,progress:done.Add);
            Check(hash==Convert.ToHexString(SHA256.HashData(data))&&done[0]==0&&done[^1]==data.Length&&done.Count>3&&done.SequenceEqual(done.Order()),"Hash progress/digest mismatch");
            using var cancel=new CancellationTokenSource();bool cancelled=false;try{await Files.Hash(file,cancel.Token,n=>{if(n>=131072)cancel.Cancel();});}catch(OperationCanceledException){cancelled=true;}Check(cancelled,"Hash progress path ignored cancellation");return new{bytes=data.Length,updates=done.Count,cancelled};
        });
        await Test("tamper-during-verification-reports-failure-never-completion",async(store,path)=>
        {
            string zip=Archive(path);var importer=new Importer(store);var imported=await importer.Import(zip);string sourceHash=await Files.Hash(zip);var events=new List<ExpansionProgress>();store.ExpansionProgress=new Capture<ExpansionProgress>(events.Add);
            importer.Boundary=phase=>{if(phase=="verified"){using var c=store.Open();string stage=(string)Store.Scalar(c,"SELECT stagePath FROM Job WHERE kind='expand' AND target=$a",null,("$a",imported.ArtifactId))!;File.WriteAllText(Path.Combine(stage,"game.exe"),"deliberate owned tamper");}};
            bool rejected=false;try{await importer.Expand(imported.ArtifactId);}catch(InvalidDataException){rejected=true;}
            Check(rejected&&events[^1].Phase=="failed"&&!events.Any(p=>p.Phase=="complete")&&await Files.Hash(zip)==sourceHash,"Verification failure was falsely completed or source changed");return new{rejected,final=events[^1]};
        });
        await Test("cancelled-extraction-progress-retains-same-artifact-for-retry",async(store,path)=>
        {
            string zip=Archive(path);var importer=new Importer(store);var imported=await importer.Import(zip);var events=new List<ExpansionProgress>();store.ExpansionProgress=new Capture<ExpansionProgress>(events.Add);using var cancel=new CancellationTokenSource();importer.Boundary=phase=>{if(phase=="extracting")cancel.Cancel();};
            bool cancelled=false;try{await importer.Expand(imported.ArtifactId,ct:cancel.Token);}catch(OperationCanceledException){cancelled=true;}Check(cancelled&&events[^1].Phase=="cancelled"&&!events.Any(p=>p.Phase=="complete"),"Cancelled extraction reported success");
            importer.Boundary=null;await importer.Expand(imported.ArtifactId);Check(events[^1].Phase=="complete"&&new Catalog(store).Detail(imported.WorkId).Artifacts.Single().Id==imported.ArtifactId,"Retry lost original artifact");return new{cancelled,sameArtifact=imported.ArtifactId};
        });
        await Test("zero-byte-files-use-file-count-progress",async(store,path)=>
        {
            string zip=Archive(path,true);var importer=new Importer(store);var imported=await importer.Import(zip);var events=new List<ExpansionProgress>();store.ExpansionProgress=new Capture<ExpansionProgress>(events.Add);await importer.Expand(imported.ArtifactId);
            Check(events.Any(p=>p.Phase=="verifying-content"&&p.Bytes==0&&p.TotalBytes==0&&p.Files==1&&p.TotalFiles==1)&&events[^1].Phase=="complete","Zero-byte verification did not finish by file count");return new{final=events[^1]};
        });
        Console.WriteLine("Evidence: "+Path.Combine(root,"results.json"));if(failures>0)throw new Exception(failures+" progress tests failed");
    }
}
