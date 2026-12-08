using Library.Core;
using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Text.Json;

internal static class ReleaseSuite
{
    record Fixture(ImportResult Old,ImportResult Next,string OldRelease,string NewRelease,string OldRoot,string NewArchive,string Profile,FileProof[] Before);
    static void Guard(string root){if(!Path.GetFullPath(root).StartsWith(Path.GetFullPath("artifacts")+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Release tests require isolated artifacts root.");}
    public static async Task Child(string root,string boundary)
    {
        Guard(root);var store=new Store(root);using var c=store.Open();var item=Store.Read(c,"SELECT r.workId,r.id,ra.artifactId FROM Release r JOIN ReleaseArtifact ra ON ra.releaseId=r.id WHERE r.version='2.0'",r=>(Work:r.GetString(0),Release:r.GetString(1),Artifact:r.GetString(2))).Single();
        var service=new ReleaseManagement(store){Boundary=b=>{if(b==boundary){Console.WriteLine("Forced release exit at "+b);Console.Out.Flush();Process.GetCurrentProcess().Kill();Thread.Sleep(Timeout.Infinite);}}};
        await service.InstallUpdate(item.Work,item.Release,item.Artifact,"explicit copied-fixture new release");throw new Exception("Release kill boundary was not reached.");
    }
    public static async Task Run(string parent)
    {
        Guard(parent);string root=Path.Combine(parent,"run-"+DateTime.UtcNow.ToString("yyyyMMdd-HHmmss")+"-"+Store.Id()[..8]);Directory.CreateDirectory(root);var results=new List<object>();int failures=0;
        async Task Test(string name,Func<Store,string,Task<object>> body)
        {
            string path=Path.Combine(root,name);var store=new Store(Path.Combine(path,"db"));var settings=store.GetSettings();string vendor=File.ReadAllText("artifacts/vendor-latest.txt").Trim();settings.SevenZip=Path.Combine(vendor,"7zip-26.03","7z.exe");store.SaveSettings(settings);
            try{var evidence=await body(store,path);using var c=store.Open();Check((string?)Store.Scalar(c,"PRAGMA integrity_check")=="ok"&&Store.Read(c,"PRAGMA foreign_key_check",r=>r.GetValue(0)).Count==0,"integrity/FK");results.Add(new{name,passed=true,evidence});Console.WriteLine("PASS "+name);}catch(Exception e){failures++;results.Add(new{name,passed=false,error=e.ToString()});Console.WriteLine("FAIL "+name+" "+e.Message);}
            await File.WriteAllTextAsync(Path.Combine(root,"results.json"),JsonSerializer.Serialize(new{scope="Actual isolated ZIP/7-Zip/Windows files/SQLite; dummy EXE payload is never executed; game/audio UI remain separate.",results},new JsonSerializerOptions{WriteIndented=true}));
        }
        async Task<string> Archive(string path,string suffix)
        {
            string zip=Path.Combine(path,suffix+".zip");using var archive=ZipFile.Open(zip,ZipArchiveMode.Create);foreach(var file in new[]{("game.exe","Copied fixture binary, never executed: "+suffix),("data/payload.dat",new string(suffix=="old"?'a':'b',8192)),("save/state.sav","distribution-default-"+suffix)}){using var writer=new StreamWriter(archive.CreateEntry(file.Item1).Open());await writer.WriteAsync(file.Item2);}return zip;
        }
        async Task<Fixture> Setup(Store store,string path)
        {
            string oldArchive=await Archive(path,"old");var old=await new Importer(store).Import(oldArchive);string oldRoot=await new Importer(store).Expand(old.ArtifactId);var catalog=new Catalog(store);var oldDetail=catalog.Detail(old.WorkId);string oldRelease=oldDetail.Releases.Single().Id;new Identity(store).EditRelease(oldRelease,"1.0","Windows","ja","","base");
            string profile=await new Saves(store).Configure(oldDetail.Installations.Single().Id,["save"],true,"copied-fixture exact old installation");await File.WriteAllTextAsync(Path.Combine(oldRoot,"save/state.sav"),"user-progress-old-version");catalog.SetTag("work",[old.WorkId],"retain-manual-tag","add");
            string newArchive=await Archive(path,"new");var next=await new Importer(store).Import(newArchive);new Identity(store).Merge(next.WorkId,old.WorkId,"explicit copied fixture same work, distinct release");string newRelease=catalog.Detail(old.WorkId).Releases.Single(r=>r.Id!=oldRelease).Id;new Identity(store).EditRelease(newRelease,"2.0","Windows","ja","","base");await new ReleaseManagement(store).SetPreferred(old.WorkId,oldRelease,"explicit initial choice");return new(old,next,oldRelease,newRelease,oldRoot,newArchive,profile,await Files.Inventory(oldRoot));
        }
        await Test("verified-new-release-retains-old-files-save-and-stable-retry",async(store,path)=>
        {
            var f=await Setup(store,path);var management=new ReleaseManagement(store);string installation=await management.InstallUpdate(f.Old.WorkId,f.NewRelease,f.Next.ArtifactId,"explicit newer version by user");var after=new Catalog(store).Detail(f.Old.WorkId);var target=after.Installations.Single(i=>i.Id==installation);
            Check(management.Preferred(f.Old.WorkId)==f.NewRelease&&after.Releases.Length==2&&after.Installations.Length==2&&after.Work.Tags.Contains("retain-manual-tag"),"validated new release becomes preferred without removing older IDs");await Files.Verify(f.OldRoot,f.Before);Check(await File.ReadAllTextAsync(Path.Combine(target.Root,"save/state.sav"))=="distribution-default-new","old save is never automatically transferred to another release");
            var job=new Catalog(store).Jobs().Single(j=>j.Kind=="release-update");Check(await management.InstallUpdate(f.Old.WorkId,f.NewRelease,f.Next.ArtifactId,"explicit repeat")==installation&&new Catalog(store).Jobs().Single(j=>j.Kind=="release-update").Id==job.Id,"same update reuses exact Installation/Job and verified output");
            var restarted=new Store(store.Root);Check(new ReleaseManagement(restarted).Preferred(f.Old.WorkId)==f.NewRelease&&new Catalog(restarted).Search(new()).Items.Single().PreferredReleaseLabel.Contains("2.0"),"restart and main-list label retain explicit choice");return new{f,installation,job,after};
        });
        await Test("missing-source-and-changed-output-cannot-change-preferred",async(store,path)=>
        {
            var f=await Setup(store,path);File.Move(f.NewArchive,f.NewArchive+".retained");await Reject(()=>new ReleaseManagement(store).InstallUpdate(f.Old.WorkId,f.NewRelease,f.Next.ArtifactId,"missing copied fixture"));Check(new ReleaseManagement(store).Preferred(f.Old.WorkId)==f.OldRelease,"missing archive leaves old preferred release");File.Move(f.NewArchive+".retained",f.NewArchive);
            var management=new ReleaseManagement(store){Boundary=b=>{if(b=="update-expanded"){using var c=store.Open();string target=(string)Store.Scalar(c,"SELECT root FROM Materialization WHERE artifactId=$a",null,("$a",f.Next.ArtifactId))!;File.AppendAllText(Path.Combine(target,"game.exe"),"external change");}}};await Reject(()=>management.InstallUpdate(f.Old.WorkId,f.NewRelease,f.Next.ArtifactId,"changed output"));Check(management.Preferred(f.Old.WorkId)==f.OldRelease&&new Catalog(store).Jobs().Single(j=>j.Kind=="release-update").State=="failed","changed output is never successful update");await Files.Verify(f.OldRoot,f.Before);return new{f,jobs=new Catalog(store).Jobs()};
        });
        await Test("cancel-after-target-verification-keeps-choice-and-retries-same-ID",async(store,path)=>
        {
            var f=await Setup(store,path);using var stop=new CancellationTokenSource();var management=new ReleaseManagement(store){Boundary=b=>{if(b=="update-verified")stop.Cancel();}};await Reject(()=>management.InstallUpdate(f.Old.WorkId,f.NewRelease,f.Next.ArtifactId,"explicit cancel boundary",ct:stop.Token));var before=new Catalog(store).Jobs().Single(j=>j.Kind=="release-update");Check(before.State=="interrupted"&&management.Preferred(f.Old.WorkId)==f.OldRelease,"cancelled update retains previous preference");
            var restarted=new Store(store.Root);await new ReleaseManagement(restarted).Recover();await new ReleaseManagement(restarted).Retry(before.Id);var after=new Catalog(restarted).Jobs().Single(j=>j.Kind=="release-update");Check(after.Id==before.Id&&after.State=="complete"&&new ReleaseManagement(restarted).Preferred(f.Old.WorkId)==f.NewRelease,"explicit retry of persisted request commits same job");await Files.Verify(f.OldRoot,f.Before);return new{before,after};
        });
        await Test("foreign-release-role-platform-and-association-are-rejected",async(store,path)=>
        {
            var f=await Setup(store,path);string other=await Archive(path,"other");var imported=await new Importer(store).Import(other);string otherRelease=new Catalog(store).Detail(imported.WorkId).Releases.Single().Id;var service=new ReleaseManagement(store);await Reject(()=>service.SetPreferred(f.Old.WorkId,otherRelease,"wrong parent"));await Reject(()=>service.InstallUpdate(f.Old.WorkId,f.NewRelease,f.Old.ArtifactId,"wrong release payload"));
            foreach(var value in new[]{("Android","base"),("Windows","patch"),("Windows","trial"),("Windows","dlc")}){new Identity(store).EditRelease(f.NewRelease,"2.0",value.Item1,"ja","",value.Item2);await Reject(()=>service.InstallUpdate(f.Old.WorkId,f.NewRelease,f.Next.ArtifactId,"unapplicable role"));}Check(service.Preferred(f.Old.WorkId)==f.OldRelease,"no inappropriate release overwrites existing preference or files");await Files.Verify(f.OldRoot,f.Before);return new{f,choices=service.Preferences(f.Old.WorkId)};
        });
        await Test("merge-undo-and-split-retain-manual-choice-history",async(store,path)=>
        {
            var f=await Setup(store,path);var service=new ReleaseManagement(store);string other=await Archive(path,"other");var imported=await new Importer(store).Import(other);string otherRelease=new Catalog(store).Detail(imported.WorkId).Releases.Single().Id;await service.SetPreferred(imported.WorkId,otherRelease,"other explicit choice");string merge=new Identity(store).Merge(imported.WorkId,f.Old.WorkId,"explicit copied fixture merge");Check(service.Preferred(f.Old.WorkId)==f.OldRelease&&service.Preferences(f.Old.WorkId).Length==2,"target explicit choice retained and source choice history remains");new Identity(store).Undo(merge);Check(service.Preferred(imported.WorkId)==otherRelease&&service.Preferred(f.Old.WorkId)==f.OldRelease,"undo restores source choice without inventing IDs");string split=new Identity(store).SplitReleases(f.Old.WorkId,[f.OldRelease],"explicit split");Check(service.Preferred(f.Old.WorkId)==null&&service.Preferences(f.Old.WorkId).Single().State=="parent-changed","moved release leaves visible pending choice, never chooses wrong parent");await service.SetPreferred(split,f.OldRelease,"explicit split parent choice");Check(service.Preferred(split)==f.OldRelease,"new parent explicitly confirms preference");return new{f,split,choices=service.Preferences(f.Old.WorkId)};
        });
        await Test("whole-app-backup-preserves-choice-and-capacity-candidates",async(store,path)=>
        {
            var f=await Setup(store,path);await new ReleaseManagement(store).InstallUpdate(f.Old.WorkId,f.NewRelease,f.Next.ArtifactId,"explicit fixture backup");var storage=new Storage(store);var candidates=storage.Candidates();Check(candidates.Total==2&&candidates.Items.All(x=>x.WorkId==f.Old.WorkId&&x.RecordedBytes>0)&&candidates.Items.Any(x=>x.ArtifactId==f.Old.ArtifactId&&x.SaveStatus.Contains("検証保存")),"candidate page shows manifest bytes, parent and save protection");
            Check(storage.Candidates(0,1).Items.Length==1&&storage.Candidates(1,1).Items.Length==1&&storage.Candidates(2,1).Items.Length==0,"bounded capacity pages have complete access");await Files.Verify(f.OldRoot,f.Before);string package=await new AppBackup(store).Create(Path.Combine(path,"backups"));string restored=await new AppBackup(store).Restore(package,Path.Combine(path,"restored"));var copy=new Store(restored);Check(new ReleaseManagement(copy).Preferred(f.Old.WorkId)==f.NewRelease,"backup/restore preserves same preferred Release ID");await Files.Verify(f.OldRoot,f.Before);return new{candidates,package,restored,preferences=new ReleaseManagement(copy).Preferences(f.Old.WorkId)};
        });
        await Test("added-DLL-after-verification-keeps-previous-choice",async(store,path)=>
        {
            var f=await Setup(store,path);string? output=null;var service=new ReleaseManagement(store){Boundary=b=>{if(b=="update-verified"){using var c=store.Open();output=(string)Store.Scalar(c,"SELECT root FROM Materialization WHERE artifactId=$a",null,("$a",f.Next.ArtifactId))!;File.WriteAllText(Path.Combine(output,"added.dll"),"external copied-fixture addition");}}};await Reject(()=>service.InstallUpdate(f.Old.WorkId,f.NewRelease,f.Next.ArtifactId,"explicit unchanged target"));Check(service.Preferred(f.Old.WorkId)==f.OldRelease&&new Catalog(store).Jobs().Single(j=>j.Kind=="release-update").State=="failed"&&File.Exists(Path.Combine(output!,"added.dll")),"unknown DLL is retained and update remains failed");await Files.Verify(f.OldRoot,f.Before);return new{f,output,job=new Catalog(store).Jobs().Single(j=>j.Kind=="release-update")};
        });
        await Test("later-explicit-choice-is-not-overwritten-by-running-update",async(store,path)=>
        {
            var f=await Setup(store,path);var service=new ReleaseManagement(store){Boundary=b=>{if(b=="update-verified")new ReleaseManagement(store).SetPreferred(f.Old.WorkId,f.OldRelease,"later manual choice wins").GetAwaiter().GetResult();}};await Reject(()=>service.InstallUpdate(f.Old.WorkId,f.NewRelease,f.Next.ArtifactId,"older running request"));Check(service.Preferences(f.Old.WorkId).Single().Evidence=="later manual choice wins"&&new Catalog(store).Jobs().Single(j=>j.Kind=="release-update").State=="needs-review","later choice and evidence retained despite old update finishing");await Files.Verify(f.OldRoot,f.Before);return new{f,choices=service.Preferences(f.Old.WorkId)};
        });
        await Test("merge-during-update-does-not-follow-another-parent",async(store,path)=>
        {
            var f=await Setup(store,path);var other=await new Importer(store).Import(await Archive(path,"other"));string otherRelease=new Catalog(store).Detail(other.WorkId).Releases.Single().Id;await new ReleaseManagement(store).SetPreferred(other.WorkId,otherRelease,"retained unrelated manual choice");string? decision=null;var service=new ReleaseManagement(store){Boundary=b=>{if(b=="update-verified")decision=new Identity(store).Merge(f.Old.WorkId,other.WorkId,"explicit concurrent fixture merge");}};await Reject(()=>service.InstallUpdate(f.Old.WorkId,f.NewRelease,f.Next.ArtifactId,"original parent request"));var job=new Catalog(store).Jobs().Single(j=>j.Kind=="release-update");Check(service.Preferred(other.WorkId)==otherRelease&&job.State=="needs-review","running request cannot replace another canonical parent's preference");await Reject(()=>service.Retry(job.Id));new Identity(store).Undo(decision!);Check(service.Preferred(other.WorkId)==otherRelease&&service.Preferred(f.Old.WorkId)==f.OldRelease,"undo retains both original manual choices");await Files.Verify(f.OldRoot,f.Before);return new{f,other,job,decision};
        });
        foreach(string change in new[]{"save-profile","materialization-proof"})await Test("changed-"+change+"-after-verification-requires-review",async(store,path)=>
        {
            var f=await Setup(store,path);var service=new ReleaseManagement(store){Boundary=b=>{if(b=="update-verified"){using var c=store.Open();if(change=="save-profile"){string i=(string)Store.Scalar(c,"SELECT id FROM Installation WHERE artifactId=$a",null,("$a",f.Next.ArtifactId))!;Store.Exec(c,"INSERT INTO SaveProfile VALUES($id,$r,$i,'[\"different-save\"]',0)",null,("$id",Store.Id()),("$r",f.NewRelease),("$i",i));}else Store.Exec(c,"UPDATE Materialization SET manifest='[]' WHERE artifactId=$a",null,("$a",f.Next.ArtifactId));}}};await Reject(()=>service.InstallUpdate(f.Old.WorkId,f.NewRelease,f.Next.ArtifactId,"unchanged evidence fixture"));Check(service.Preferred(f.Old.WorkId)==f.OldRelease&&new Catalog(store).Jobs().Single(j=>j.Kind=="release-update").State=="needs-review","saved proof/settings change is observed before final preference");await Files.Verify(f.OldRoot,f.Before);return new{f,change,job=new Catalog(store).Jobs().Single(j=>j.Kind=="release-update")};
        });
        foreach(string boundary in new[]{"update-expanded","update-verified","update-committed"})await Test("actual-kill-"+boundary,async(store,path)=>
        {
            var f=await Setup(store,path);var killed=await KillChild(store.Root,boundary);var restarted=new Store(store.Root);await new Importer(restarted).Recover();await new Storage(restarted).Recover();await new ReleaseManagement(restarted).Recover();var job=new Catalog(restarted).Jobs().Single(j=>j.Kind=="release-update");
            Check(new ReleaseManagement(restarted).Preferred(f.Old.WorkId)==(boundary=="update-committed"?f.NewRelease:f.OldRelease)&&job.State==(boundary=="update-committed"?"complete":"interrupted"),"crash preference and completion agree atomically");await Files.Verify(f.OldRoot,f.Before);await new ReleaseManagement(restarted).Retry(job.Id);Check(new ReleaseManagement(restarted).Preferred(f.Old.WorkId)==f.NewRelease&&new Catalog(restarted).Jobs().Single(j=>j.Kind=="release-update").Id==job.Id,"same saved request resumes after actual kill");return new{killed,job};
        });
        Console.WriteLine("Evidence: "+Path.Combine(root,"results.json"));if(failures>0)throw new Exception(failures+" release tests failed.");
    }
    static async Task<object> KillChild(string root,string boundary)
    {
        var psi=new ProcessStartInfo(Environment.ProcessPath!){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};if(string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath),"dotnet",StringComparison.OrdinalIgnoreCase))psi.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);foreach(string arg in new[]{"release-crash-child",root,boundary})psi.ArgumentList.Add(arg);using var child=Process.Start(psi)!;var output=child.StandardOutput.ReadToEndAsync();var error=child.StandardError.ReadToEndAsync();await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(45));Check(child.ExitCode!=0&&(await output).Contains("Forced release exit"),"real child reached requested crash boundary");return new{child.ExitCode,output=await output,error=await error};
    }
    static async Task Reject(Func<Task> action){bool failed=false;try{await action();}catch(Exception e)when(e is IOException or InvalidDataException or InvalidOperationException or ArgumentException or OperationCanceledException){failed=true;}Check(failed,"unsafe or interrupted request rejected");}
    static void Check(bool value,string reason){if(!value)throw new InvalidDataException(reason);}
}
