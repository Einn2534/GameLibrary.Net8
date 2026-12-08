using Library.Core;
using System.Diagnostics;
using System.Text.Json;

internal static class SafetySuite
{
    public static async Task Run(string parent)
    {
        string root=Path.Combine(parent,"run-"+DateTime.UtcNow.ToString("yyyyMMdd-HHmmss")+"-"+Store.Id()[..8]);Directory.CreateDirectory(root);
        var results=new List<object>();int failed=0;
        async Task Test(string name,Func<Store,string,Task<object>> test)
        {
            string folder=Path.Combine(root,name);Directory.CreateDirectory(folder);var s=new Store(Path.Combine(folder,"db"));
            try {var evidence=await test(s,folder);using var c=s.Open();Check((string?)Store.Scalar(c,"PRAGMA integrity_check")=="ok"&&Store.Read(c,"PRAGMA foreign_key_check",r=>r.GetValue(0)).Count==0,"SQLite integrity/FK");results.Add(new{name,passed=true,evidence});Console.WriteLine("PASS "+name);}
            catch(Exception e){failed++;results.Add(new{name,passed=false,error=e.ToString()});Console.WriteLine("FAIL "+name+": "+e.Message);}
            await File.WriteAllTextAsync(Path.Combine(root,"results.json"),JsonSerializer.Serialize(results,new JsonSerializerOptions{WriteIndented=true}));
        }
        async Task<ImportResult> Game(Store s,string path,string binary)
        {
            Directory.CreateDirectory(path);await File.WriteAllTextAsync(Path.Combine(path,"game.exe"),binary);await File.WriteAllTextAsync(Path.Combine(path,"save.dat"),"old save");return await new Importer(s).Import(path);
        }
        string Work(Store s,string title)
        {string id=Store.Id();using var c=s.Open();Store.Exec(c,"INSERT INTO Work(id,title,kind,createdUtc,updatedUtc) VALUES($id,$title,'video',$now,$now)",null,("$id",id),("$title",title),("$now",Store.Now()));return id;}
        await Test("first-launch-selects-main-exe-not-unity-helper",async(s,p)=>
        {
            string input=Path.Combine(p,"payload"),nested=Path.Combine(input,"wrapped-game");Directory.CreateDirectory(nested);
            string exe=Path.Combine(nested,"game.exe"),helper=Path.Combine(nested,"UnityCrashHandler64.exe");
            await File.WriteAllTextAsync(exe,"Owned inert game fixture");await File.WriteAllTextAsync(helper,"Owned inert crash helper");
            var imported=await new Importer(s).Import(input);var install=new Catalog(s).Detail(imported.WorkId).Installations.Single();var safety=new InstallationSafety(s);
            Check(install.Executable==null&&safety.GetExecutableOptions(install.Id).Candidates.Length==2&&safety.GetExecutableOptions(install.Id).Suggested==exe,"First launch distinguishes Unity's helper inside a wrapper folder");
            Check(await safety.Verify(install.Id)==exe,"First launch verifies the detected main exe without prior configuration");
            Check(await safety.ChooseExecutable(install.Id,helper)==helper&&await safety.Verify(install.Id)==helper,"Explicit user choice takes priority over detection");
            await File.WriteAllTextAsync(exe,"modified fixture");await ExpectAsync(()=>safety.Verify(install.Id));
            return new{installation=install.Id,unchosenFirstLaunch=true,manualPriority=true,modifiedPayloadRejected=true};
        });
        await Test("ambiguous-first-launch-requires-explicit-selection",async(s,p)=>
        {
            string input=Path.Combine(p,"game");Directory.CreateDirectory(input);await File.WriteAllTextAsync(Path.Combine(input,"launcher.exe"),"Owned inert launcher");
            var imported=await Game(s,input,"Owned inert main exe");var install=new Catalog(s).Detail(imported.WorkId).Installations.Single();var safety=new InstallationSafety(s);
            Check(safety.GetExecutableOptions(install.Id).Suggested==null,"Two main candidates must not be guessed");await ExpectAsync(()=>safety.Verify(install.Id));
            string exe=Path.Combine(input,"game.exe");Check(await safety.ChooseExecutable(install.Id,exe)==exe&&await safety.Verify(install.Id)==exe,"Selection persists and verifies only once on initial choice");
            return new{installation=install.Id,explicitChoicePersisted=true};
        });
        await Test("helper-only-is-not-automatically-launched",async(s,p)=>
        {
            string input=Path.Combine(p,"game");Directory.CreateDirectory(input);await File.WriteAllTextAsync(Path.Combine(input,"UnityCrashHandler64.exe"),"Owned inert helper");
            var imported=await new Importer(s).Import(input);var install=new Catalog(s).Detail(imported.WorkId).Installations.Single();var safety=new InstallationSafety(s);
            Check(safety.GetExecutableOptions(install.Id).Suggested==null,"A helper alone is not a game entry point");await ExpectAsync(()=>safety.Verify(install.Id));
            string outside=Path.Combine(p,"outside.exe");await File.WriteAllTextAsync(outside,"Owned inert unregistered file");await ExpectAsync(()=>safety.ChooseExecutable(install.Id,outside));
            return new{helperHeld=true,unregisteredExeRejected=true};
        });
        await Test("import-job-create-failure-retry",async(s,p)=>
        {
            string input=Path.Combine(p,"unchanged.mp4");File.Copy(Path.GetFullPath("artifacts/fixtures/ten-videos/01.mp4"),input);string originalHash=await Files.Hash(input);
            var importer=new Importer(s);Microsoft.Data.Sqlite.SqliteException? failure=null;
            using(var c=s.Open())Store.Exec(c,"CREATE TRIGGER owned_job_failure BEFORE INSERT ON Job BEGIN SELECT RAISE(ABORT,'owned Job insertion failure'); END");
            try{await importer.Import(input);}catch(Microsoft.Data.Sqlite.SqliteException e){failure=e;}
            using(var c=s.Open())
            {
                Store.Exec(c,"DROP TRIGGER owned_job_failure");
                Check(failure?.SqliteErrorCode==19&&s.Mutation.CurrentCount==1,"failed Job creation releases the mutation gate");
                Check(Convert.ToInt32(Store.Scalar(c,"SELECT COUNT(*) FROM Work"))==0&&Convert.ToInt32(Store.Scalar(c,"SELECT COUNT(*) FROM Job"))==0,"no import committed before failed Job creation");
            }
            using var retryTimeout=new CancellationTokenSource(TimeSpan.FromSeconds(5));var registered=await importer.Import(input,ct:retryTimeout.Token);var repeated=await importer.Import(input,ct:retryTimeout.Token);
            Check(registered.WorkId==repeated.WorkId&&registered.ArtifactId==repeated.ArtifactId&&s.Mutation.CurrentCount==1,"same importer retries and retains identity");
            Check(await Files.Hash(input)==originalHash&&new Catalog(s).Detail(registered.WorkId).Media.Length==1,"original input preserved and one child registered");
            return new{scope="Real owned SQLite trigger injects Job INSERT failure; not physical full-disk acceptance",sqliteErrorCode=failure!.SqliteErrorCode,registered.WorkId,registered.ArtifactId,originalHash,inputPreserved=true,mutationCount=s.Mutation.CurrentCount};
        });
        await Test("merged-old-id",async(s,p)=>
        {
            string a=Work(s,"A"),b=Work(s,"B");var i=new Identity(s);string merge=i.Merge(a,b,"explicit same");var catalog=new Catalog(s);
            catalog.SetTag("work",[a,b],"統合後", "add");new Tags(s).SetAutomatic("work",a,"test-provider",["取得元"]);catalog.EditWork(a,"表示名変更","video","説明");
            Check(catalog.Detail(a).Work.Tags.Contains("統合後")&&catalog.Search(new(Tags:["統合後"])).Total==1,"old ID must write visible canonical tag");
            Check(catalog.Detail(b).Work.Title=="表示名変更"&&new Tags(s).Origins("work",a).Any(x=>x.Name=="取得元"),"old ID edit/source resolves same parent");
            Expect(()=>i.Undo(merge));await Task.CompletedTask;return new{a,b,detail=catalog.Detail(a),undo="held because target tags changed"};
        });
        await Test("different-game-at-old-root",async(s,p)=>
        {
            string aPath=Path.Combine(p,"A"),bPath=Path.Combine(p,"B");var a=await Game(s,aPath,"A binary");var b=await Game(s,bPath,"unrelated B binary");
            new Identity(s).DecideDifferent(a.WorkId,b.WorkId,"explicit unrelated");var old=new Catalog(s).Detail(a.WorkId);string profile=Store.Id();
            using(var c=s.Open())Store.Exec(c,"INSERT INTO SaveProfile VALUES($id,$r,$i,'[\"save.dat\"]',1)",null,("$id",profile),("$r",old.Releases.Single().Id),("$i",old.Installations.Single().Id));
            Directory.Move(aPath,aPath+"-retained");Directory.Move(bPath,aPath);await File.WriteAllTextAsync(Path.Combine(aPath,"new-settings.ini"),"generated state");var next=await new Importer(s).Import(aPath);
            Check(next.WorkId!=a.WorkId,"root alone must never reuse unrelated Work/save compatibility");var after=new Catalog(s).Detail(a.WorkId);Check(after.Installations.Single().State=="changed","old launch target cannot remain available");
            await ExpectAsync(()=>new InstallationSafety(s).Verify(old.Installations.Single().Id,Path.Combine(aPath,"game.exe")));
            Check(await File.ReadAllTextAsync(Path.Combine(aPath+"-retained","save.dat"))=="old save","retained original save");return new{a.WorkId,bWork=b.WorkId,newWork=next.WorkId,oldInstallation=after.Installations.Single()};
        });
        await Test("explicit-save-and-move",async(s,p)=>
        {
            string path=Path.Combine(p,"game");var first=await Game(s,path,"unchanged binary");var detail=new Catalog(s).Detail(first.WorkId);var install=detail.Installations.Single();
            await new InstallationSafety(s).ChooseExecutable(install.Id,Path.Combine(path,"game.exe"));using(var c=s.Open())Store.Exec(c,"INSERT INTO SaveProfile VALUES($id,$r,$i,'[\"save.dat\"]',1)",null,("$id",Store.Id()),("$r",install.ReleaseId),("$i",install.Id));
            await File.WriteAllTextAsync(Path.Combine(path,"save.dat"),"generation2");Directory.Move(path,path+"-renamed");var next=await new Importer(s).Import(path+"-renamed");var final=new Catalog(s).Detail(next.WorkId);
            Check(first.WorkId==next.WorkId&&install.Id==final.Installations.Single().Id&&install.ReleaseId==final.Releases.Single().Id,"explicit mutable save + directory move keeps all IDs");
            Check(await new InstallationSafety(s).Verify(install.Id)==Path.Combine(path+"-renamed","game.exe"),"verified launch ignores only explicit save mutation");
            await File.WriteAllTextAsync(Path.Combine(path+"-renamed","game.exe"),"unrelated binary");await ExpectAsync(()=>new InstallationSafety(s).Verify(install.Id));return final;
        });
        await Test("split-folder-update-rename",async(s,p)=>
        {
            string path=Path.Combine(p,"mixed");Directory.CreateDirectory(path);await File.WriteAllTextAsync(Path.Combine(path,"viewer.exe"),"not executed");
            File.Copy(Path.GetFullPath("artifacts/fixtures/ten-videos/01.mp4"),Path.Combine(path,"1.mp4"));File.Copy(Path.GetFullPath("artifacts/fixtures/ten-videos/02.mp4"),Path.Combine(path,"2.mp4"));
            var importer=new Importer(s);var first=await importer.Import(path);await importer.Classify(first.WorkId,"video");var catalog=new Catalog(s);var before=catalog.Detail(first.WorkId);string tagged=before.Media[0].Id;catalog.SetTag("media",[tagged],"保持", "add");string split=new Identity(s).SplitVideos(first.WorkId,[tagged],"分割");
            await File.WriteAllTextAsync(Path.Combine(path,"viewer.settings"),"generated state");File.Move(Path.Combine(path,"1.mp4"),Path.Combine(path,"0-renamed.mp4"));Directory.Move(path,path+"-moved");var next=await importer.Import(path+"-moved");
            using var c=s.Open();Check(Convert.ToInt32(Store.Scalar(c,"SELECT COUNT(*) FROM MediaItem"))==2,"no duplicate media after added settings/rename/move");
            var splitDetail=catalog.Detail(split);Check(next.WorkId==first.WorkId&&splitDetail.Media.Single().Id==tagged&&splitDetail.Media.Single().Tags.Contains("保持"),"manual split/tag/MediaId persist");
            Check(await importer.MediaPath(tagged)==Path.Combine(path+"-moved","0-renamed.mp4"),"current source for same media plays after old path disappears");return new{original=before,after=catalog.Detail(first.WorkId),split=splitDetail};
        });
        await Test("identical-clips-rename",async(s,p)=>
        {
            string path=Path.Combine(p,"clips");Directory.CreateDirectory(path);foreach(var n in new[]{"1.mp4","2.mp4"})File.Copy(Path.GetFullPath("artifacts/fixtures/ten-videos/01.mp4"),Path.Combine(path,n));
            var importer=new Importer(s);var first=await importer.Import(path);var catalog=new Catalog(s);var before=catalog.Detail(first.WorkId);string id1=before.Media.Single(m=>m.RelativePath=="1.mp4").Id,id2=before.Media.Single(m=>m.RelativePath=="2.mp4").Id;catalog.SetTag("media",[id1],"一本目", "add");
            File.Move(Path.Combine(path,"1.mp4"),Path.Combine(path,"0.mp4"));var next=await importer.Import(path);Check(next.WorkId==first.WorkId,"reserve all exact matches before resolving rename");
            Check(await importer.MediaPath(id1)==Path.Combine(path,"0.mp4")&&await importer.MediaPath(id2)==Path.Combine(path,"2.mp4"),"duplicate bytes must keep individual identity");
            File.Move(Path.Combine(path,"0.mp4"),Path.Combine(path,"a.mp4"));File.Move(Path.Combine(path,"2.mp4"),Path.Combine(path,"b.mp4"));await importer.Import(path);
            Check(await importer.MediaPath(id1)==Path.Combine(path,"a.mp4")&&await importer.MediaPath(id2)==Path.Combine(path,"b.mp4"),"native file identity handles both identical files renamed");return catalog.Detail(first.WorkId);
        });
        await Test("locked-video-alternate-location",async(s,p)=>
        {
            string a=Path.Combine(p,"a.mp4"),b=Path.Combine(p,"b.mp4");File.Copy(Path.GetFullPath("artifacts/fixtures/ten-videos/01.mp4"),a);File.Copy(a,b);var importer=new Importer(s);var first=await importer.Import(a);await importer.Import(b);string media=new Catalog(s).Detail(first.WorkId).Media.Single().Id;
            using(var c=s.Open())Store.Exec(c,"UPDATE FileLocation SET verifiedUtc=$now WHERE path=$a",null,("$a",a),("$now",Store.Now()));
            using var locked=new FileStream(a,FileMode.Open,FileAccess.Read,FileShare.None);Check(await importer.MediaPath(media)==b,"locked newest location falls back to verified copy");return new{media,selected=b};
        });
        await Test("backup-missing-required-save",async(s,p)=>
        {
            await Task.CompletedTask;return await BackupCase(s,p,Game);
        });
        await Test("merge-reimport-undo-current-links",async(s,p)=>
        {
            var a=await Game(s,Path.Combine(p,"A"),"A not executed");var b=await Game(s,Path.Combine(p,"B"),"B not executed");var catalog=new Catalog(s);var before=catalog.Detail(b.WorkId);var install=before.Installations.Single();
            using(var c=s.Open())Store.Exec(c,"INSERT INTO SaveProfile VALUES($id,$r,$i,'[\"save.dat\"]',1)",null,("$id",Store.Id()),("$r",install.ReleaseId),("$i",install.Id));
            var identity=new Identity(s);string merge=identity.Merge(b.WorkId,a.WorkId,"explicit same");await File.WriteAllTextAsync(Path.Combine(install.Root,"save.dat"),"new save");var next=await new Importer(s).Import(install.Root);identity.Undo(merge);
            var restored=catalog.Detail(b.WorkId);Check(restored.Artifacts.Any(x=>x.Id==next.ArtifactId)&&restored.Installations.Single().ArtifactId==next.ArtifactId,"undo restores links added while merged");Check(catalog.Detail(a.WorkId).Artifacts.All(x=>x.Id!=next.ArtifactId),"new B source not left on unrelated restored A");
            using var db=s.Open();Check(Convert.ToInt32(Store.Scalar(db,"SELECT COUNT(*) FROM WorkArtifact wa JOIN Release r ON r.id=wa.releaseId JOIN CanonicalWork cw ON cw.id=wa.workId WHERE cw.canonicalId<>r.workId"))==0,"no cross-parent release link");return new{before,after=restored,newArtifact=next.ArtifactId};
        });
        await Test("backup-junction-no-write",async(s,p)=>
        {
            string packages=Path.Combine(p,"packages"),outside=Path.Combine(p,"outside");Directory.CreateDirectory(packages);Directory.CreateDirectory(outside);
            var psi=new ProcessStartInfo("powershell.exe"){UseShellExecute=false,CreateNoWindow=true};psi.ArgumentList.Add("-NoProfile");psi.ArgumentList.Add("-Command");psi.ArgumentList.Add("New-Item -ItemType Junction -Path '"+Path.Combine(packages,".staging")+"' -Target '"+outside+"' | Out-Null");using var process=Process.Start(psi)!;await process.WaitForExitAsync();Check(process.ExitCode==0,"test junction created");
            await ExpectAsync(()=>new AppBackup(s).Create(packages));Check(!Directory.EnumerateFileSystemEntries(outside).Any(),"outside test area remains empty before link rejection");return new{packages,outside};
        });
        Console.WriteLine("Evidence: "+Path.Combine(root,"results.json"));if(failed>0)throw new Exception(failed+" safety regression tests failed");
    }
    static async Task<object> BackupCase(Store s,string p,Func<Store,string,string,Task<ImportResult>> Game)
    {
            var game=await Game(s,Path.Combine(p,"game"),"not executed");var detail=new Catalog(s).Detail(game.WorkId);string profile=Store.Id(),generation=Store.Id(),saveRoot=Path.Combine(s.Root,"saves",generation);Directory.CreateDirectory(saveRoot);await File.WriteAllTextAsync(Path.Combine(saveRoot,"save.dat"),"protected bytes");var save=await Files.Inventory(saveRoot);
            using(var c=s.Open()){Store.Exec(c,"INSERT INTO SaveProfile VALUES($id,$r,$i,'[\"save.dat\"]',1)",null,("$id",profile),("$r",detail.Releases.Single().Id),("$i",detail.Installations.Single().Id));Store.Exec(c,"INSERT INTO SaveGeneration(id,profileId,root,manifest,state,createdUtc) VALUES($id,$p,$root,$m,'complete',$now)",null,("$id",generation),("$p",profile),("$root",saveRoot),("$m",JsonSerializer.Serialize(save)),("$now",Store.Now()));}
            var backup=new AppBackup(s);string original=await backup.Create(Path.Combine(p,"packages"));var package=await AppBackup.ValidatePackage(original);string omitted=Path.Combine(p,"omitted");Directory.CreateDirectory(omitted);var modified=package with{Files=package.Files.Where(f=>!f.Path.StartsWith("assets/saves/")).ToArray()};
            foreach(var f in modified.Files){string dest=Path.Combine(omitted,f.Path);Directory.CreateDirectory(Path.GetDirectoryName(dest)!);File.Copy(Path.Combine(original,f.Path),dest);}await File.WriteAllTextAsync(Path.Combine(omitted,"package.json"),JsonSerializer.Serialize(modified));
            await ExpectAsync(()=>AppBackup.ValidatePackage(omitted));await ExpectAsync(()=>backup.Restore(omitted,Path.Combine(p,"must-not-publish")));Check(!Directory.Exists(Path.Combine(p,"must-not-publish")),"incomplete package never published");
            string restored=await backup.Restore(original,Path.Combine(p,"restored"));await Files.Verify(Path.Combine(restored,"saves",generation),save);await Files.Verify(saveRoot,save);return new{original,omitted,restored,generation};
    }
    static void Check(bool value,string message){if(!value)throw new Exception(message);}
    static void Expect(Action action){try{action();}catch{return;}throw new Exception("expected protective rejection");}
    static async Task ExpectAsync(Func<Task> action){try{await action();}catch{return;}throw new Exception("expected protective rejection");}
}
