using Library.Core;
using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Text.Json;

internal static class StorageSuite
{
    static void Guard(string root){if(!Path.GetFullPath(root).StartsWith(Path.GetFullPath("artifacts")+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Storage tests require isolated artifacts root.");}
    public static async Task Child(string root,string boundary)
    {
        Guard(root);var s=new Store(root);var storage=new Storage(s);string checkpoint=boundary=="retry-delete-file"?"delete-file":boundary;storage.Boundary=b=>{if(b==checkpoint){Console.WriteLine("Forced storage exit at "+b);Console.Out.Flush();Process.GetCurrentProcess().Kill();Thread.Sleep(Timeout.Infinite);}};
        using var c=s.Open();string artifact=(string)Store.Scalar(c,"SELECT id FROM Artifact WHERE format='.zip' LIMIT 1")!;string path=(string)Store.Scalar(c,"SELECT root FROM Materialization WHERE artifactId=$id",null,("$id",artifact))!;
        if(boundary=="retry-delete-file")await storage.Retry(new Catalog(s).Jobs().Single(j=>j.Kind=="storage-delete").Id);else if(boundary.StartsWith("reexpand"))await storage.Reexpand(artifact);else await storage.DeleteExpanded(artifact,path);throw new Exception("Storage kill boundary was not reached.");
    }
    public static async Task Run(string parent)
    {
        Guard(parent);string root=Path.Combine(parent,"run-"+DateTime.UtcNow.ToString("yyyyMMdd-HHmmss")+"-"+Store.Id()[..8]);Directory.CreateDirectory(root);var results=new List<object>();int failures=0;
        async Task Test(string name,Func<Store,string,Task<object>> body)
        {
            string p=Path.Combine(root,name);var s=new Store(Path.Combine(p,"db"));var settings=s.GetSettings();settings.SevenZip=@"C:\Users\einn\scoop\apps\7zip\current\7z.exe";s.SaveSettings(settings);
            try{var evidence=await body(s,p);using var c=s.Open();Check((string?)Store.Scalar(c,"PRAGMA integrity_check")=="ok"&&Store.Read(c,"PRAGMA foreign_key_check",r=>r.GetValue(0)).Count==0,"DB integrity/FK");results.Add(new{name,passed=true,evidence});Console.WriteLine("PASS "+name);}catch(Exception e){failures++;results.Add(new{name,passed=false,error=e.ToString()});Console.WriteLine("FAIL "+name+": "+e.Message);}
            await File.WriteAllTextAsync(Path.Combine(root,"results.json"),JsonSerializer.Serialize(results,new JsonSerializerOptions{WriteIndented=true}));
        }
        async Task<(ImportResult Imported,string Root,string Profile,string Archive)> Setup(Store s,string p)
        {
            Directory.CreateDirectory(p);string zip=Path.Combine(p,"input-game.zip");using(var archive=ZipFile.Open(zip,ZipArchiveMode.Create))
            {
                foreach(var(path,data)in new[]{("game.exe","Not executed fixture game binary\n"+new string('x',65536)),("data/payload.dat",new string('y',200000)),("save/a.sav","archive default A"),("save/b.sav","archive default B")})
                {using var stream=new StreamWriter(archive.CreateEntry(path).Open());await stream.WriteAsync(data);}
            }
            var imported=await new Importer(s).Import(zip);string expanded=await new Importer(s).Expand(imported.ArtifactId);var install=new Catalog(s).Detail(imported.WorkId).Installations.Single();string profile=await new Saves(s).Configure(install.Id,["save"],true,"explicit fixture save target");await File.WriteAllTextAsync(Path.Combine(expanded,"save/a.sav"),"user save generation2 A");await File.WriteAllTextAsync(Path.Combine(expanded,"save/extra.sav"),"user extra save");new Catalog(s).SetTag("work",[imported.WorkId],"保持するタグ","add");return(imported,expanded,profile,zip);
        }
        await Test("R03-delete-reexpand-retains-save-and-IDs",async(s,p)=>
        {
            var a=await Setup(s,p);var before=new Catalog(s).Detail(a.Imported.WorkId);var storage=new Storage(s);var saved=await Files.Inventory(Path.Combine(a.Root,"save"));string archiveHash=await Files.Hash(a.Archive);await storage.DeleteExpanded(a.Imported.ArtifactId,a.Root);Check(!Directory.Exists(a.Root),"selected expanded root deleted only after verified backup");Check(new Catalog(s).Detail(a.Imported.WorkId).Installations.Single().State=="missing","DB tracks removed root");Check(await Files.Hash(a.Archive)==archiveHash,"original archive retained");
            File.Delete(a.Archive);await storage.Reexpand(a.Imported.ArtifactId);await Files.Verify(Path.Combine(a.Root,"save"),saved);var after=new Catalog(s).Detail(a.Imported.WorkId);Check(before.Work.Id==after.Work.Id&&before.Installations.Single().Id==after.Installations.Single().Id&&before.Releases.Single().Id==after.Releases.Single().Id&&after.Work.Tags.Contains("保持するタグ"),"Work/Release/Installation/tag survive exact archive/saved generation recovery");
            await File.WriteAllTextAsync(Path.Combine(a.Root,"save/a.sav"),"new progress after restoration");await storage.Reexpand(a.Imported.ArtifactId);Check(await File.ReadAllTextAsync(Path.Combine(a.Root,"save/a.sav"))=="new progress after restoration","later expand verification never reapplies old save");return new{before,after,saved,info=storage.Info(a.Imported.ArtifactId),jobs=new Catalog(s).Jobs()};
        });
        await Test("unknown-or-changed-files-never-deleted",async(s,p)=>
        {
            var a=await Setup(s,p);await File.WriteAllTextAsync(Path.Combine(a.Root,"custom.dat"),"protected unknown file");await Expect(()=>new Storage(s).DeleteExpanded(a.Imported.ArtifactId,a.Root));Check(await File.ReadAllTextAsync(Path.Combine(a.Root,"custom.dat"))=="protected unknown file","unknown file retained");File.Delete(Path.Combine(a.Root,"custom.dat"));await File.WriteAllTextAsync(Path.Combine(a.Root,"game.exe"),"changed binary");await Expect(()=>new Storage(s).DeleteExpanded(a.Imported.ArtifactId,a.Root));Check(await File.ReadAllTextAsync(Path.Combine(a.Root,"game.exe"))=="changed binary","changed payload retained");return new{a.Root,jobs=new Catalog(s).Jobs()};
        });
        await Test("missing-archive-rejects-delete",async(s,p)=>
        {
            var a=await Setup(s,p);File.Delete(a.Archive);await Expect(()=>new Storage(s).DeleteExpanded(a.Imported.ArtifactId,a.Root));Check(Directory.Exists(a.Root)&&File.Exists(Path.Combine(a.Root,"save/extra.sav")),"missing archive cannot remove only live files");return new{a.Root};
        });
        await Test("unconfirmed-profile-rejects-delete",async(s,p)=>
        {
            var a=await Setup(s,p);var install=new Catalog(s).Detail(a.Imported.WorkId).Installations.Single();await new Saves(s).Configure(install.Id,["save"],false,"fixture explicitly unconfirmed");await Expect(()=>new Storage(s).DeleteExpanded(a.Imported.ArtifactId,a.Root));Check(Directory.Exists(a.Root),"backup without established restore scope cannot authorize delete");return new{a.Root};
        });
        await Test("cancel-verified-retains-until-explicit-retry",async(s,p)=>
        {
            var a=await Setup(s,p);using var stop=new CancellationTokenSource();var storage=new Storage(s){Boundary=b=>{if(b=="delete-verified")stop.Cancel();}};await Expect(()=>storage.DeleteExpanded(a.Imported.ArtifactId,a.Root,ct:stop.Token));await new Storage(s).Recover();Check(Directory.Exists(a.Root),"manual cancel never resumes destructive publication automatically");string job=new Catalog(s).Jobs().Single(j=>j.Kind=="storage-delete").Id;await new Storage(s).Retry(job);Check(!Directory.Exists(a.Root),"explicit retry completes previously verified selected delete");await new Storage(s).Reexpand(a.Imported.ArtifactId);Check(await File.ReadAllTextAsync(Path.Combine(a.Root,"save/a.sav"))=="user save generation2 A","retry keeps saved generation");return new{job};
        });
        await Test("actual-compact-content-and-compression",async(s,p)=>
        {
            var a=await Setup(s,p);var before=await Files.Inventory(a.Root);await new Storage(s).Compact(a.Imported.ArtifactId,a.Root);await Files.Verify(a.Root,before);var files=Directory.EnumerateFiles(a.Root,"*",SearchOption.AllDirectories).Select(path=>new{path,attributes=File.GetAttributes(path).ToString(),compressed=(File.GetAttributes(path)&FileAttributes.Compressed)!=0}).ToArray();Check(files.All(f=>f.compressed),"actual compact.exe applied NTFS compression to chosen files");return new{files,jobs=new Catalog(s).Jobs()};
        });
        await Test("missing-payload-repair-preserves-modified-and-removed-save",async(s,p)=>
        {
            var a=await Setup(s,p);var saved=await Files.Inventory(Path.Combine(a.Root,"save"));File.Delete(Path.Combine(a.Root,"game.exe"));File.Delete(Path.Combine(a.Root,"save/b.sav"));await new Importer(s).Expand(a.Imported.ArtifactId);
            await Files.Verify(Path.Combine(a.Root,"save"),saved.Where(f=>f.Path!="b.sav").ToArray());Check(!File.Exists(Path.Combine(a.Root,"save/b.sav")),"repair does not recreate intentionally removed mutable save");Check(File.Exists(Path.Combine(a.Root,"game.exe")),"missing immutable game repaired");return new{a.Root,jobs=new Catalog(s).Jobs()};
        });
        await Test("concurrent-recovery-never-restores-consumed-progress",async(s,p)=>
        {
            var a=await Setup(s,p);await new Storage(s).DeleteExpanded(a.Imported.ArtifactId,a.Root);var reached=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var first=new Storage(s){Boundary=b=>{if(b=="reexpand-base-verified"){reached.TrySetResult();release.Task.GetAwaiter().GetResult();}}};var pending=Task.Run(()=>first.Reexpand(a.Imported.ArtifactId));await reached.Task.WaitAsync(TimeSpan.FromSeconds(20));
            try{await new Storage(s).Reexpand(a.Imported.ArtifactId);await File.WriteAllTextAsync(Path.Combine(a.Root,"save/a.sav"),"new progress after concurrent recovery");}finally{release.TrySetResult();}
            await pending.WaitAsync(TimeSpan.FromSeconds(20));Check(await File.ReadAllTextAsync(Path.Combine(a.Root,"save/a.sav"))=="new progress after concurrent recovery","stale continuation cannot replay consumed generation");return new{jobs=new Catalog(s).Jobs()};
        });
        await Test("app-backup-contains-protected-master-and-rebases-delete",async(s,p)=>
        {
            var a=await Setup(s,p);var saved=await Files.Inventory(Path.Combine(a.Root,"save"));await new Storage(s).DeleteExpanded(a.Imported.ArtifactId,a.Root);File.Delete(a.Archive);
            var backup=new AppBackup(s);string package=await backup.Create(Path.Combine(p,"packages"));var proof=await AppBackup.ValidatePackage(package);Check(proof.Files.Any(f=>f.Path=="assets/recovery/archives/"+a.Imported.ArtifactId+".zip"),"only retained master archive is a required package asset");string cloneRoot=await backup.Restore(package,Path.Combine(p,"restored-db"));
            Directory.Move(Path.Combine(s.Root,"recovery/archives"),Path.Combine(s.Root,"recovery/archives-offline"));var clone=new Store(cloneRoot);var config=clone.GetSettings();config.SevenZip=s.GetSettings().SevenZip;clone.SaveSettings(config);string restored=await new Storage(clone).Reexpand(a.Imported.ArtifactId);await Files.Verify(Path.Combine(restored,"save"),saved);
            Check(restored.StartsWith(cloneRoot+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)&&new Catalog(clone).Detail(a.Imported.WorkId).Installations.Single().Id==new Catalog(s).Detail(a.Imported.WorkId).Installations.Single().Id,"recovery binds existing installation ID to new root");
            string omitted=Path.Combine(p,"omitted-package");Directory.CreateDirectory(omitted);foreach(string file in Directory.EnumerateFiles(package,"*",SearchOption.AllDirectories)){string dest=Path.Combine(omitted,Path.GetRelativePath(package,file));Directory.CreateDirectory(Path.GetDirectoryName(dest)!);File.Copy(file,dest);}
            string asset="assets/recovery/archives/"+a.Imported.ArtifactId+".zip";File.Delete(Path.Combine(omitted,asset));await File.WriteAllTextAsync(Path.Combine(omitted,"package.json"),JsonSerializer.Serialize(proof with{Files=proof.Files.Where(f=>f.Path!=asset).ToArray()}));await Expect(()=>AppBackup.ValidatePackage(omitted));return new{package,cloneRoot,restored,assets=proof.Files.Select(f=>f.Path),saved};
        });
        await Test("restored-cancelled-delete-cannot-touch-old-management",async(s,p)=>
        {
            var a=await Setup(s,p);using var cancel=new CancellationTokenSource();await Expect(()=>new Storage(s){Boundary=b=>{if(b=="delete-verified")cancel.Cancel();}}.DeleteExpanded(a.Imported.ArtifactId,a.Root,ct:cancel.Token));var saved=await Files.Inventory(a.Root);
            var backup=new AppBackup(s);string package=await backup.Create(Path.Combine(p,"packages"));string cloneRoot=await backup.Restore(package,Path.Combine(p,"restored-db"));var clone=new Store(cloneRoot);string job=new Catalog(clone).Jobs().Single(j=>j.Kind=="storage-delete").Id;await Expect(()=>new Storage(clone).Retry(job));await Files.Verify(a.Root,saved);Check(new Catalog(s).Detail(a.Imported.WorkId).Installations.Single().State=="available","restored operation never removes original root");
            var config=clone.GetSettings();config.SevenZip=s.GetSettings().SevenZip;clone.SaveSettings(config);string newGame=await new Importer(clone).Expand(a.Imported.ArtifactId);var generation=new Saves(clone).Generations().First(g=>g.ProfileId==a.Profile);await new Saves(clone).Restore(generation.Id,a.Profile);Check(await File.ReadAllTextAsync(Path.Combine(newGame,"save/a.sav"))=="user save generation2 A","reviewed recovery can restore captured save only into new root");return new{cloneRoot,newGame,originalRoot=a.Root,job};
        });
        await Test("cancelled-retry-kill-resumes-with-running-state",async(s,p)=>
        {
            var a=await Setup(s,p);using var cancel=new CancellationTokenSource();await Expect(()=>new Storage(s){Boundary=b=>{if(b=="delete-verified")cancel.Cancel();}}.DeleteExpanded(a.Imported.ArtifactId,a.Root,ct:cancel.Token));var saved=await Files.Inventory(Path.Combine(a.Root,"save"));var killed=await KillChild(s.Root,"retry-delete-file");await new Storage(s).Recover();Check(!Directory.Exists(a.Root)&&new Catalog(s).Jobs().Single(j=>j.Kind=="storage-delete").State=="complete","killed explicit retry recovers its newly active deletion");await new Storage(s).Reexpand(a.Imported.ArtifactId);await Files.Verify(Path.Combine(a.Root,"save"),saved);return new{killed};
        });
        await Test("retained-evidence-is-locked-during-deletion",async(s,p)=>
        {
            var a=await Setup(s,p);bool archiveDenied=false,saveDenied=false;var storage=new Storage(s){Boundary=b=>{if(b!="delete-file")return;try{File.WriteAllText(Path.Combine(s.Root,"recovery/archives",a.Imported.ArtifactId+".zip"),"changed master");}catch(IOException){archiveDenied=true;}var generation=new Saves(s).Generations().First();try{File.WriteAllText(Path.Combine(generation.Root,generation.Files[0].Path),"changed generation");}catch(IOException){saveDenied=true;}}};await storage.DeleteExpanded(a.Imported.ArtifactId,a.Root);Check(archiveDenied&&saveDenied,"protected master and generations deny write/delete during publication");await storage.Reexpand(a.Imported.ArtifactId);Check(await File.ReadAllTextAsync(Path.Combine(a.Root,"save/a.sav"))=="user save generation2 A","protected evidence remains usable");return new{archiveDenied,saveDenied};
        });
        await Test("archive-ancestor-junction-replacement-holds-delete",async(s,p)=>
        {
            var a=await Setup(s,p);string outside=Path.Combine(p,"outside-archive-copy");Directory.CreateDirectory(outside);var storage=new Storage(s){Boundary=b=>{if(b!="delete-verified")return;string originals=Path.Combine(s.Root,"recovery/archives");Directory.Move(originals,originals+"-retained");File.Copy(Path.Combine(originals+"-retained",a.Imported.ArtifactId+".zip"),Path.Combine(outside,a.Imported.ArtifactId+".zip"));var psi=new ProcessStartInfo("powershell.exe"){UseShellExecute=false,CreateNoWindow=true};psi.ArgumentList.Add("-NoProfile");psi.ArgumentList.Add("-Command");psi.ArgumentList.Add("New-Item -ItemType Junction -Path '"+originals.Replace("'","''")+"' -Target '"+outside.Replace("'","''")+"' | Out-Null");using var child=Process.Start(psi)!;child.WaitForExit();Check(child.ExitCode==0,"fixture junction created");}};await Expect(()=>storage.DeleteExpanded(a.Imported.ArtifactId,a.Root));Check(Directory.Exists(a.Root)&&File.Exists(Path.Combine(a.Root,"save/extra.sav")),"changed protection ancestor prevents deletion before quarantine");return new{a.Root,outside};
        });
        await Test("added-DLL-never-launched-as-registered-payload",async(s,p)=>
        {
            var a=await Setup(s,p);string install=new Catalog(s).Detail(a.Imported.WorkId).Installations.Single().Id;await new InstallationSafety(s).ChooseExecutable(install,Path.Combine(a.Root,"game.exe"));await File.WriteAllTextAsync(Path.Combine(a.Root,"new.dll"),"unregistered replacement dependency");await Expect(()=>new InstallationSafety(s).Verify(install));Check(File.Exists(Path.Combine(a.Root,"new.dll")),"unknown DLL is held and never removed by launch validation");return new{a.Root,install};
        });
        foreach(var(kind,phase)in new[]{("app","backup-verified"),("app","backup-published"),("save","save-verified"),("save","save-published")})
            await Test("publication-"+phase+"-revalidates-before-complete",async(s,p)=>
            {
                var a=await Setup(s,p);void Boundary(string b)
                {
                    if(b!=phase)return;using var c=s.Open();var job=Store.Read(c,"SELECT stagePath,outputPath FROM Job WHERE kind=$kind",r=>(Stage:r.GetString(0),Output:r.GetString(1)),null,("$kind",kind=="app"?"app-backup":"save-backup")).Single();
                    if(phase.EndsWith("verified"))
                    {
                        string preserved=job.Stage+"-preserved",copy=Path.Combine(p,"outside-stage-copy");Directory.Move(job.Stage,preserved);CopyDirectory(preserved,copy);Junction(job.Stage,copy);
                    }
                    else
                    {
                        string victim=Directory.EnumerateFiles(job.Output,"a.sav",SearchOption.AllDirectories).Single();File.WriteAllText(victim,"changed after publish before DB commit");
                    }
                }
                if(kind=="app")await Expect(()=>new AppBackup(s){Boundary=Boundary}.Create(Path.Combine(p,"packages")));else await Expect(()=>new Saves(s){Boundary=Boundary}.Backup(a.Profile));
                Check(new Catalog(s).Jobs().Single(j=>j.Kind==(kind=="app"?"app-backup":"save-backup")).State!="complete","unusable public output is never recorded complete");if(kind=="save")Check(new Saves(s).Generations().Length==0,"invalid publication cannot create complete SaveGeneration");Check(await File.ReadAllTextAsync(Path.Combine(a.Root,"save/a.sav"))=="user save generation2 A","live source save retained");return new{phase,jobs=new Catalog(s).Jobs()};
            });
        foreach(string boundary in new[]{"delete-verified","delete-quarantined","delete-file","delete-directory-removed","delete-files-removed","delete-committed","reexpand-base-verified","reexpand-save","reexpand-committed"})
            await Test("killed-"+boundary,async(s,p)=>
            {
                var a=await Setup(s,p);var before=new Catalog(s).Detail(a.Imported.WorkId);var saves=await Files.Inventory(Path.Combine(a.Root,"save"));if(boundary.StartsWith("reexpand"))await new Storage(s).DeleteExpanded(a.Imported.ArtifactId,a.Root);var killed=await KillChild(s.Root,boundary);await new Saves(s).Recover();await new Importer(s).Recover();await new Storage(s).Recover();
                if(!boundary.StartsWith("reexpand")){Check(!Directory.Exists(a.Root)&&new Catalog(s).Detail(a.Imported.WorkId).Installations.Single().State=="missing","killed deletion resumes with DB reflecting real absent root");await new Storage(s).Reexpand(a.Imported.ArtifactId);}
                await Files.Verify(Path.Combine(a.Root,"save"),saves);var after=new Catalog(s).Detail(a.Imported.WorkId);Check(after.Work.Id==before.Work.Id&&after.Installations.Single().Id==before.Installations.Single().Id&&after.Work.Tags.Contains("保持するタグ"),"all interrupted operations preserve identity/tag/save");Check(new Catalog(s).Jobs().Where(j=>j.Kind.StartsWith("storage-")).All(j=>j.State=="complete"),"no partial operation reported complete");return new{boundary,killed,after,saves,jobs=new Catalog(s).Jobs()};
            });
        Console.WriteLine("Evidence: "+Path.Combine(root,"results.json"));if(failures>0)throw new Exception(failures+" storage tests failed.");
    }
    static async Task<object> KillChild(string root,string boundary)
    {
        var psi=new ProcessStartInfo(Environment.ProcessPath!){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};if(string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath),"dotnet",StringComparison.OrdinalIgnoreCase))psi.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);foreach(string a in new[]{"storage-crash-child",root,boundary})psi.ArgumentList.Add(a);using var child=Process.Start(psi)!;var output=child.StandardOutput.ReadToEndAsync();var error=child.StandardError.ReadToEndAsync();await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(45));Check(child.ExitCode!=0&&(await output).Contains("Forced storage exit"),"actual child process reached requested crash boundary");return new{child.ExitCode,output=await output,error=await error};
    }
    static void Check(bool value,string message){if(!value)throw new Exception(message);}
    static void CopyDirectory(string source,string destination){Guard(source);Guard(destination);Directory.CreateDirectory(destination);foreach(string file in Directory.EnumerateFiles(source,"*",SearchOption.AllDirectories)){string output=Path.Combine(destination,Path.GetRelativePath(source,file));Directory.CreateDirectory(Path.GetDirectoryName(output)!);File.Copy(file,output);}}
    static void Junction(string link,string destination){Guard(link);Guard(destination);var psi=new ProcessStartInfo("powershell.exe"){UseShellExecute=false,CreateNoWindow=true};foreach(string arg in new[]{"-NoProfile","-Command","New-Item -ItemType Junction -Path '"+link.Replace("'","''")+"' -Target '"+destination.Replace("'","''")+"' | Out-Null"})psi.ArgumentList.Add(arg);using var child=Process.Start(psi)!;child.WaitForExit();Check(child.ExitCode==0,"isolated fixture junction created");}
    static async Task Expect(Func<Task> action){try{await action();}catch{return;}throw new Exception("expected protective rejection");}
}
