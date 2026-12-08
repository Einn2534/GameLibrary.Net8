using System.IO.Compression;
using System.Text.Json;
using Library.Core;

internal static class ConcurrentSuite
{
    static void Check(bool condition,string message){if(!condition)throw new InvalidDataException(message);}
    static byte[] Zip(string text)
    {
        using var bytes=new MemoryStream();using(var zip=new ZipArchive(bytes,ZipArchiveMode.Create,true)){using var writer=new StreamWriter(zip.CreateEntry("game.exe").Open());writer.Write(text);}return bytes.ToArray();
    }
    static async Task<BrowserDownloadResult> Receive(BrowserDownloadRequest request,byte[] bytes,CancellationToken ct)
    {await File.WriteAllBytesAsync(request.StagePath,bytes,ct);return new("https://download.workupload.com/download/owned.zip","owned.zip",bytes.Length,bytes.Length);}
    public static async Task Run(string parent)
    {
        parent=Path.GetFullPath(parent);if(!parent.StartsWith(Path.GetFullPath("artifacts")+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Owned artifacts required.");
        string root=Path.Combine(parent,"run-"+DateTime.UtcNow.ToString("yyyyMMdd-HHmmss")+"-"+Store.Id()[..8]);Directory.CreateDirectory(root);var results=new List<object>();int failures=0;
        async Task Test(string name,Func<Store,string,Task<object>> body)
        {
            string path=Path.Combine(root,name);Directory.CreateDirectory(path);var store=new Store(Path.Combine(path,"db"));var settings=store.GetSettings();settings.SevenZip=Path.Combine(File.ReadAllText("artifacts/vendor-latest.txt").Trim(),"7zip-26.03/7z.exe");store.SaveSettings(settings);
            try{var evidence=await body(store,path);using var c=store.Open();Check(Equals(Store.Scalar(c,"PRAGMA integrity_check"),"ok")&&Store.Read(c,"PRAGMA foreign_key_check",r=>r.GetValue(0)).Count==0,"Database integrity");results.Add(new{name,passed=true,evidence});Console.WriteLine("PASS "+name);}
            catch(Exception e){failures++;results.Add(new{name,passed=false,error=e.ToString()});Console.WriteLine("FAIL "+name+": "+e.Message);}
            await File.WriteAllTextAsync(Path.Combine(root,"results.json"),JsonSerializer.Serialize(new{scope="Real file publication/7-Zip/SQLite and per-artifact launch-preparation guards with controlled pauses. Synthetic browser response bytes and owned inert executables; no real user game is executed.",results},new JsonSerializerOptions{WriteIndented=true}));
        }
        await Test("downloads-and-other-game-verification-complete-while-extraction-is-held",async(store,path)=>
        {
            string archive=Path.Combine(path,"extract.zip");await File.WriteAllBytesAsync(archive,Zip("Owned game A"));var importer=new Importer(store);var a=await importer.Import(archive);
            string game=Path.Combine(path,"game-b");Directory.CreateDirectory(game);await File.WriteAllTextAsync(Path.Combine(game,"game.exe"),"Owned game B; inert");var b=await importer.Import(game);var installed=new Catalog(store).Detail(b.WorkId).Installations.Single();await new InstallationSafety(store).ChooseExecutable(installed.Id,Path.Combine(game,"game.exe"));
            var reached=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);using var resume=new ManualResetEventSlim();importer.Boundary=p=>{if(p=="extracting"){reached.TrySetResult();Check(resume.Wait(TimeSpan.FromSeconds(30)),"Extraction boundary wait timed out");}};
            var expanding=Task.Run(()=>importer.Expand(a.ArtifactId));using var sameCancel=new CancellationTokenSource();Task? sameArtifact=null;
            try
            {
                await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));sameArtifact=Task.Run(async()=>{using var guard=await store.ProtectArtifact(a.ArtifactId,sameCancel.Token);});
                string verified;using(var guard=await store.ProtectArtifact(installed.ArtifactId)){verified=await new InstallationSafety(store).Verify(installed.Id);}
                Check(verified==Path.Combine(game,"game.exe")&&!expanding.IsCompleted&&!sameArtifact.IsCompleted,"Per-artifact launch coordination failed");
                var pipeline=new DownloadPipeline(store);pipeline.CompletedDownload=pipeline.QueueRegistration;
                pipeline.BrowserDownload=(request,_,ct)=>Receive(request,Zip("Owned downloaded game"),ct);
                string batch=await pipeline.Create("https://kimochi.info/",new(2026,11,11),new(2026,11,12));
                using(var c=store.Open())foreach(int i in new[]{1,2})Store.Exec(c,"INSERT INTO DownloadEntry(id,batchId,articleUrl,title,primaryResolved,state,createdUtc,updatedUtc) VALUES($id,$batch,$url,$title,$file,'queued',$now,$now)",null,("$id",Store.Id()),("$batch",batch),("$url","https://kimochi.info/owned-parallel-"+i),("$title","Owned "+i),("$file","https://workupload.com/file/Parallel"+i),("$now",Store.Now()));
                await pipeline.Run(batch,4,4).WaitAsync(TimeSpan.FromSeconds(10));
                var transfers=pipeline.Entries(batch).Select(e=>e.PrimaryTransfer!).ToArray();Check(transfers.Length==2&&transfers.All(id=>new Downloads(store).Get(id).State=="complete")&&!expanding.IsCompleted,"Download sequence waited for extraction");
                Check(pipeline.NextQueuedRegistration()!=null&&new DownloadPipeline(new Store(store.Root)).NextQueuedRegistration()!=null&&transfers.All(id=>pipeline.Reservation(id)?.WorkId==null),"Deferred registrations were lost or ran under the extraction lock");
                sameCancel.Cancel();try{await sameArtifact;throw new InvalidDataException("Same artifact unexpectedly acquired");}catch(OperationCanceledException){}
                resume.Set();await expanding.WaitAsync(TimeSpan.FromSeconds(15));foreach(string id in transfers)await pipeline.ProcessReservation(id);
                Check(pipeline.NextQueuedRegistration()==null&&transfers.All(id=>pipeline.Reservation(id)?.State=="complete")&&pipeline.Reservation(transfers[0])!.WorkId==pipeline.Reservation(transfers[1])!.WorkId,"Queued registration did not finish or duplicated identical data");
                return new{downloads=transfers.Length,otherGameVerifiedDuringExtraction=true,sameArtifactWaitCancelled=true,queuedRegistrationsSurviveRestart=true};
            }
            finally{resume.Set();sameCancel.Cancel();try{await expanding.WaitAsync(TimeSpan.FromSeconds(15));}catch{}if(sameArtifact!=null)try{await sameArtifact;}catch{}}
        });
        await Test("backup-pauses-download-publication-and-checkpoints-until-verified",async(store,path)=>
        {
            var reached=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);using var resume=new ManualResetEventSlim();var backup=new AppBackup(store){Boundary=p=>{if(p=="backup-started"){reached.TrySetResult();Check(resume.Wait(TimeSpan.FromSeconds(15)),"Backup boundary wait timed out");}}};
            var pending=Task.Run(()=>backup.Create(Path.Combine(path,"backups")));Task<string>? create=null;
            try
            {
                await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));create=new Downloads(store).Create("https://workupload.com/file/BackupParallel");await Task.Delay(100);Check(!create.IsCompleted,"Backup did not freeze download DB changes");
                resume.Set();string package=await pending;await AppBackup.ValidatePackage(package);string id=await create.WaitAsync(TimeSpan.FromSeconds(10));await new Downloads(store).ReceiveInBrowser(id,(request,_,ct)=>Receive(request,Zip("Owned backup test"),ct));
                Check(new Downloads(store).Get(id).State=="complete","Download did not resume after backup");return new{backupValidated=true,downloadPausedAndResumed=true};
            }
            finally{resume.Set();try{await pending.WaitAsync(TimeSpan.FromSeconds(15));}catch{}if(create!=null)try{await create.WaitAsync(TimeSpan.FromSeconds(15));}catch{}}
        });
        await Test("queue-does-not-resume-cancelled-registration-or-change-expansion-choice",async(store,path)=>
        {
            var receiver=new Downloads(store);string id=await receiver.Create("https://workupload.com/file/QueueChoices");await receiver.ReceiveInBrowser(id,(request,_,ct)=>Receive(request,Zip("Owned queued choice"),ct));var pipeline=new DownloadPipeline(store);await pipeline.Reserve(id,true);await pipeline.QueueRegistration(id);Check(pipeline.Reservation(id)!.ExpandRequested,"Queue discarded explicit extraction choice");
            using(var c=store.Open())Store.Exec(c,"UPDATE DownloadReservation SET state='cancelled' WHERE transferId=$id;UPDATE Job SET state='cancelled' WHERE kind='download-reservation' AND target=$id",null,("$id",id));await pipeline.QueueRegistration(id);
            Check(pipeline.NextQueuedRegistration()==null&&pipeline.Reservation(id)!.State=="cancelled","Queue automatically restarted a stopped registration");return new{explicitChoicePreserved=true,cancelledNotRestarted=true};
        });
        Console.WriteLine("Evidence: "+Path.Combine(root,"results.json"));if(failures>0)throw new Exception(failures+" concurrency tests failed");
    }
}
