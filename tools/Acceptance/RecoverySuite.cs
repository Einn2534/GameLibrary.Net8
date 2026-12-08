using Library.Core;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;

internal static class RecoverySuite
{
    public static async Task ToolHelper(string root,bool output)
    {
        Guard(root);Directory.CreateDirectory(root);
        string marker=Path.Combine(root,"tool-process.json");await File.WriteAllTextAsync(marker+".pending",JsonSerializer.Serialize(new{id=Environment.ProcessId,startedUtc=Process.GetCurrentProcess().StartTime.ToUniversalTime(),executable=Environment.ProcessPath}));File.Move(marker+".pending",marker);
        if(output){string block=new('x',4096);for(int i=0;i<5120;i++)await Console.Out.WriteAsync(block);await Console.Out.FlushAsync();}
        await Task.Delay(Timeout.Infinite);
    }
    public static async Task ToolOwner(string root)
    {
        Guard(root);var (exe,args)=Command("tool-linger",root);await Files.Run(exe,args,timeoutSeconds:120);
    }
    public static async Task Child(string root, string boundary, string? package)
    {
        Guard(root); var store = NewStore(root); var importer = new Importer(store); var backup = new AppBackup(store);
        void Kill(string name)
        {
            if (name != boundary) return;
            Console.WriteLine("Forced termination at " + name); Console.Out.Flush();
            Process.GetCurrentProcess().Kill(); Thread.Sleep(Timeout.Infinite);
        }
        importer.Boundary = Kill; backup.Boundary = Kill;
        if (boundary.StartsWith("import-")) await importer.Import(Path.GetFullPath("artifacts/fixtures/ten-videos.zip"));
        else if (boundary.StartsWith("backup-")) await backup.Create(Path.Combine(Path.GetDirectoryName(root)!, "packages"));
        else if (boundary.StartsWith("restore-")) await backup.Restore(package!, Path.Combine(Path.GetDirectoryName(root)!, "restored"));
        else
        {
            using var c = store.Open(); string artifact = (string)Store.Scalar(c, "SELECT id FROM Artifact LIMIT 1")!;
            await importer.Expand(artifact);
        }
        throw new Exception("Forced-termination boundary was not reached: " + boundary);
    }

