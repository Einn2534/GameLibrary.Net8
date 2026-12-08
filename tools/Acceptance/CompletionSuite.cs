using Library.Core;
using System.IO.Compression;
using System.Text.Json;

internal static class CompletionSuite
{
    static void Check(bool condition,string message){if(!condition)throw new InvalidDataException(message);}
    static string JobOutput(Store s,string kind){using var c=s.Open();return (string)Store.Scalar(c,"SELECT outputPath FROM Job WHERE kind=$kind ORDER BY updatedUtc DESC LIMIT 1",null,("$kind",kind))!;}
    static void Complete(Store s,string kind){using var c=s.Open();Check(Convert.ToInt32(Store.Scalar(c,"SELECT COUNT(*) FROM Job WHERE kind=$kind AND state!='complete'",null,("$kind",kind)))==0,"Job did not complete: "+kind);}
    static async Task<object> BlockWriter(Store s,Func<Task> start,string file,Action? release=null)
    {
        string original=await Files.Hash(file);using var writer=s.Open();using var transaction=writer.BeginTransaction();Task? pending=null;int? errorCode=null;
        try
        {
            pending=start();release?.Invoke();var deadline=DateTime.UtcNow.AddSeconds(8);
            while(DateTime.UtcNow<deadline)
            {
                Check(!pending.IsCompleted,"Operation finished while its real SQLite writer was blocked");
                try{using var writable=new FileStream(file,FileMode.Open,FileAccess.Write,FileShare.ReadWrite|FileShare.Delete);}
                catch(IOException e)when((e.HResult&0xffff) is 32 or 33){errorCode=e.HResult&0xffff;break;}
                await Task.Delay(15);
            }
            Check(errorCode!=null,"Published file was writable while completion waited for SQLite");
            bool denied=false;try{await File.WriteAllTextAsync(file,"external owned test alteration");}catch(IOException e)when((e.HResult&0xffff) is 32 or 33){denied=true;}
            Check(denied,"External write was not denied by the published file lease");await Task.Delay(60);
            Check(!pending.IsCompleted&&await Files.Hash(file)==original,"DB wait or protected bytes changed");transaction.Commit();
            await pending.WaitAsync(TimeSpan.FromSeconds(20));Check(await Files.Hash(file)==original,"Published bytes differ after successful DB completion");
            return new{file,originalSha256=original,finalSha256=await Files.Hash(file),actualSQLiteWriterBlocked=true,writeDenied=true,windowsError=errorCode};
        }
        finally{release?.Invoke();if(transaction.Connection!=null)transaction.Rollback();if(pending!=null)try{await pending.WaitAsync(TimeSpan.FromSeconds(20));}catch{}}
    }
    static async Task<object> Published(Store s,string boundary,Action<Action<string>?> attach,Func<Task> operation,Func<string> file)
    {
        var reached=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);using var resume=new ManualResetEventSlim();
        attach(name=>{if(name==boundary){reached.TrySetResult();if(!resume.Wait(TimeSpan.FromSeconds(20)))throw new TimeoutException("Publication boundary was not released");}});
        var pending=Task.Run(operation);
        try{await reached.Task.WaitAsync(TimeSpan.FromSeconds(15));return await BlockWriter(s,()=>pending,file(),()=>resume.Set());}
        finally{resume.Set();attach(null);try{await pending.WaitAsync(TimeSpan.FromSeconds(20));}catch{}}
    }
    static async Task LeavePublished(string boundary,Action<Action<string>?> attach,Func<Task> operation)
    {
        const string stop="owned completion recovery checkpoint";attach(name=>{if(name==boundary)throw new InvalidOperationException(stop);});bool stopped=false;
        try{await operation();}catch(InvalidOperationException e)when(e.Message==stop){stopped=true;}finally{attach(null);}Check(stopped,"Recovery fixture did not stop at its published boundary");
    }
    static async Task<(DownloadPipeline Pipeline,string Batch,string[] Transfers,string[] Files)> CachedBatch(Store s,string p)
    {
        var pipeline=new DownloadPipeline(s);string batch=await pipeline.Create("https://kimochi.info/",new(2026,10,1),new(2026,10,4));var receiver=new Downloads(s);var transfers=new List<string>();var files=new List<string>();
        for(int i=0;i<2;i++)
        {
            string id=await receiver.Create("https://example.org/owned-receipt-"+i+".bin"),file=Path.Combine(p,"receipt-"+i+".bin");await File.WriteAllTextAsync(file,"owned cached receipt "+i);string hash=await Files.Hash(file),entry=Store.Id();long bytes=new FileInfo(file).Length;using var c=s.Open();using var t=c.BeginTransaction();
            Store.Exec(c,"UPDATE DownloadTransfer SET state='complete',phase='committed',fileName=$name,outputPath=$file,receivedBytes=$bytes,totalBytes=$bytes,sha256=$hash,prefixHash=$hash WHERE id=$id;UPDATE Job SET state='complete',phase='committed' WHERE kind='download' AND target=$id",t,("$id",id),("$name",Path.GetFileName(file)),("$file",file),("$bytes",bytes),("$hash",hash));
            Store.Exec(c,"INSERT INTO DownloadEntry(id,batchId,articleUrl,articleDate,title,primaryTransfer,state,createdUtc,updatedUtc) VALUES($entry,$batch,$url,'2026-10-04',$title,$transfer,'complete',$now,$now);INSERT INTO DownloadStage VALUES($entry,2,'complete',NULL,$now);INSERT INTO DownloadStage VALUES($entry,7,'skipped',NULL,$now)",t,("$entry",entry),("$batch",batch),("$url","https://kimochi.info/owned-completion-fixture/"+entry),("$title","owned receipt "+i),("$transfer",id),("$now",Store.Now()));t.Commit();transfers.Add(id);files.Add(file);
        }
        using(var c=s.Open())Store.Exec(c,"UPDATE DownloadBatch SET crawlComplete=1,cursorUrl=NULL WHERE id=$id",null,("$id",batch));return(pipeline,batch,transfers.ToArray(),files.ToArray());
    }
    static async Task<(Saves Saves,string Profile,string Game,string Generation)> Game(Store s,string p,bool generation)
    {
        string game=Path.Combine(p,"game");Directory.CreateDirectory(Path.Combine(game,"save"));await File.WriteAllTextAsync(Path.Combine(game,"game.exe"),"inert copied game payload; never executed");await File.WriteAllTextAsync(Path.Combine(game,"save/slot.sav"),"first save");
        var imported=await new Importer(s).Import(game);var install=new Catalog(s).Detail(imported.WorkId).Installations.Single();var saves=new Saves(s);string profile=await saves.Configure(install.Id,["save"],true,"owned explicit save fixture");string id=generation?await saves.Backup(profile):"";
        if(generation)await File.WriteAllTextAsync(Path.Combine(game,"save/slot.sav"),"current preimage");return(saves,profile,game,id);
    }
    public static async Task Run(string parent)
    {
        parent=Path.GetFullPath(parent);Check(parent.StartsWith(Path.GetFullPath("artifacts")+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase),"Owned artifacts root required");
        string root=Path.Combine(parent,"run-"+DateTime.UtcNow.ToString("yyyyMMdd-HHmmss")+"-"+Store.Id()[..8]);Directory.CreateDirectory(root);var results=new List<object>();int failures=0;
        async Task Test(string name,Func<Store,string,Task<object>> body)
        {
            string p=Path.Combine(root,name);var s=new Store(Path.Combine(p,"db"));try{object evidence=await body(s,p);using var c=s.Open();Check((string?)Store.Scalar(c,"PRAGMA integrity_check")=="ok"&&Store.Read(c,"PRAGMA foreign_key_check",r=>r.GetValue(0)).Count==0,"SQLite integrity/FK");results.Add(new{name,passed=true,evidence});Console.WriteLine("PASS "+name);}catch(Exception e){failures++;results.Add(new{name,passed=false,error=e.ToString()});Console.WriteLine("FAIL "+name+": "+e.Message);}
            await File.WriteAllTextAsync(Path.Combine(root,"results.json"),JsonSerializer.Serialize(new{scope="Real Windows file sharing and SQLite writer waits on owned copies, including recovery. Inert fixture payloads are not game execution, video playback, real service download or physical UI evidence.",results},new JsonSerializerOptions{WriteIndented=true}));
        }
        foreach(bool recover in new[]{false,true})foreach(bool restore in new[]{false,true})
            await Test($"save-{(restore?"restore":"backup")}-{(recover?"recover":"normal")}-db-wait",async(s,p)=>
            {
                var g=await Game(s,p,restore);string kind=restore?"save-restore":"save-backup",boundary=restore?"save-restore-published":"save-published";Func<Task> operation=restore?()=>g.Saves.Restore(g.Generation,g.Profile):async()=>{await g.Saves.Backup(g.Profile);};
                Func<string> file=()=>Path.Combine(restore?g.Game:JobOutput(s,kind),"save/slot.sav");object proof;
                if(recover){await LeavePublished(boundary,b=>g.Saves.Boundary=b,operation);proof=await BlockWriter(s,()=>Task.Run(()=>new Saves(s).Recover()),file());}
                else proof=await Published(s,boundary,b=>g.Saves.Boundary=b,operation,file);
                Complete(s,kind);foreach(var generation in g.Saves.Generations(g.Profile))await g.Saves.Verify(generation.Id);return new{proof,generations=g.Saves.Generations(g.Profile),originalGameSha256=await Files.Hash(Path.Combine(g.Game,"game.exe"))};
            });
        foreach(bool recover in new[]{false,true})foreach(bool restore in new[]{false,true})
            await Test($"app-{(restore?"restore":"backup")}-{(recover?"recover":"normal")}-db-wait",async(s,p)=>
            {
                string cache=Path.Combine(s.Root,"cache/protected.bin");Directory.CreateDirectory(Path.GetDirectoryName(cache)!);await File.WriteAllTextAsync(cache,"original managed cache");string original=await Files.Hash(cache);var backup=new AppBackup(s);string package=restore?await backup.Create(Path.Combine(p,"packages")):"";
                string kind=restore?"app-restore":"app-backup",boundary=restore?"restore-published":"backup-published";Func<Task> operation=restore?async()=>{await backup.Restore(package,Path.Combine(p,"restored"));}:async()=>{await backup.Create(Path.Combine(p,"packages"));};Func<string> file=()=>Path.Combine(JobOutput(s,kind),restore?"cache/protected.bin":"assets/cache/protected.bin");object proof;
                if(recover){await LeavePublished(boundary,b=>backup.Boundary=b,operation);proof=await BlockWriter(s,()=>Task.Run(()=>new AppBackup(s).Recover()),file());}
                else proof=await Published(s,boundary,b=>backup.Boundary=b,operation,file);
                Complete(s,kind);Check(await Files.Hash(cache)==original,"Original cache was altered");if(restore){using var restored=new Store(JobOutput(s,kind)).Open();Check((string?)Store.Scalar(restored,"PRAGMA integrity_check")=="ok","Restored database integrity");await AppBackup.ValidatePackage(package);}else await AppBackup.ValidatePackage(JobOutput(s,kind));return new{proof,sourceCacheSha256=original};
            });
        foreach(string mode in new[]{"normal","recover","cached","compact"})
            await Test("expand-"+mode+"-db-wait",async(s,p)=>
            {
                var settings=s.GetSettings();settings.SevenZip=Path.Combine(File.ReadAllText(Path.GetFullPath("artifacts/vendor-latest.txt")).Trim(),"7zip-26.03/7z.exe");s.SaveSettings(settings);Check(File.Exists(settings.SevenZip),"Pinned real 7-Zip not found");
                string zip=Path.Combine(p,"owned.zip");using(var archive=ZipFile.Open(zip,ZipArchiveMode.Create)){await using var output=archive.CreateEntry("own.mp4").Open();await output.WriteAsync("inert media payload"u8.ToArray());}string original=await Files.Hash(zip);var importer=new Importer(s);var input=await importer.Import(zip);object proof;
                if(mode=="recover"){await LeavePublished("published",b=>importer.Boundary=b,async()=>{await importer.Expand(input.ArtifactId);});proof=await BlockWriter(s,()=>Task.Run(()=>new Importer(s).Recover()),Path.Combine(JobOutput(s,"expand"),"own.mp4"));}
                else if(mode=="cached"){string output=await importer.Expand(input.ArtifactId);proof=await Published(s,"cached-verified",b=>importer.Boundary=b,async()=>{await importer.Expand(input.ArtifactId);},()=>Path.Combine(output,"own.mp4"));}
                else if(mode=="compact"){string output=await importer.Expand(input.ArtifactId);var storage=new Storage(s);proof=await Published(s,"compact-finished",b=>storage.Boundary=b,()=>storage.Compact(input.ArtifactId,output),()=>Path.Combine(output,"own.mp4"));Complete(s,"storage-compact");}
                else proof=await Published(s,"published",b=>importer.Boundary=b,async()=>{await importer.Expand(input.ArtifactId);},()=>Path.Combine(JobOutput(s,"expand"),"own.mp4"));
                Complete(s,"expand");using var c=s.Open();var materialization=Store.Read(c,"SELECT root,manifest FROM Materialization WHERE artifactId=$id",r=>(Root:r.GetString(0),Files:JsonSerializer.Deserialize<FileProof[]>(r.GetString(1))!),null,("$id",input.ArtifactId)).Single();await Files.Verify(materialization.Root,materialization.Files);Check(await Files.Hash(zip)==original,"Source archive changed");return new{proof,input,originalArchiveSha256=original,materialization,sevenZipSha256=await Files.Hash(settings.SevenZip)};
            });
        foreach(bool retry in new[]{false,true})
            await Test("delete-absent-"+(retry?"retry":"recover")+"-evidence-db-wait",async(s,p)=>
            {
                var settings=s.GetSettings();settings.SevenZip=Path.Combine(File.ReadAllText(Path.GetFullPath("artifacts/vendor-latest.txt")).Trim(),"7zip-26.03/7z.exe");s.SaveSettings(settings);string zip=Path.Combine(p,"owned-game.zip");
                using(var archive=ZipFile.Open(zip,ZipArchiveMode.Create))foreach(var(path,text)in new[]{("game.exe","inert game payload"),("save/slot.sav","archive save")}){using var writer=new StreamWriter(archive.CreateEntry(path).Open());await writer.WriteAsync(text);}
                string original=await Files.Hash(zip);var imported=await new Importer(s).Import(zip);string output=await new Importer(s).Expand(imported.ArtifactId);var install=new Catalog(s).Detail(imported.WorkId).Installations.Single();var saves=new Saves(s);string profile=await saves.Configure(install.Id,["save"],true,"owned selected save copy");await File.WriteAllTextAsync(Path.Combine(output,"save/slot.sav"),"owned current save");var storage=new Storage(s);
                await LeavePublished("delete-files-removed",b=>storage.Boundary=b,()=>storage.DeleteExpanded(imported.ArtifactId,output));Check(!Directory.Exists(output),"Fixture was not at absent-output deletion boundary");var job=new Catalog(s).Jobs().Single(j=>j.Kind=="storage-delete");string archiveCopy;
                using(var c=s.Open())using(var document=JsonDocument.Parse((string)Store.Scalar(c,"SELECT manifest FROM Job WHERE id=$id",null,("$id",job.Id))!))archiveCopy=document.RootElement.GetProperty("ArchiveCopy").GetString()!;
                bool saveDenied=false;var generation=saves.Generations(profile).Single();string save=Path.Combine(generation.Root,generation.Files.Single().Path);
                object proof=await Published(s,"delete-absent-protected",handler=>storage.Boundary=handler==null?null:name=>{if(name=="delete-absent-protected")try{File.WriteAllText(save,"owned external save-copy write");}catch(IOException e)when((e.HResult&0xffff)is 32 or 33){saveDenied=true;}handler(name);},retry?()=>storage.Retry(job.Id):()=>storage.Recover(),()=>archiveCopy);
                Complete(s,"storage-delete");Check(saveDenied&&await Files.Hash(zip)==original,"Archive/save evidence or original input was not retained");await saves.Verify(generation.Id);return new{proof,saveCopyWriteDenied=saveDenied,generation,originalArchiveSha256=original};
            });
        await Test("batch-all-receipts-protected-through-db-wait",async(s,p)=>
        {
            var batch=await CachedBatch(s,p);bool secondDenied=false;
            object proof=await Published(s,"batch-proof-ready",handler=>batch.Pipeline.Boundary=handler==null?null:name=>{if(name=="batch-proof-ready")try{File.WriteAllText(batch.Files[1],"owned external write attempt");}catch(IOException e)when((e.HResult&0xffff)is 32 or 33){secondDenied=true;}handler(name);},()=>batch.Pipeline.Run(batch.Batch,7,7,failedOnly:true),()=>batch.Files[0]);
            Check(secondDenied&&batch.Pipeline.GetBatch(batch.Batch).State=="complete","Both receipts must be protected until whole batch commit");foreach(string id in batch.Transfers){var receipt=new Downloads(s).Get(id);Check(await Files.Hash(receipt.OutputPath!)==receipt.Sha256,"Completed receipt differs from file");}return new{proof,secondReceiptWriteDenied=secondDenied,batch=batch.Pipeline.GetBatch(batch.Batch),receipts=batch.Transfers.Select(id=>new Downloads(s).Get(id)).ToArray()};
        });
        await Test("delete-target-recreated-during-db-wait-retained",async(s,p)=>
        {
            var settings=s.GetSettings();settings.SevenZip=Path.Combine(File.ReadAllText(Path.GetFullPath("artifacts/vendor-latest.txt")).Trim(),"7zip-26.03/7z.exe");s.SaveSettings(settings);string zip=Path.Combine(p,"owned.zip");using(var archive=ZipFile.Open(zip,ZipArchiveMode.Create)){using var writer=new StreamWriter(archive.CreateEntry("own.mp4").Open());await writer.WriteAsync("inert owned deletion fixture");}
            string original=await Files.Hash(zip);var input=await new Importer(s).Import(zip);string output=await new Importer(s).Expand(input.ArtifactId);var storage=new Storage(s);var reached=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);using var resume=new ManualResetEventSlim();storage.Boundary=name=>{if(name=="delete-files-removed"){reached.TrySetResult();Check(resume.Wait(TimeSpan.FromSeconds(20)),"Delete boundary timed out");}};var pending=Task.Run(()=>storage.DeleteExpanded(input.ArtifactId,output));string created=Path.Combine(output,"external-owned.txt");
            try
            {
                await reached.Task.WaitAsync(TimeSpan.FromSeconds(15));using(var c=s.Open())using(var t=c.BeginTransaction()){resume.Set();await Task.Delay(80);Check(!pending.IsCompleted,"Deletion completion did not wait for actual SQLite writer");Directory.CreateDirectory(output);await File.WriteAllTextAsync(created,"new owned content must survive");t.Commit();}
                bool rejected=false;try{await pending;}catch(InvalidDataException){rejected=true;}var job=new Catalog(s).Jobs().Single(j=>j.Kind=="storage-delete");Check(rejected&&job.State!="complete"&&await File.ReadAllTextAsync(created)=="new owned content must survive"&&await Files.Hash(zip)==original,"New target content was lost or deletion falsely completed");
                return new{rejected,job,retainedFile=created,sha256=await Files.Hash(created),originalArchiveSha256=original,actualSQLiteWriterBlocked=true};
            }
            finally{resume.Set();storage.Boundary=null;try{await pending.WaitAsync(TimeSpan.FromSeconds(20));}catch{}}
        });
        await Test("batch-db-receipt-change-during-final-wait-held",async(s,p)=>
        {
            var batch=await CachedBatch(s,p);var reached=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);using var resume=new ManualResetEventSlim();batch.Pipeline.Boundary=name=>{if(name=="batch-proof-ready"){reached.TrySetResult();Check(resume.Wait(TimeSpan.FromSeconds(20)),"Batch boundary timed out");}};var pending=Task.Run(()=>batch.Pipeline.Run(batch.Batch,7,7,failedOnly:true));
            try
            {
                await reached.Task.WaitAsync(TimeSpan.FromSeconds(15));using(var c=s.Open())using(var t=c.BeginTransaction())
                {
                    Store.Exec(c,"UPDATE DownloadTransfer SET sha256=$wrong WHERE id=$id",t,("$wrong",new string('A',64)),("$id",batch.Transfers[0]));resume.Set();await Task.Delay(80);Check(!pending.IsCompleted,"Real SQLite writer did not hold final batch completion");t.Commit();
                }
                bool rejected=false;try{await pending;}catch(InvalidDataException){rejected=true;}Check(rejected&&batch.Pipeline.GetBatch(batch.Batch).State=="needs-review","Changed receipt metadata must prevent successful batch completion");
                return new{rejected,state=batch.Pipeline.GetBatch(batch.Batch),actualSQLiteWriterBlocked=true,files=batch.Files.Select(f=>new{path=f,sha256=Files.Hash(f).GetAwaiter().GetResult()}).ToArray(),scope="Receipt metadata deliberately changed in an owned SQLite transaction; no HTTP request"};
            }
            finally{resume.Set();batch.Pipeline.Boundary=null;try{await pending.WaitAsync(TimeSpan.FromSeconds(20));}catch{}}
        });
        Console.WriteLine("Evidence: "+Path.Combine(root,"results.json"));if(failures>0)throw new Exception(failures+" completion tests failed");
    }
}
