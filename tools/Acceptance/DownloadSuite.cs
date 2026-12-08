using Library.Core;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;

internal static class DownloadSuite
{
    const string Url="https://drive.google.com/file/d/0B9P1L--7Wd2vU3VUVlFnbTgtS2c/view?usp=sharing";
    const string Expected="284E3029CCE3AE5EE0B05866100E300046359F53AE4C77FE6B34C05AA7A72CEE";
    public static async Task Run(string parent)
    {
        parent=Path.GetFullPath(parent);if(!parent.StartsWith(Path.GetFullPath("artifacts")+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Download tests require isolated artifacts root.");string root=Path.Combine(parent,"run-"+DateTime.UtcNow.ToString("yyyyMMdd-HHmmss")+"-"+Store.Id()[..8]);Directory.CreateDirectory(root);var results=new List<object>();int failures=0;
        async Task Test(string name,Func<Store,string,Task<object>> body)
        {
            string path=Path.Combine(root,name);Directory.CreateDirectory(path);var store=new Store(Path.Combine(path,"db"));
            try{object evidence=await body(store,path);using var c=store.Open();Check((string?)Store.Scalar(c,"PRAGMA integrity_check")=="ok"&&Store.Read(c,"PRAGMA foreign_key_check",r=>r.GetValue(0)).Count==0,"integrity/FK");results.Add(new{name,passed=true,evidence});Console.WriteLine("PASS "+name);}catch(Exception e){failures++;results.Add(new{name,passed=false,error=e.ToString()});Console.WriteLine("FAIL "+name+" "+e.Message);}
            await File.WriteAllTextAsync(Path.Combine(root,"results.json"),JsonSerializer.Serialize(new{scope="Actual anonymous Google Drive HTTP download of public maintainer test text (spam LF, 5 bytes), isolated files/SQLite, actual process termination. No library archive import, kimochi crawl, mirror, native UI, Google account, SDK-free environment or large-file confirmation claim.",source=Url,provenance="https://github.com/wkentaro/gdown#files",expectedBytes=5,expectedSha256=Expected,results},new JsonSerializerOptions{WriteIndented=true}));
        }
        await Test("actual-google-drive-save-and-stable-receipt",async(store,path)=>
        {
            var service=new Downloads(store);string id=await service.Create(Url);var first=await service.Receive(id);Check(first.State=="complete"&&first.ReceivedBytes==5&&first.Sha256==Expected&&await Files.Hash(first.OutputPath!)==Expected,"real Drive bytes match independently captured content hash");var next=await new Downloads(new Store(store.Root)).Receive(id);Check(first.Id==next.Id&&first.OutputPath==next.OutputPath,"restart/cached receipt retains fixed UUID and file");using var c=store.Open();Check(Convert.ToInt32(Store.Scalar(c,"SELECT COUNT(*) FROM AuditEvent WHERE kind='download-response'"))==1,"complete cached receipt performs no second HTTP request");return new{first,next,events=Events(store)};
        });
        await Test("cancelled-part-and-real-service-retry",async(store,path)=>
        {
            using var stop=new CancellationTokenSource();var service=new Downloads(store){BufferBytes=2,Boundary=b=>{if(b=="download-chunk")stop.Cancel();}};string id=await service.Create(Url);bool stopped=false;try{await service.Receive(id,ct:stop.Token);}catch(OperationCanceledException){stopped=true;}var partial=service.Get(id);Check(stopped&&partial.State=="cancelled"&&partial.ReceivedBytes==2&&new FileInfo(partial.StagePath!).Length==2&&await Files.Hash(partial.StagePath!)==partial.PrefixHash,"cancellation flushes exact persisted prefix");byte[] prefix=await File.ReadAllBytesAsync(partial.StagePath!);service.Boundary=null;var next=await service.Receive(id);Check(next.State=="complete"&&next.Sha256==Expected&&(partial.StagePath==next.StagePath?!File.Exists(partial.StagePath):File.ReadAllBytes(partial.StagePath!).Take(2).SequenceEqual(prefix)),"fixed job resumes conditionally or preserves prefix and safely restarts when strong validator unavailable");return new{partial,next,events=Events(store)};
        });
        await Test("completed-output-change-retained-and-explicit-new-copy",async(store,path)=>
        {
            var service=new Downloads(store);string id=await service.Create(Url);var valid=await service.Receive(id);File.AppendAllText(valid.OutputPath!,"external change");string altered=await Files.Hash(valid.OutputPath!);bool rejected=false;try{await service.Receive(id);}catch(InvalidDataException){rejected=true;}Check(rejected&&service.Get(id).State=="needs-review","changed output is not cached success");var next=await service.Receive(id);Check(next.State=="complete"&&next.OutputPath!=valid.OutputPath&&next.Sha256==Expected&&await Files.Hash(valid.OutputPath!)==altered,"explicit retry retains altered old file and publishes unique verified output");return new{valid,next,altered,events=Events(store)};
        });
        await Test("real-html-response-rejected",async(store,path)=>
        {
            var service=new Downloads(store);string id=await service.Create("https://kimochi.info/");bool rejected=false;try{await service.Receive(id);}catch(InvalidDataException){rejected=true;}Check(rejected&&service.Get(id).State=="needs-review"&&service.Get(id).OutputPath==null,"actual source HTML must not be reported as downloaded archive");return new{id,row=service.Get(id)};
        });
        await Test("backup-restore-rebases-incomplete-transfer-with-same-id",async(store,path)=>
        {
            using var stop=new CancellationTokenSource();var service=new Downloads(store){BufferBytes=2,Boundary=b=>{if(b=="download-chunk")stop.Cancel();}};string id=await service.Create(Url);try{await service.Receive(id,ct:stop.Token);}catch(OperationCanceledException){}var partial=service.Get(id);string originalHash=await Files.Hash(partial.StagePath!);string package=await new AppBackup(store).Create(Path.Combine(path,"backups"));string restored=await new AppBackup(store).Restore(package,Path.Combine(path,"restored"));var restoredService=new Downloads(new Store(restored));var waiting=restoredService.Get(id);Check(waiting.Id==id&&waiting.StagePath==null&&waiting.OutputPath==null&&waiting.ReceivedBytes==0&&waiting.State=="interrupted","restored incomplete transfer must not write into source root");var next=await restoredService.Receive(id);Check(next.State=="complete"&&next.Sha256==Expected&&next.OutputPath!.StartsWith(restored+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)&&await Files.Hash(partial.StagePath!)==originalHash,"same fixed ID reacquires under restored root while original partial remains intact");return new{partial,package,restored,waiting,next};
        });
        await Test("restored-complete-external-reference-change-and-new-copy",async(store,path)=>
        {
            var service=new Downloads(store);string id=await service.Create(Url);var original=await service.Receive(id);string package=await new AppBackup(store).Create(Path.Combine(path,"backups"));string restored=await new AppBackup(store).Restore(package,Path.Combine(path,"restored"));var restarted=new Downloads(new Store(restored));await restarted.Receive(id);File.AppendAllText(original.OutputPath!,"changed original external copy");string changed=await Files.Hash(original.OutputPath!);bool rejected=false;try{await restarted.Receive(id);}catch(InvalidDataException){rejected=true;}Check(rejected,"restored external cached receipt detects changed contents");var copy=await restarted.Receive(id);Check(copy.Id==id&&copy.Sha256==Expected&&copy.OutputPath!.StartsWith(restored+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)&&await Files.Hash(original.OutputPath!)==changed&&!File.Exists(original.StagePath!),"explicit retry reacquires inside new root without touching old output or recreating completed part");return new{original,package,restored,copy};
        });
        await Test("db-checkpoint-shorter-than-declared-body-is-not-complete",async(store,path)=>
        {
            using var stop=new CancellationTokenSource();var service=new Downloads(store){BufferBytes=2,Boundary=b=>{if(b=="download-chunk")stop.Cancel();}};string id=await service.Create(Url);try{await service.Receive(id,ct:stop.Token);}catch(OperationCanceledException){}using(var c=store.Open())Store.Exec(c,"UPDATE DownloadTransfer SET phase='body-verified',sha256=prefixHash,totalBytes=5 WHERE id=$id",null,("$id",id));service.Boundary=null;bool rejected=false;try{await service.Receive(id);}catch(InvalidDataException){rejected=true;}Check(rejected&&service.Get(id).State=="needs-review"&&service.Get(id).OutputPath==null,"FK-valid edited partial receipt cannot become completed output");await service.Restart(id);var copy=await service.Receive(id);Check(copy.Id==id&&copy.Sha256==Expected,"explicit fresh retry retains ID and acquires actual whole file");return new{id,rejected,copy};
        });
        await Test("publishing-parent-rename-is-denied-before-write",async(store,path)=>
        {
            var service=new Downloads(store);string id=await service.Create(Url);bool blocked=false;var progress=new InlineProgress<TransferProgress>(p=>{if(p.Phase!="publishing")return;string directory=Path.GetDirectoryName(service.Get(id).OutputPath!)!;try{Directory.Move(directory,directory+"-moved");}catch(IOException){blocked=true;}});var result=await service.Receive(id,progress);Check(blocked&&result.State=="complete"&&result.Sha256==Expected,"Windows open parent without delete/write sharing prevents rename after callback checkpoint");return new{id,blocked,result};
        });
        await Test("parallel-backup-during-receiving-completes-with-part-held",async(store,path)=>
        {
            var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);bool held=false;var service=new Downloads(store){BufferBytes=2,Boundary=b=>{if(b=="download-chunk"&&!held){held=true;entered.SetResult();release.Task.GetAwaiter().GetResult();}}};string id=await service.Create(Url);var receive=Task.Run(()=>service.Receive(id));string? package=null;bool ancestorBlocked=false;
            try{await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));package=await new AppBackup(store).Create(store.Root).WaitAsync(TimeSpan.FromSeconds(15));await AppBackup.ValidatePackage(package);Check(!receive.IsCompleted,"backup completes while actual HTTP part remains open");string unrelated=Path.Combine(store.Root,"unrelated-owned.txt");File.WriteAllText(unrelated,"independent fixture");File.Move(unrelated,unrelated+"-moved");string parentDir=Path.GetDirectoryName(service.Get(id).StagePath!)!;try{Directory.Move(parentDir,parentDir+"-moved");}catch(IOException){ancestorBlocked=true;}Check(ancestorBlocked,"open part continues protecting its own parents without blocking unrelated root file moves");}finally{release.TrySetResult();}var completed=await receive;Check(completed.State=="complete","download completes after concurrent backup");return new{id,package,ancestorBlocked,completed};
        });
        foreach(string boundary in new[]{"body-verified","output-published"})
        await Test("publication-change-"+boundary,async(store,path)=>
        {
            var service=new Downloads(store);string id=await service.Create(Url);service.Boundary=b=>{if(b==boundary){var row=service.Get(id);File.AppendAllText(boundary=="body-verified"?row.StagePath!:row.OutputPath!,"changed after publication");}};bool rejected=false;try{await service.Receive(id);}catch(InvalidDataException){rejected=true;}Check(rejected&&service.Get(id).State=="needs-review","actual file change between publication and DB cannot report success");return new{id,row=service.Get(id)};
        });
        foreach(string boundary in new[]{"download-chunk","body-verified","output-published"})
        await Test("actual-process-kill-"+boundary,async(store,path)=>
        {
            string id=await new Downloads(store).Create(Url);var start=new ProcessStartInfo(Environment.ProcessPath!){UseShellExecute=false,CreateNoWindow=true,RedirectStandardError=true,RedirectStandardOutput=true};if(Path.GetFileNameWithoutExtension(Environment.ProcessPath!).Equals("dotnet",StringComparison.OrdinalIgnoreCase))start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);foreach(string arg in new[]{"download-crash-child",store.Root,id,boundary})start.ArgumentList.Add(arg);using var child=Process.Start(start)!;var stderr=child.StandardError.ReadToEndAsync();var stdout=child.StandardOutput.ReadToEndAsync();
            string marker=Path.Combine(store.Root,"kill-marker.json");bool reached=false;var watch=Stopwatch.StartNew();try{while(!reached&&!child.HasExited&&watch.Elapsed<TimeSpan.FromSeconds(45)){try{using var json=JsonDocument.Parse(await File.ReadAllTextAsync(marker));reached=json.RootElement.GetProperty("pid").GetInt32()==child.Id&&json.RootElement.GetProperty("boundary").GetString()==boundary;}catch(Exception e)when(e is IOException or JsonException){}if(!reached)await Task.Delay(100);}Check(reached&&!child.HasExited,"actual child reaches HTTP/IO boundary");child.Kill(true);await child.WaitForExitAsync();}finally{if(!child.HasExited){child.Kill(true);await child.WaitForExitAsync();}await File.WriteAllTextAsync(Path.Combine(path,"child-stderr.txt"),await stderr);await File.WriteAllTextAsync(Path.Combine(path,"child-stdout.txt"),await stdout);}
            var service=new Downloads(store);var interrupted=service.Get(id);Check(interrupted.State=="running","DB records unfinished real child operation");await service.Recover();Check(service.Get(id).State=="interrupted","restart records interruption, not success");var completed=await service.Receive(id);Check(completed.Id==id&&completed.State=="complete"&&completed.Sha256==Expected&&await Files.Hash(completed.OutputPath!)==Expected,"actual process restart reuses fixed receipt ID and verified bytes");return new{id,childId=child.Id,exitCode=child.ExitCode,boundary,interrupted,completed,events=Events(store)};
        });
        Console.WriteLine("Evidence: "+Path.Combine(root,"results.json"));if(failures>0)throw new Exception(failures+" download tests failed.");
    }
    static object[] Events(Store store){using var c=store.Open();return Store.Read(c,"SELECT kind,targetId,detail,createdUtc FROM AuditEvent ORDER BY rowid",r=>(object)new{kind=r.GetString(0),target=r.GetString(1),detail=r.GetString(2),createdUtc=r.GetString(3)}).ToArray();}
    public static async Task Child(string root,string id,string boundary)
    {
        if(!Path.GetFullPath(root).StartsWith(Path.GetFullPath("artifacts")+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Owned test root required.");var service=new Downloads(new Store(root)){BufferBytes=2,Boundary=b=>{if(b!=boundary)return;string marker=Path.Combine(root,"kill-marker.json");File.WriteAllText(marker,JsonSerializer.Serialize(new{boundary,id,pid=Environment.ProcessId}));Thread.Sleep(Timeout.Infinite);}};await service.Receive(id);
    }
    static void Check(bool value,string message){if(!value)throw new InvalidDataException(message);}
    sealed class InlineProgress<T>(Action<T> action):IProgress<T>{public void Report(T value)=>action(value);}
}