    public static async Task Run(string requestedRoot)
    {
        Guard(requestedRoot); string root = Path.Combine(requestedRoot, "run-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..8]); Directory.CreateDirectory(root);
        string fixture = Path.GetFullPath("artifacts/fixtures/ten-videos.zip"); string fixtureHash = await Files.Hash(fixture);
        var results = new List<object>(); int failures = 0;
        async Task Test(string name, Func<string, Task<object>> action)
        {
            string path = Path.Combine(root, name); Directory.CreateDirectory(path);
            try { results.Add(new { name, passed = true, evidence = await action(path) }); Console.WriteLine(name + ": passed"); }
            catch (Exception e) { failures++; results.Add(new { name, passed = false, error = e.ToString() }); Console.WriteLine(name + ": FAILED " + e.Message); }
            File.WriteAllText(Path.Combine(root, "results.json"), JsonSerializer.Serialize(new { scope = "Actual killed Core processes/SQLite/files; adopted desktop lifecycle remains separate", fixture, fixtureHash, results }, new JsonSerializerOptions { WriteIndented = true }));
        }
        foreach (string phase in new[] { "import-inspected", "import-before-db", "import-after-db" })
            foreach (bool populated in new[] { false, true })
                await Test((populated ? "reimport-" : "first-") + phase, async path =>
                {
                    var store = NewStore(Path.Combine(path, "db")); var importer = new Importer(store); var catalog = new Catalog(store);
                    if (populated) { var record = await importer.Import(fixture); catalog.SetTag("work", [record.WorkId], "保持", "add"); }
                    var before = Snapshot(store); var killed = await KillChild(store.Root, phase); var interrupted = Snapshot(store);
                    await importer.Recover(); var imported = await importer.Import(fixture); var final = Snapshot(store);
                    Check(final.Work.Length == 1 && final.Media.Length == 10, "exactly one collection/ten children after retry");
                    if (populated) Check(before.Work.SequenceEqual(final.Work) && before.Media.SequenceEqual(final.Media) && catalog.Detail(imported.WorkId).Work.Tags.Contains("保持"), "reimport crash preserves stable IDs/tags");
                    if (phase == "import-after-db") Check(interrupted.Work.SequenceEqual(final.Work) && interrupted.Media.SequenceEqual(final.Media), "committed IDs reused after abnormal exit");
                    Check(await Files.Hash(fixture) == fixtureHash, "source archive unchanged"); Validate(store);
                    return new { killed, before, interrupted, final, database = store.DatabasePath };
                });
        foreach (string phase in new[] { "copying", "copy-progress", "extracting", "verified", "published", "db-committed" })
            await Test("expand-" + phase, async path =>
            {
                string source = Path.Combine(path, "ten-videos.zip");
                File.Copy(fixture, source);
                var store = NewStore(Path.Combine(path, "db")); var importer = new Importer(store); var catalog = new Catalog(store); var imported = await importer.Import(source);
                var initial = catalog.Detail(imported.WorkId); catalog.SetTag("media", [initial.Media[0].Id], "保持", "add"); var before = Snapshot(store);
                var killed = await KillChild(store.Root, phase); var interrupted = Snapshot(store);
                var interruptedJob = catalog.Jobs().Single(j => j.Kind == "expand");
                bool recoverWithoutArchive = phase is "verified" or "published";
                if (recoverWithoutArchive)
                {
                    string offline = Path.Combine(path, "offline.zip");
                    File.Move(source, offline);
                    source = offline;
                    var settings = store.GetSettings();
                    settings.SevenZip = Path.Combine(path, "unavailable-7z.exe");
                    store.SaveSettings(settings);
                    Check(interruptedJob.Phase == phase && interruptedJob.State == "running", "verified publication journal survives the kill");
                }
                var resumed = new Importer(new Store(store.Root));
                await resumed.Recover();
                var recoveredJob = catalog.Jobs().Single(j => j.Id == interruptedJob.Id);
                if (recoverWithoutArchive)
                    Check(recoveredJob.State == "complete" && recoveredJob.Phase == "committed" && catalog.Detail(imported.WorkId).Media.All(m => File.Exists(m.Path)), "recover must publish the existing job and files before any new expand, with extraction unavailable");
                var retryBoundaries = new List<string>();
                resumed.Boundary = retryBoundaries.Add;
                string expanded = await resumed.Expand(imported.ArtifactId); var final = Snapshot(store);
                if (recoverWithoutArchive) Check(retryBoundaries.Contains("cached-verified"), "explicit retry verifies the already published files");
                Check(before.Work.SequenceEqual(final.Work) && before.Media.SequenceEqual(final.Media) && before.Source.SequenceEqual(final.Source), "stable UUIDs and sources through publication boundaries");
                var detail = catalog.Detail(imported.WorkId); Check(detail.Media[0].Tags.Contains("保持") && detail.Media.All(m => File.Exists(m.Path)), "tags and real playback files retained");
                Check((await Files.Inventory(expanded)).Length == 11 && !Directory.EnumerateFiles(expanded, "*", SearchOption.AllDirectories).Any(p => Path.GetFileName(p).Contains("(1)")), "no numbered duplicate files");
                using var c = store.Open(); var proofs = JsonSerializer.Deserialize<FileProof[]>((string)Store.Scalar(c, "SELECT manifest FROM Materialization WHERE artifactId=$id", null, ("$id", imported.ArtifactId))!)!; await Files.Verify(expanded, proofs);
                Check(await Files.Hash(source) == fixtureHash && await Files.Hash(fixture) == fixtureHash, "source unchanged"); Validate(store); return new { killed, before, interrupted, recoveredJob, recoverWithoutArchive, retryBoundaries, final, expanded, proofs, database = store.DatabasePath };
            });

        await Test("same-zip-reimport-repairs-missing-media", async path =>
        {
            var store = NewStore(Path.Combine(path, "db"));
            var importer = new Importer(store);
            var catalog = new Catalog(store);
            var imported = await importer.Import(fixture);
            var initial = catalog.Detail(imported.WorkId);
            var mediaByPath = initial.Media.ToDictionary(m => m.RelativePath, m => m.Id);
            string tagged = mediaByPath["01.mp4"];
            catalog.SetTag("work", [imported.WorkId], "作品用", "add");
            catalog.SetTag("media", [tagged], "個別用", "add");
            string expanded = await importer.Expand(imported.ArtifactId);
            var before = Snapshot(store);

            // Move only the owned output so an actual repair is required.
            string missing = Path.Combine(expanded, "01.mp4");
            Check(Directory.GetParent(Path.GetFullPath(expanded))?.FullName == Path.Combine(store.Root, "expanded"), "expected the fresh test store's expansion");
            Files.RejectLinkAncestors(missing);
            File.Move(missing, Path.Combine(path, "withheld.mp4"));
            var repeated = await importer.Import(fixture);
            Check(repeated.WorkId == imported.WorkId && repeated.ArtifactId == imported.ArtifactId && !File.Exists(missing), "reimport preserves IDs and leaves expansion pending");
            var boundaries = new List<string>();
            importer.Boundary = boundaries.Add;
            Check(await importer.Expand(repeated.ArtifactId) == expanded && boundaries.Contains("extracting"), "repair must extract into the existing materialization");

            var detail = catalog.Detail(repeated.WorkId);
            Check(mediaByPath.Count == 10 && detail.Media.Length == 10 && detail.Media.All(m => m.WorkId == imported.WorkId && mediaByPath[m.RelativePath] == m.Id), "each video retains its ID and parent");
            Check(detail.Work.Tags.Contains("作品用") && detail.Media.Single(m => m.Tags.Contains("個別用")).Id == tagged, "work and individual tags retain their targets");
            Check(before.Source.SequenceEqual(Snapshot(store).Source), "repair preserves all MediaSource links");
            using var c = store.Open();
            var materialization = Store.Read(c, "SELECT root,manifest FROM Materialization WHERE artifactId=$a AND state='complete'",
                r => (Root: r.GetString(0), Proofs: JsonSerializer.Deserialize<FileProof[]>(r.GetString(1))!), null, ("$a", imported.ArtifactId)).Single();
            var members = Store.Read(c, "SELECT path,bytes,sha256 FROM ArchiveMember WHERE artifactId=$a ORDER BY path",
                r => new FileProof(r.GetString(0), r.GetInt64(1), r.GetString(2)), null, ("$a", imported.ArtifactId));
            using var archive = System.IO.Compression.ZipFile.OpenRead(fixture);
            var expected = archive.Entries.Where(e => e.Name.Length > 0).Select(e =>
            {
                using var entry = e.Open();
                return new FileProof(e.FullName, e.Length, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(entry)));
            }).ToArray();
            string inventoryHash = Files.InventoryHash(expected);
            Check(materialization.Root == expanded && expected.Length == 11 && Files.InventoryHash(materialization.Proofs) == inventoryHash &&
                Files.InventoryHash(members.ToArray()) == inventoryHash && Files.InventoryHash(await Files.Inventory(expanded)) == inventoryHash, "ZIP entries, SQLite manifest, members and real repaired files agree");
            Validate(store);
            return new { imported, repeated, mediaByPath, tagged, detail.Work.Tags, expanded, boundaries, inventoryHash, materialization.Proofs };
        });

        await Test("app-backup-live-and-restore", async path =>
        {
            var store = NewStore(Path.Combine(path, "db")); var importer = new Importer(store); var catalog = new Catalog(store); var backup = new AppBackup(store);
            var imported = await importer.Import(fixture); catalog.SetTag("work", [imported.WorkId], "バックアップ前", "add"); await importer.Expand(imported.ArtifactId);
            Directory.CreateDirectory(Path.Combine(store.Root, "cache")); await File.WriteAllTextAsync(Path.Combine(store.Root, "cache", "sample.bin"), "managed cache copy fixture");
            var before = Snapshot(store); string package = await backup.Create(Path.Combine(path, "packages")); var validated = await AppBackup.ValidatePackage(package);
            catalog.SetTag("work", [imported.WorkId], "バックアップ後", "add");
            string restoredRoot = await backup.Restore(package, Path.Combine(path, "restored")); var restored = new Store(restoredRoot); var restoredCatalog = new Catalog(restored); var after = Snapshot(restored);
            Check(before.Work.SequenceEqual(after.Work) && before.Media.SequenceEqual(after.Media), "DB snapshot UUIDs retained");
            Check(restoredCatalog.Detail(imported.WorkId).Work.Tags.Contains("バックアップ前") && !restoredCatalog.Detail(imported.WorkId).Work.Tags.Contains("バックアップ後"), "consistent capture before later tag write");
            Check(await File.ReadAllTextAsync(Path.Combine(restoredRoot, "cache", "sample.bin")) == "managed cache copy fixture", "owned cache assets restored");
            using(var c=restored.Open())Check(restored.GetSettings().ExpandedRoot.StartsWith(restoredRoot) && ((string)Store.Scalar(c,"SELECT root FROM Materialization WHERE artifactId=$id",null,("$id",imported.ArtifactId))!).StartsWith(restoredRoot) && restoredCatalog.Detail(imported.WorkId).Media.All(m => m.Path==null), "archive outputs separated and marked unavailable until re-expanded");
            var restoredSettings=restored.GetSettings();restoredSettings.SevenZip=store.GetSettings().SevenZip;restored.SaveSettings(restoredSettings);
            await new Importer(restored).Expand(imported.ArtifactId); Validate(restored); Check(await Files.Hash(fixture) == fixtureHash, "source preserved");
            string marker = Path.Combine(path, "occupied"); Directory.CreateDirectory(marker); await File.WriteAllTextAsync(Path.Combine(marker, "keep.txt"), "preserve");
            await ExpectFailure(() => backup.Restore(package, marker)); Check(await File.ReadAllTextAsync(Path.Combine(marker, "keep.txt")) == "preserve", "occupied restore destination preserved");
            string badPackage = Path.Combine(path, "damaged-package"); CopyDirectory(package, badPackage); await File.WriteAllTextAsync(Path.Combine(badPackage, "library.sqlite"), "damaged isolated backup copy");
            await ExpectFailure(() => backup.Restore(badPackage, Path.Combine(path, "failed-restore"))); Check(!Directory.Exists(Path.Combine(path, "failed-restore")), "corrupt package does not publish a database");
            string mismatched=Path.Combine(path,"mismatched-references");CopyDirectory(package,mismatched);
            var reference=System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(mismatched,"references.json")))!;
            reference["tables"]!["FileLocation"]![0]!["path"]="unrelated fixture path";await File.WriteAllTextAsync(Path.Combine(mismatched,"references.json"),reference.ToJsonString());
            var altered=validated with {Files=validated.Files.Select(p=>p.Path=="references.json"?p with {Bytes=new FileInfo(Path.Combine(mismatched,p.Path)).Length,Sha256=Files.Hash(Path.Combine(mismatched,p.Path)).GetAwaiter().GetResult()}:p).ToArray()};
            await File.WriteAllTextAsync(Path.Combine(mismatched,"package.json"),JsonSerializer.Serialize(altered));
            await ExpectFailure(()=>AppBackup.ValidatePackage(mismatched));
            return new { before, after, package, validated, restoredRoot, database = restored.DatabasePath };
        });
        await Test("app-backup-cancel-retry",async path=>
        {
            var store=NewStore(Path.Combine(path,"db"));var imported=await new Importer(store).Import(fixture);var backup=new AppBackup(store);using var stop=new CancellationTokenSource();backup.Boundary=phase=>{if(phase=="backup-started")stop.Cancel();};
            await ExpectFailure(()=>backup.Create(Path.Combine(path,"packages"),stop.Token));
            var failed=new Catalog(store).Jobs().Single(j=>j.Kind=="app-backup");Check(failed.State=="cancelled","cancelled backup is not successful");backup.Boundary=null;
            string recovered=await backup.Retry(failed.Id);await AppBackup.ValidatePackage(recovered);
            using var restoreStop=new CancellationTokenSource();backup.Boundary=phase=>{if(phase=="restore-started")restoreStop.Cancel();};string destination=Path.Combine(path,"restored");
            await ExpectFailure(()=>backup.Restore(recovered,destination,restoreStop.Token));var cancelled=new Catalog(store).Jobs().Single(j=>j.Kind=="app-restore");Check(cancelled.State=="cancelled"&&!Directory.Exists(destination),"cancelled restore does not publish");backup.Boundary=null;
            string restored=await backup.Retry(cancelled.Id);Check(new Catalog(new Store(restored)).Detail(imported.WorkId).Media.Length==10,"same restore target can be retried without losing journal");
            Check(await Files.Hash(fixture)==fixtureHash,"source unchanged");return new{failed,cancelled,recovered,restored};
        });
        await Test("external-tool-output-bound",async path=>
        {
            var (exe,args)=Command("tool-large-output",path);var watch=Stopwatch.StartNew();string failure="";
            try{await Files.Run(exe,args,timeoutSeconds:30);}catch(Exception e){failure=e.ToString();}
            Check(failure.Contains("出力が上限を超えました")&&watch.Elapsed.TotalSeconds<10,"oversized output is rejected promptly instead of deadlocking");
            return new{elapsedMilliseconds=watch.Elapsed.TotalMilliseconds,failure};
        });
        await Test("external-tool-owner-kill",async path=>
        {
            var (exe,args)=Command("tool-owner",path);var start=new ProcessStartInfo(exe){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};foreach(var arg in args)start.ArgumentList.Add(arg);
            using var owner=Process.Start(start)!;var stdout=owner.StandardOutput.ReadToEndAsync();var stderr=owner.StandardError.ReadToEndAsync();Process? tool=null;
            try
            {
                var wait=Stopwatch.StartNew();while(!File.Exists(Path.Combine(path,"tool-process.json"))&&wait.Elapsed.TotalSeconds<10)await Task.Delay(10);
                using var marker=JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(path,"tool-process.json")));int pid=marker.RootElement.GetProperty("id").GetInt32();tool=Process.GetProcessById(pid);
                Check(!tool.HasExited&&!owner.HasExited&&tool.MainModule!.FileName.Equals(exe,StringComparison.OrdinalIgnoreCase),"tracked owner and owned helper are live");
                owner.Kill();await owner.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));await tool.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                return new{ownerId=owner.Id,toolId=tool.Id,ownerExitCode=owner.ExitCode,toolExitCode=tool.ExitCode,stdout=await stdout,stderr=await stderr};
            }
            finally{if(!owner.HasExited)owner.Kill(true);if(tool!=null){if(!tool.HasExited)tool.Kill();tool.Dispose();}}
        });
        foreach (string phase in new[] { "backup-verified", "backup-published", "restore-verified", "restore-published" })
            await Test("app-" + phase, async path =>
            {
                var store = NewStore(Path.Combine(path, "db")); var imported = await new Importer(store).Import(fixture); new Catalog(store).SetTag("work", [imported.WorkId], "保持", "add");
                var backup = new AppBackup(store); string? package = phase.StartsWith("restore-") ? await backup.Create(Path.Combine(path, "initial-package")) : null;
                var killed = await KillChild(store.Root, phase, package); await backup.Recover();
                using var c = store.Open(); var completed = Store.Read(c, "SELECT outputPath,kind,state,phase FROM Job WHERE kind=$kind", r => new { Output = r.GetString(0), Kind = r.GetString(1), State = r.GetString(2), Phase = r.GetString(3) }, null, ("$kind", phase.StartsWith("restore-") ? "app-restore" : "app-backup")).Single();
                Check(completed.State == "complete" && Directory.Exists(completed.Output), "verified generation recovered/published");
                if (completed.Kind == "app-backup") await AppBackup.ValidatePackage(completed.Output);
                else { var restored = new Store(completed.Output); Check(Snapshot(store).Work.SequenceEqual(Snapshot(restored).Work) && new Catalog(restored).Detail(imported.WorkId).Work.Tags.Contains("保持"), "restored DB identity and tags"); Validate(restored); }
                Check(await Files.Hash(fixture) == fixtureHash, "source preserved"); Validate(store); return new { killed, completed, database = store.DatabasePath };
            });
        Console.WriteLine("Evidence: " + Path.Combine(root, "results.json"));
        if (failures > 0) throw new Exception($"{failures} recovery tests failed; evidence retained.");
    }

    static Store NewStore(string root) { var s = new Store(root); var options = s.GetSettings(); options.SevenZip = @"C:\Users\einn\scoop\apps\7zip\current\7z.exe"; s.SaveSettings(options); return s; }
    record DbSnapshot(string[] Work, string[] Media, string[] Source, object[] Jobs);
    static DbSnapshot Snapshot(Store s) { using var c = s.Open(); return new(Store.Read(c, "SELECT id FROM Work ORDER BY id", r => r.GetString(0)).ToArray(), Store.Read(c, "SELECT id FROM MediaItem ORDER BY id", r => r.GetString(0)).ToArray(), Store.Read(c, "SELECT mediaId||':'||memberId||':'||artifactId FROM MediaSource ORDER BY mediaId", r => r.GetString(0)).ToArray(), Store.Read<object>(c, "SELECT kind,state,phase,stagePath,outputPath,error FROM Job ORDER BY kind", r => new { Kind = r.GetString(0), State = r.GetString(1), Phase = r.GetString(2), Stage = r.IsDBNull(3) ? null : r.GetString(3), Output = r.IsDBNull(4) ? null : r.GetString(4), Error = r.IsDBNull(5) ? null : r.GetString(5) }).ToArray()); }
    static async Task<object> KillChild(string root, string phase, string? package = null)
    {
        var psi = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        if (string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath),"dotnet", StringComparison.OrdinalIgnoreCase)) psi.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        foreach (string arg in new[] { "crash-child", root, phase }) psi.ArgumentList.Add(arg); if (package != null) psi.ArgumentList.Add(package);
        using var child = Process.Start(psi)!; var output = child.StandardOutput.ReadToEndAsync(); var error = child.StandardError.ReadToEndAsync();
        try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)); } catch { child.Kill(true); throw; }
        string text = await output; string errors = await error; Check(child.ExitCode != 0 && text.Contains("Forced termination at " + phase), "actual child process was killed at the named boundary");
        return new { phase, child.Id, child.ExitCode, stdout = text, stderr = errors };
    }
    static (string Exe,string[] Args) Command(string mode,string root)
    {
        string exe=Environment.ProcessPath!;var args=new List<string>();if(string.Equals(Path.GetFileNameWithoutExtension(exe),"dotnet",StringComparison.OrdinalIgnoreCase))args.Add(Assembly.GetExecutingAssembly().Location);args.Add(mode);args.Add(root);return(exe,args.ToArray());
    }
    static void Guard(string root) { if (!Path.GetFullPath(root).StartsWith(Path.GetFullPath("artifacts") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Recovery tests are restricted to workspace artifacts copies."); }
    static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    static async Task ExpectFailure(Func<Task> action) { bool failed = false; try { await action(); } catch { failed = true; } Check(failed, "operation should fail"); }
    static void Validate(Store s) { using var c = s.Open(); Check((string?)Store.Scalar(c, "PRAGMA integrity_check") == "ok" && Store.Read(c, "PRAGMA foreign_key_check", r => r.GetValue(0)).Count == 0, "database integrity after recovery"); }
    static void CopyDirectory(string source, string destination) { Directory.CreateDirectory(destination); foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories)) { string target = Path.Combine(destination, Path.GetRelativePath(source, file)); Directory.CreateDirectory(Path.GetDirectoryName(target)!); File.Copy(file, target); } }
}
