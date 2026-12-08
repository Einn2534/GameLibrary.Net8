using Library.Core;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;

internal static class SaveSuite
{
    static void Guard(string root){if(!Path.GetFullPath(root).StartsWith(Path.GetFullPath("artifacts")+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Save tests require isolated artifacts root.");}
    public static async Task Child(string root,string boundary)
    {
        Guard(root);var store=new Store(root);var saves=new Saves(store);saves.Boundary=name=>{if(name==boundary){Console.WriteLine("Forced save exit at "+name);Console.Out.Flush();Process.GetCurrentProcess().Kill();Thread.Sleep(Timeout.Infinite);}};
        using var c=store.Open();string profile=(string)Store.Scalar(c,"SELECT id FROM SaveProfile LIMIT 1")!;
        if(boundary.StartsWith("save-restore")){string generation=(string)Store.Scalar(c,"SELECT id FROM SaveGeneration ORDER BY createdUtc LIMIT 1")!;await saves.Restore(generation,profile);}else await saves.Backup(profile);
        throw new Exception("Save kill boundary was not reached.");
    }
    public static async Task Run(string parent)
    {
        Guard(parent);string root=Path.Combine(parent,"run-"+DateTime.UtcNow.ToString("yyyyMMdd-HHmmss")+"-"+Store.Id()[..8]);Directory.CreateDirectory(root);var results=new List<object>();int failed=0;
        async Task Test(string name,Func<Store,string,Task<object>> body)
        {
            string p=Path.Combine(root,name);var store=new Store(Path.Combine(p,"db"));
            try{var evidence=await body(store,p);using var c=store.Open();Check((string?)Store.Scalar(c,"PRAGMA integrity_check")=="ok"&&Store.Read(c,"PRAGMA foreign_key_check",r=>r.GetValue(0)).Count==0,"DB integrity/FK");results.Add(new{name,passed=true,evidence});Console.WriteLine("PASS "+name);}
            catch(Exception e){failed++;results.Add(new{name,passed=false,error=e.ToString()});Console.WriteLine("FAIL "+name+": "+e.Message);}
            await File.WriteAllTextAsync(Path.Combine(root,"results.json"),JsonSerializer.Serialize(results,new JsonSerializerOptions{WriteIndented=true}));
        }
        async Task<(ImportResult Game,string Profile,string Root)> Setup(Store s,string p,string name="game",string binary="not executed test binary")
        {
            string game=Path.Combine(p,name);Directory.CreateDirectory(Path.Combine(game,"save"));await File.WriteAllTextAsync(Path.Combine(game,"game.exe"),binary);await File.WriteAllTextAsync(Path.Combine(game,"save","a.sav"),"first A");await File.WriteAllTextAsync(Path.Combine(game,"save","b.sav"),"first B");var imported=await new Importer(s).Import(game);var installation=new Catalog(s).Detail(imported.WorkId).Installations.Single();string profile=await new Saves(s).Configure(installation.Id,["save"],true,"explicit fixture save paths");return(imported,profile,game);
        }
        await Test("generation-restore-retains-preimage",async(s,p)=>
        {
            var setup=await Setup(s,p);var saves=new Saves(s);string generation=await saves.Backup(setup.Profile);await File.WriteAllTextAsync(Path.Combine(setup.Root,"save","a.sav"),"second A");await File.WriteAllTextAsync(Path.Combine(setup.Root,"save","extra.sav"),"second extra");var before=await Files.Inventory(Path.Combine(setup.Root,"save"));await saves.Restore(generation,setup.Profile);
            Check(await File.ReadAllTextAsync(Path.Combine(setup.Root,"save","a.sav"))=="first A"&&!File.Exists(Path.Combine(setup.Root,"save","extra.sav")),"target matches selected old generation");var retained=saves.Generations(setup.Profile).Single(g=>g.Id!=generation);await saves.Verify(retained.Id);Check(retained.Files.Any(f=>f.Path=="save/extra.sav")&&await File.ReadAllTextAsync(Path.Combine(retained.Root,"save/a.sav"))=="second A","preimage retained including removed extra");Check(!Directory.EnumerateDirectories(setup.Root,".GameLibrary-save-write-*").Any(),"private publication scratch cleaned");return new{generation,retained,before,after=await Files.Inventory(Path.Combine(setup.Root,"save"))};
        });
        await Test("different-release-explicit-compatibility",async(s,p)=>
        {
            var a=await Setup(s,p,"A","A binary");var b=await Setup(s,p,"B","B binary");new Identity(s).Merge(b.Game.WorkId,a.Game.WorkId,"same Work but distinct versions");var saves=new Saves(s);string generation=await saves.Backup(a.Profile);await File.WriteAllTextAsync(Path.Combine(b.Root,"save/a.sav"),"protected B current");await Expect(()=>saves.Restore(generation,b.Profile));Check(await File.ReadAllTextAsync(Path.Combine(b.Root,"save/a.sav"))=="protected B current","same Work is not save compatibility");await saves.ConfirmCompatibility(generation,b.Profile,"explicit compatible fixture versions");await saves.Restore(generation,b.Profile);Check(await File.ReadAllTextAsync(Path.Combine(b.Root,"save/a.sav"))=="first A","explicit target payload proof allows restore");await File.WriteAllTextAsync(Path.Combine(b.Root,"game.exe"),"changed unrelated binary");await Expect(()=>saves.Restore(generation,b.Profile));return new{generation,a.Profile,targetProfile=b.Profile};
        });
        await Test("corrupt-generation-no-overwrite",async(s,p)=>
        {
            var setup=await Setup(s,p);var saves=new Saves(s);string generation=await saves.Backup(setup.Profile);var g=saves.Generations().Single();await File.WriteAllTextAsync(Path.Combine(g.Root,"save/a.sav"),"corrupt copy");await File.WriteAllTextAsync(Path.Combine(setup.Root,"save/a.sav"),"protected current");await Expect(()=>saves.Restore(generation,setup.Profile));Check(await File.ReadAllTextAsync(Path.Combine(setup.Root,"save/a.sav"))=="protected current","bad generation never writes target");return new{generation};
        });
        await Test("cancel-before-publication-recover",async(s,p)=>
        {
            var setup=await Setup(s,p);var saves=new Saves(s);string generation=await saves.Backup(setup.Profile);await File.WriteAllTextAsync(Path.Combine(setup.Root,"save/a.sav"),"current2");using var stop=new CancellationTokenSource();saves.Boundary=b=>{if(b=="save-restore-verified")stop.Cancel();};await Expect(()=>saves.Restore(generation,setup.Profile,stop.Token));Check(await File.ReadAllTextAsync(Path.Combine(setup.Root,"save/a.sav"))=="current2","cancel leaves original before publication");await new Saves(s).Recover();Check(await File.ReadAllTextAsync(Path.Combine(setup.Root,"save/a.sav"))=="first A","verified journal resumes safely");return new{generation,jobs=new Catalog(s).Jobs()};
        });
        await Test("external-change-held-after-verification",async(s,p)=>
        {
            var setup=await Setup(s,p);var saves=new Saves(s);string generation=await saves.Backup(setup.Profile);await File.WriteAllTextAsync(Path.Combine(setup.Root,"save/a.sav"),"current2");saves.Boundary=b=>{if(b=="save-restore-verified")File.WriteAllText(Path.Combine(setup.Root,"save/a.sav"),"external new save");};await Expect(()=>saves.Restore(generation,setup.Profile));await new Saves(s).Recover();Check(await File.ReadAllTextAsync(Path.Combine(setup.Root,"save/a.sav"))=="external new save","external post-backup save never overwritten by retry/recovery");Check(new Catalog(s).Jobs().Any(j=>j.Kind=="save-restore"&&j.State=="failed"),"held restore is not successful");return new{generation,jobs=new Catalog(s).Jobs()};
        });
        await Test("long-path-app-backup",async(s,p)=>
        {
            await Task.CompletedTask;return await LongPathCase(s,p,Setup);
        });
        await Test("missing-save-directory-restore",async(s,p)=>
        {
            var setup=await Setup(s,p);var saves=new Saves(s);string generation=await saves.Backup(setup.Profile);foreach(string file in Directory.EnumerateFiles(Path.Combine(setup.Root,"save")))File.Delete(file);Directory.Delete(Path.Combine(setup.Root,"save"));await saves.Restore(generation,setup.Profile);await Files.Verify(setup.Root,saves.Generations().Single(g=>g.Id==generation).Files);return new{generation};
        });
        await Test("added-payload-no-save-compatibility",async(s,p)=>
        {
            var setup=await Setup(s,p);var saves=new Saves(s);string generation=await saves.Backup(setup.Profile);await File.WriteAllTextAsync(Path.Combine(setup.Root,"upgrade.dll"),"added game patch payload");await File.WriteAllTextAsync(Path.Combine(setup.Root,"save/a.sav"),"protected current");await Expect(()=>saves.Restore(generation,setup.Profile));Check(await File.ReadAllTextAsync(Path.Combine(setup.Root,"save/a.sav"))=="protected current","added DLL changes payload compatibility");return new{generation};
        });
        await Test("external-deletion-held",async(s,p)=>
        {
            var setup=await Setup(s,p);var saves=new Saves(s);string generation=await saves.Backup(setup.Profile);await File.WriteAllTextAsync(Path.Combine(setup.Root,"save/a.sav"),"current2");saves.Boundary=b=>{if(b=="save-restore-verified")File.Delete(Path.Combine(setup.Root,"save/a.sav"));};await Expect(()=>saves.Restore(generation,setup.Profile));await new Saves(s).Recover();Check(!File.Exists(Path.Combine(setup.Root,"save/a.sav")),"external removal not silently replaced");return new{generation,jobs=new Catalog(s).Jobs()};
        });
        await Test("unknown-scratch-file-retained",async(s,p)=>
        {
            var setup=await Setup(s,p);var saves=new Saves(s);string generation=await saves.Backup(setup.Profile);await File.WriteAllTextAsync(Path.Combine(setup.Root,"save/a.sav"),"current2");await File.WriteAllTextAsync(Path.Combine(setup.Root,"save/b.sav"),"current B");string? injected=null;saves.Boundary=b=>{if(b=="save-restore-file"&&injected==null){string scratch=Directory.EnumerateDirectories(setup.Root,".GameLibrary-save-write-*").Single();injected=Path.Combine(scratch,Store.Id()+".tmp");File.WriteAllText(injected,"external protected file");}};await Expect(()=>saves.Restore(generation,setup.Profile));await new Saves(s).Recover();Check(injected!=null&&await File.ReadAllTextAsync(injected)=="external protected file","unregistered GUID file is not deleted");return new{generation,injected,jobs=new Catalog(s).Jobs()};
        });
        foreach(string boundary in new[]{"save-copying","save-verified","save-published","save-committed","save-restore-verified","save-restore-file","save-restore-published","save-restore-committed"})
            await Test("killed-"+boundary,async(s,p)=>
        {
                var setup=await Setup(s,p);var saves=new Saves(s);string? generation=null;
                if(boundary.StartsWith("save-restore")){generation=await saves.Backup(setup.Profile);await File.WriteAllTextAsync(Path.Combine(setup.Root,"save/a.sav"),"second A");await File.WriteAllTextAsync(Path.Combine(setup.Root,"save/b.sav"),"second B");await File.WriteAllTextAsync(Path.Combine(setup.Root,"save/extra.sav"),"retained extra");}
                var killed=await KillChild(s.Root,boundary);await saves.Recover();
                if(!boundary.StartsWith("save-restore")&&saves.Generations(setup.Profile).Length==0)await saves.Backup(setup.Profile);
                foreach(var g in saves.Generations(setup.Profile))await saves.Verify(g.Id);
                if(boundary.StartsWith("save-restore")){Check(await File.ReadAllTextAsync(Path.Combine(setup.Root,"save/a.sav"))=="first A"&&await File.ReadAllTextAsync(Path.Combine(setup.Root,"save/b.sav"))=="first B"&&!File.Exists(Path.Combine(setup.Root,"save/extra.sav")),"recover interrupted target and preserve exact requested generation");Check(saves.Generations(setup.Profile).Length==2,"before restore generation retained exactly once");}
                Check(new Catalog(s).Jobs().Where(j=>j.Kind is "save-backup" or "save-restore").All(j=>j.State=="complete"),"no partial successful state");return new{boundary,killed,generation,generations=saves.Generations(setup.Profile),jobs=new Catalog(s).Jobs()};
            });
        Console.WriteLine("Evidence: "+Path.Combine(root,"results.json"));if(failed>0)throw new Exception(failed+" save tests failed.");
    }
    static async Task<object> LongPathCase(Store s,string p,Func<Store,string,string,string,Task<(ImportResult Game,string Profile,string Root)>> Setup)
    {
        var setup=await Setup(s,p,"game","not executed test binary");var saves=new Saves(s);string generation=await saves.Backup(setup.Profile);string package=await new AppBackup(s).Create(Path.Combine(p,new string('a',70),new string('b',70)));await AppBackup.ValidatePackage(package);Check(Directory.EnumerateFiles(package,"*",SearchOption.AllDirectories).Any(f=>f.Length>260),"fixture exercises extended Windows paths");return new{package,generation,maxPath=Directory.EnumerateFiles(package,"*",SearchOption.AllDirectories).Max(f=>f.Length)};
    }
    static async Task<object> KillChild(string root,string boundary)
    {
        string exe=Environment.ProcessPath!;var psi=new ProcessStartInfo(exe){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};if(Path.GetFileNameWithoutExtension(exe).Equals("dotnet",StringComparison.OrdinalIgnoreCase))psi.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);foreach(string a in new[]{"save-crash-child",root,boundary})psi.ArgumentList.Add(a);using var child=Process.Start(psi)!;var output=child.StandardOutput.ReadToEndAsync();var error=child.StandardError.ReadToEndAsync();await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(40));Check(child.ExitCode!=0&&(await output).Contains("Forced save exit"),"actual child reached and was killed at requested boundary");return new{child.ExitCode,output=await output,error=await error};
    }
    static void Check(bool value,string message){if(!value)throw new Exception(message);}
    static async Task Expect(Func<Task> action){try{await action();}catch{return;}throw new Exception("expected protective failure");}
}
