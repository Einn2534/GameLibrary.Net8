using Library.Core;
using System.IO.Compression;
using System.Text.Json;

internal static class OrganizationSuite
{
    public static async Task Run(string requestedRoot)
    {
        string artifacts = Path.GetFullPath("artifacts") + Path.DirectorySeparatorChar;
        if (!Path.GetFullPath(requestedRoot).StartsWith(artifacts, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Tests must stay inside this workspace's artifacts directory.");
        string root = Path.Combine(requestedRoot, "run-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        string fixture = Path.GetFullPath("artifacts/fixtures/ten-videos.zip");
        string clips = Path.GetFullPath("artifacts/fixtures/ten-videos");
        var results = new List<object>(); int failures = 0;
        async Task Test(string id, Func<Store, Task<object>> action)
        {
            var store = new Store(Path.Combine(root, id, "db")); var settings = store.GetSettings();
            settings.SevenZip = @"C:\Users\einn\scoop\apps\7zip\current\7z.exe"; store.SaveSettings(settings);
            try
            {
                var evidence = await action(store);
                using var c = store.Open();
                Check(Store.Read(c, "PRAGMA foreign_key_check", r => r.GetValue(0)).Count == 0, "foreign key integrity");
                Check((string?)Store.Scalar(c, "PRAGMA integrity_check") == "ok", "SQLite integrity");
                results.Add(new { id, passed = true, evidence, database = store.DatabasePath });
                Console.WriteLine(id + ": passed");
            }
            catch (Exception e) { failures++; results.Add(new { id, passed = false, error = e.ToString(), database = store.DatabasePath }); Console.WriteLine(id + ": FAILED " + e.Message); }
            File.WriteAllText(Path.Combine(root, "results.json"), JsonSerializer.Serialize(new { scope = "Core integration with actual files/7-Zip; UI and service acceptance remain separate", fixture, fixtureSha256 = await Files.Hash(fixture), results }, new JsonSerializerOptions { WriteIndented = true }));
        }
        string Input(Store s) { string p = Path.Combine(Path.GetDirectoryName(s.Root)!, "input"); Directory.CreateDirectory(p); return p; }
        async Task<ImportResult> Game(Store s, Importer importer, string name, string content)
        {
            string p = Path.Combine(Input(s), name); Directory.CreateDirectory(p);
            await File.WriteAllTextAsync(Path.Combine(p, "game.exe"), "Nonexecuted identity fixture: " + content);
            await File.WriteAllTextAsync(Path.Combine(p, "save.dat"), "generation 1");
            return await importer.Import(p);
        }

        await Test("T02-T03-T04-tags", async s =>
        {
            var importer = new Importer(s); var catalog = new Catalog(s); var tags = new Tags(s);
            var imported = await importer.Import(fixture); var media = catalog.Detail(imported.WorkId).Media;
            tags.SetAutomatic("work", imported.WorkId, "fixture-source", ["自動タグ", "共通"]);
            catalog.SetTag("work", [imported.WorkId], "自動タグ", "exclude");
            catalog.SetTag("work", [imported.WorkId], " 手動タグ ", "add");
            tags.SetAutomatic("work", imported.WorkId, "fixture-source", ["自動タグ", "共通"]);
            catalog.SetTag("media", [media[0].Id], "共通", "exclude");
            var d = catalog.Detail(imported.WorkId);
            Check(d.Work.Tags.Contains("共通") && !d.Work.Tags.Contains("自動タグ") && d.Work.Tags.Contains("手動タグ"), "source refetch preserves overrides");
            Check(!d.Media[0].Tags.Contains("共通") && d.Media.Skip(1).All(m => m.Tags.Contains("共通")), "child exclusion does not affect sibling or parent");
            catalog.SetTag("media", [media[0].Id, media[1].Id], "一括", "add");
            var bulkId = catalog.TagDictionary().Single(x => x.Name == "一括").Id;
            using var connection = s.Open();
            var originalRefs = Store.Read(connection, "SELECT targetId,tagId FROM TagOverride WHERE tagId=$id ORDER BY targetId", r => (r.GetString(0), r.GetString(1)), null, ("$id", bulkId)).ToArray();
            tags.Rename(bulkId, "まとめて"); tags.AddAlias(bulkId, "Bulk");
            Check(catalog.TagDictionary().Single(x => x.Name == "まとめて").Id == bulkId, "rename preserves tag UUID");
            var renamedRefs = Store.Read(connection, "SELECT targetId,tagId FROM TagOverride WHERE tagId=$id ORDER BY targetId", r => (r.GetString(0), r.GetString(1)), null, ("$id", bulkId)).ToArray();
            Check(originalRefs.SequenceEqual(renamedRefs), "rename preserves references");
            catalog.SetTag("work", [imported.WorkId], "Bulk", "add");
            Check(catalog.Search(new(Tags: [" bulk "])).Total == 1 && catalog.Search(new(ExcludeTags: ["一括"])).Total == 0, "AND/exclude alias resolution");
            catalog.SetTag("work", [imported.WorkId], "統合先", "add");
            var target = catalog.TagDictionary().Single(x => x.Name == "統合先").Id;
            catalog.SetTag("media", [media[0].Id], "まとめて", "exclude");
            int affected = tags.Merge(bulkId, target);
            Check(catalog.Detail(imported.WorkId).Work.Tags.Contains("統合先") && !catalog.Detail(imported.WorkId).Media[0].Tags.Contains("統合先"), "merge preserves child exclusion");
            Check(Store.Read(connection, "SELECT tagId FROM TagOverride WHERE tagId=$id", r => r.GetString(0), null, ("$id", bulkId)).Count > 0, "merge does not reissue reference UUIDs");
            catalog.SetTag("media", [media[0].Id], "一括", "clear");
            Check(catalog.Detail(imported.WorkId).Media[0].Tags.Contains("統合先"), "clear merged alias exclusions");
            var before = catalog.Detail(imported.WorkId).Media.Select(m => string.Join('|', m.Tags)).ToArray();
            ExpectFailure(() => catalog.SetTag("media", [media[0].Id, Guid.NewGuid().ToString()], "失敗入力", "add"));
            Check(before.SequenceEqual(catalog.Detail(imported.WorkId).Media.Select(m => string.Join('|', m.Tags))) && !catalog.TagDictionary().Any(x => x.Name == "失敗入力"), "failed batch rolls back all changes");
            Check(tags.Origins("media", media[0].Id).Any(x => x.Origin == "inherited"), "tag provenance retained");
            return new { workId = imported.WorkId, taggedMediaIds = media.Take(2).Select(m => m.Id), tagId = bulkId, mergedInto = target, affected, final = catalog.Detail(imported.WorkId) };
        });

        await Test("I01-I02-I03-I05-identity", async s =>
        {
            var importer = new Importer(s); var catalog = new Catalog(s); var identity = new Identity(s);
            var a = await Game(s, importer, "same-title-A", "build A"); var b = await Game(s, importer, "same-title-B", "build B"); var demo = await Game(s, importer, "same-title-C", "demo C");
            foreach (var item in new[] { a, b, demo }) catalog.EditWork(item.WorkId, "シリーズ 2", "game", "same title, separate bytes");
            Check(catalog.Search(new()).Total == 3, "equal title does not merge");
            var aRelease = catalog.Detail(a.WorkId).Releases.Single(); var bRelease = catalog.Detail(b.WorkId).Releases.Single(); var demoRelease = catalog.Detail(demo.WorkId).Releases.Single();
            identity.EditRelease(aRelease.Id, "1.04", "Windows", "ja", "product", "base");
            identity.EditRelease(bRelease.Id, "1.04", "Windows", "ja", "product", "base");
            identity.EditRelease(demoRelease.Id, "1.0.4", "Android", "en", "demo", "trial");
            catalog.SetTag("work", [a.WorkId], "版A", "add"); catalog.SetTag("work", [b.WorkId], "版B", "add");
            string separate = identity.DecideDifferent(a.WorkId, demo.WorkId, "利用者がシリーズ/体験版を別作品として確定");
            string merged = identity.Merge(a.WorkId, b.WorkId, "利用者が同一作品の別ビルドとして確定。互換性は未確認");
            var joined = catalog.Detail(b.WorkId);
            Check(joined.Releases.Length == 2 && joined.Artifacts.Length == 2 && joined.Installations.Length == 2, "release/artifact/install identities remain separate");
            Check(joined.Releases.All(r => r.Version == "1.04") && joined.Artifacts.Select(x => x.Sha256).Distinct().Count() == 2, "same version/different bytes both retained");
            ExpectFailure(() => identity.Merge(demo.WorkId, b.WorkId, "must be blocked by inherited different decision"));
            string repeatedPath = catalog.Detail(b.WorkId).Installations.Single(x => x.ReleaseId == aRelease.Id).Root;
            Check((await importer.Import(repeatedPath)).WorkId == b.WorkId, "reimport keeps manual merge");
            Check(identity.History().Single(x => x.Id == merged).Active && identity.History().Single(x => x.Id == separate).Active, "decisions persist");
            identity.Undo(merged);
            Check(catalog.Search(new()).Total == 3 && catalog.Detail(a.WorkId).Releases.Single().Id == aRelease.Id && catalog.Detail(a.WorkId).Work.Tags.SequenceEqual(["版A"]), "undo restores relationships and tags");
            identity.Undo(separate);
            string mergeDemo = identity.Merge(demo.WorkId, b.WorkId, "利用者が同一作品のAndroid体験版と確定");
            Check(catalog.Detail(b.WorkId).Releases.Any(r => r.Platform == "Android" && r.Role == "trial" && r.Version == "1.0.4"), "platform/trial/raw version retained");
            using var c = s.Open(); Check(Convert.ToInt32(Store.Scalar(c, "SELECT COUNT(*) FROM SaveProfile WHERE compatibilityConfirmed=1")) == 0, "merge does not imply save compatibility");
            identity.Undo(mergeDemo);
            return new { workIds = new[] { a.WorkId, b.WorkId, demo.WorkId }, releaseIds = new[] { aRelease.Id, bRelease.Id, demoRelease.Id }, history = identity.History(), final = catalog.Search(new()) };
        });

        await Test("I04-external-conflict", async s =>
        {
            var importer = new Importer(s); var catalog = new Catalog(s); var identity = new Identity(s);
            var a = await Game(s, importer, "external-A", "A"); var b = await Game(s, importer, "external-B", "B"); var trial = await Game(s, importer, "external-trial", "trial");
            identity.SetExternalId(a.WorkId, "Steam", "42", "base", true, "manual verification fixture A");
            identity.SetExternalId(b.WorkId, "Steam", "42", "base", true, "conflicting verification fixture B");
            identity.SetExternalId(trial.WorkId, "Steam", "42", "trial", true, "separate product type");
            var candidates = identity.Candidates();
            Check(candidates.Count(x => x.Conflict) == 1 && candidates.All(x => x.LeftId != trial.WorkId && x.RightId != trial.WorkId), "namespaced product type conflict");
            Check(catalog.Search(new()).Total == 3, "conflict never picks first target");
            identity.DecideDifferent(a.WorkId, b.WorkId, "利用者が別作品として確定");
            await importer.Import(catalog.Detail(a.WorkId).Installations.Single().Root);
            Check(identity.Candidates().Length == 0, "different decision suppresses rescan proposals");
            return new { candidates, history = identity.History() };
        });

        await Test("same-artifact-two-editions-one-missing-install-requires-choice",async s=>
        {
            var importer=new Importer(s);var catalog=new Catalog(s);var saves=new Saves(s);var identity=new Identity(s);string input=Input(s);
            string aRoot=Path.Combine(input,"edition-a"),bRoot=Path.Combine(input,"edition-b"),copy=Path.Combine(input,"new-copy-from-a");
            foreach(string root in new[]{aRoot,bRoot}){Directory.CreateDirectory(Path.Combine(root,"save"));await File.WriteAllTextAsync(Path.Combine(root,"game.exe"),"nonexecuted same immutable payload");await File.WriteAllTextAsync(Path.Combine(root,"data.dat"),"identical immutable data");await File.WriteAllTextAsync(Path.Combine(root,"save","slot.sav"),root==aRoot?"edition-A-progress":"edition-B-progress");}
            var a=await importer.Import(aRoot);var b=await importer.Import(bRoot);var ai=catalog.Detail(a.WorkId).Installations.Single();var bi=catalog.Detail(b.WorkId).Installations.Single();
            identity.EditRelease(ai.ReleaseId,"1.0","Windows","ja","edition A","base");identity.EditRelease(bi.ReleaseId,"1.0","Windows","ja","edition B","base");
            await saves.Configure(ai.Id,["save"],true,"explicit edition A save");await saves.Configure(bi.Id,["save"],true,"explicit edition B save");var bProfile=saves.Profiles(bi.Id).Single();string generation=await saves.Backup(bProfile.Id);
            identity.Merge(b.WorkId,a.WorkId,"same work; editions and saves stay distinct");await File.WriteAllTextAsync(Path.Combine(bRoot,"save","slot.sav"),"edition-A-progress");await importer.Import(bRoot);
            string retained=bRoot+"-retained";Directory.Move(bRoot,retained);Directory.CreateDirectory(Path.Combine(copy,"save"));foreach(string file in Directory.EnumerateFiles(aRoot,"*",SearchOption.AllDirectories))File.Copy(file,Path.Combine(copy,Path.GetRelativePath(aRoot,file)));
            bool wrongExisting=false;try{await importer.Import(aRoot,preferredWorkId:a.WorkId,preferredReleaseId:bi.ReleaseId);}catch(InvalidOperationException){wrongExisting=true;}Check(wrongExisting&&catalog.Detail(a.WorkId).Installations.Single(i=>i.Id==ai.Id).ReleaseId==ai.ReleaseId,"existing root rejects explicit other release without silently ignoring it");
            ReleaseRow[] choices=[];try{await importer.Import(copy,preferredWorkId:a.WorkId);throw new Exception("ambiguous release was reused");}catch(ReleaseAssociationRequiredException e){choices=e.Choices;}
            Check(choices.Select(r=>r.Id).ToHashSet().SetEquals([ai.ReleaseId,bi.ReleaseId]),"all release choices exposed before missing-install reuse");
            Check(catalog.Detail(a.WorkId).Installations.Single(i=>i.Id==bi.Id).Root==bRoot&&await File.ReadAllTextAsync(Path.Combine(copy,"save","slot.sav"))=="edition-A-progress","ambiguous copy cannot move edition B install or alter save");
            await importer.Import(copy,preferredWorkId:a.WorkId,preferredReleaseId:ai.ReleaseId);var added=catalog.Detail(a.WorkId).Installations.Single(i=>i.Root==copy);
            Check(added.Id!=bi.Id&&added.ReleaseId==ai.ReleaseId&&catalog.Detail(a.WorkId).Installations.Single(i=>i.Id==bi.Id).Root==bRoot,"explicit A choice creates A install and preserves B identity");
            await saves.Configure(added.Id,["save"],true,"explicit new A installation");var newProfile=saves.Profiles(added.Id).Single();
            bool blocked=false;try{await saves.Restore(generation,newProfile.Id);}catch(InvalidOperationException){blocked=true;}catch(InvalidDataException){blocked=true;}
            Check(blocked&&await File.ReadAllTextAsync(Path.Combine(copy,"save","slot.sav"))=="edition-A-progress","edition B generation cannot restore to newly confirmed A profile without compatibility");
            Check(await File.ReadAllTextAsync(Path.Combine(retained,"save","slot.sav"))=="edition-A-progress","retained source B copy remains untouched");
            return new{choices,generation,initialA=ai,initialB=bi,added,profiles=catalog.Detail(a.WorkId).Installations.SelectMany(i=>saves.Profiles(i.Id)).ToArray(),detail=catalog.Detail(a.WorkId)};
        });

        await Test("explicit-folder-binding-trailing-path-save-change-keeps-install-id",async s=>
        {
            string original=Path.Combine(Input(s),"original"),copy=Path.Combine(Input(s),"bound-copy");Directory.CreateDirectory(original);Directory.CreateDirectory(copy);
            await File.WriteAllTextAsync(Path.Combine(original,"game.exe"),"nonexecuted same payload");await File.WriteAllTextAsync(Path.Combine(original,"save.dat"),"save-v1");
            foreach(string file in Directory.EnumerateFiles(original))File.Copy(file,Path.Combine(copy,Path.GetFileName(file)));
            var importer=new Importer(s);var imported=await importer.Import(original);var catalog=new Catalog(s);var release=catalog.Detail(imported.WorkId).Releases.Single();
            string bound=await new InstallationSafety(s).Bind(release.Id,imported.ArtifactId,copy,"explicitly confirmed copy installation");var saves=new Saves(s);await saves.Configure(bound,["save.dat"],true,"confirmed mutable save file");string profile=saves.Profiles(bound).Single().Id;
            await importer.Import(copy+Path.DirectorySeparatorChar,preferredWorkId:imported.WorkId,preferredReleaseId:release.Id);
            Check(catalog.Detail(imported.WorkId).Installations.Count(i=>string.Equals(Path.TrimEndingDirectorySeparator(i.Root),copy,StringComparison.OrdinalIgnoreCase))==1&&catalog.Detail(imported.WorkId).Installations.Single(i=>i.Root==copy).Id==bound,"trailing separator does not duplicate physical installation");
            await File.WriteAllTextAsync(Path.Combine(copy,"save.dat"),"save-v2 mutated after explicit binding");var repeated=await importer.Import(copy);
            Check(repeated.WorkId==imported.WorkId&&catalog.Detail(imported.WorkId).Installations.Single(i=>i.Root==copy).Id==bound&&saves.Profiles(bound).Single().Id==profile,"explicit folder binding proves native continuation after mutable save changes");
            return new{bound,profile,detail=catalog.Detail(imported.WorkId)};
        });

        await Test("video-split-merge-undo", async s =>
        {
            var importer = new Importer(s); var catalog = new Catalog(s); var identity = new Identity(s);
            var imported = await importer.Import(fixture); var original = catalog.Detail(imported.WorkId); var ids = original.Media.Select(m => m.Id).Order().ToArray();
            catalog.SetTag("work", [imported.WorkId], "全体", "add"); catalog.SetTag("media", [original.Media[0].Id], "固有", "add");
            string split = identity.SplitVideos(imported.WorkId, original.Media.Take(3).Select(m => m.Id).ToArray(), "選んだ3本");
            Check(catalog.Detail(split).Media.Length == 3 && catalog.Detail(imported.WorkId).Media.Length == 7, "explicit split membership");
            Check(catalog.Detail(split).Artifacts.Single().Id == imported.ArtifactId && catalog.Detail(split).Media[0].Tags.Contains("固有"), "split retains source and manual tags");
            bool needsChoice=false;try{await importer.Import(fixture);}catch(ImportAssociationRequiredException e){needsChoice=e.Choices.Select(x=>x.Id).ToHashSet().SetEquals([imported.WorkId,split]);}Check(needsChoice,"shared artifact requires explicit parent choice without changing prior split");await importer.Import(fixture,preferredWorkId:imported.WorkId);await importer.Expand(imported.ArtifactId);
            using var c = s.Open(); Check(Convert.ToInt32(Store.Scalar(c, "SELECT COUNT(*) FROM MediaItem")) == 10 && Convert.ToInt32(Store.Scalar(c, "SELECT COUNT(*) FROM MediaSource")) == 10, "split reimport does not duplicate children");
            string merge = identity.Merge(split, imported.WorkId, "利用者が動画集をまとめる");
            Check(ids.SequenceEqual(catalog.Detail(imported.WorkId).Media.Select(m => m.Id).Order()), "merge keeps every Media UUID");
            identity.Undo(merge); Check(catalog.Detail(split).Media.Length == 3 && catalog.Detail(imported.WorkId).Media.Length == 7, "undo split collection merge");
            return new { originalWorkId = imported.WorkId, splitWorkId = split, ids, detail = catalog.Detail(split) };
        });

        await Test("T01-folder-save-and-move", async s =>
        {
            var importer = new Importer(s); var catalog = new Catalog(s);
            var first = await Game(s, importer, "game-original", "test body"); var initial = catalog.Detail(first.WorkId); var install = initial.Installations.Single();
            using (var c = s.Open()) Store.Exec(c, "UPDATE Installation SET executable=$exe WHERE id=$id", null, ("$exe", Path.Combine(install.Root, "game.exe")), ("$id", install.Id));
            catalog.SetTag("work", [first.WorkId], "手動", "add");
            using (var c = s.Open()) Store.Exec(c,"INSERT INTO SaveProfile VALUES($id,$r,$i,'[\"save.dat\"]',1)",null,("$id",Store.Id()),("$r",install.ReleaseId),("$i",install.Id));
            await File.WriteAllTextAsync(Path.Combine(install.Root, "save.dat"), "modified save generation 2");
            var changed = await importer.Import(install.Root); Check(changed.WorkId == first.WorkId && catalog.Detail(first.WorkId).Installations.Single().Id == install.Id, "save mutation keeps identity");
            string moved = install.Root + "-moved"; Directory.Move(install.Root, moved);
            var next = await importer.Import(moved); var detail = catalog.Detail(next.WorkId);
            Check(next.WorkId == first.WorkId && detail.Work.Tags.Contains("手動"), "folder move keeps Work and tags");
            Check(detail.Installations.Single().Id == install.Id && detail.Installations.Single().Root == moved && detail.Installations.Single().Executable == Path.Combine(moved, "game.exe"), "folder move repairs installation without reissuing ID");
            return new { first.WorkId, install.Id, detail };
        });

        await Test("V03-T01-alternate-and-repair", async s =>
        {
            var importer = new Importer(s); var catalog = new Catalog(s); string input = Input(s);
            string firstPath = Path.Combine(input, "original.zip"), nextPath = Path.Combine(input, "renamed.zip"); File.Copy(fixture, firstPath); File.Copy(fixture, nextPath);
            var first = await importer.Import(firstPath); var initial = catalog.Detail(first.WorkId); catalog.SetTag("media", [initial.Media[0].Id], "手動", "add");
            var next = await importer.Import(nextPath); Check(first.WorkId == next.WorkId && first.ArtifactId == next.ArtifactId, "archive rename adds location only");
            await File.WriteAllTextAsync(firstPath, "corrupt test copy");
            using (var c = s.Open()) Store.Exec(c, "UPDATE FileLocation SET verifiedUtc=$now WHERE path=$p", null, ("$p", firstPath), ("$now", Store.Now()));
            string expanded = await importer.Expand(first.ArtifactId); var existing = await Files.Inventory(expanded); File.Delete(Path.Combine(expanded, "01.mp4"));
            await importer.Expand(first.ArtifactId); await Files.Verify(expanded, existing);
            Check(catalog.Detail(first.WorkId).Media[0].Id == initial.Media[0].Id && catalog.Detail(first.WorkId).Media[0].Tags.Contains("手動"), "missing-file repair preserves identity/tags");
            Check(await Files.Hash(nextPath) == await Files.Hash(fixture), "valid archive source remains intact");
            return new { first.WorkId, first.ArtifactId, locations = catalog.Detail(first.WorkId).Artifacts.Single().Locations, files = existing };
        });

        await Test("V04-distinct-relative-paths", async s =>
        {
            string zip = Path.Combine(Input(s), "nested.zip");
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
            {
                archive.CreateEntryFromFile(Path.Combine(clips, "01.mp4"), "A/movie.mp4"); archive.CreateEntryFromFile(Path.Combine(clips, "02.mp4"), "B/movie.mp4"); archive.CreateEntryFromFile(Path.Combine(clips, "01.srt"), "A/movie.srt");
            }
            var importer = new Importer(s); var imported = await importer.Import(zip); var catalog = new Catalog(s); await importer.Expand(imported.ArtifactId); var detail = catalog.Detail(imported.WorkId);
            Check(detail.Media.Length == 2 && detail.Media.Select(m => m.RelativePath).Distinct().Count() == 2 && detail.Media.Select(m => m.Sha256).Distinct().Count() == 2, "same filename/different directory remains distinct");
            Check(File.Exists(Path.Combine(Path.GetDirectoryName(detail.Media[0].Path!)!, "movie.srt")), "subtitle adjacency retained");
            return detail;
        });

        await Test("V05-manual-classification", async s =>
        {
            var importer = new Importer(s); string input = Path.Combine(Input(s), "mixed"); Directory.CreateDirectory(input);
            File.Copy(Path.Combine(clips, "01.mp4"), Path.Combine(input, "movie.mp4")); await File.WriteAllTextAsync(Path.Combine(input, "viewer.exe"), "nonexecuted EXE classification fixture");
            var first = await importer.Import(input); var catalog = new Catalog(s);
            Check(first.Kind == "mixed" && catalog.Detail(first.WorkId).Media.Length == 0, "mixed content does not auto-create standalone media");
            await importer.Classify(first.WorkId, "video"); string mediaId = catalog.Detail(first.WorkId).Media.Single().Id;
            await importer.Classify(first.WorkId, "game"); await importer.Import(input);
            Check(catalog.Detail(first.WorkId).Work.Kind == "game" && catalog.Detail(first.WorkId).Media.Single().Id == mediaId, "manual game correction retains existing child UUID");
            return catalog.Detail(first.WorkId);
        });
        Console.WriteLine("Evidence: " + Path.Combine(root, "results.json"));
        if (failures > 0) throw new Exception($"{failures} organization tests failed; evidence retained.");
    }

    static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    static void ExpectFailure(Action action) { bool failed = false; try { action(); } catch { failed = true; } Check(failed, "operation should fail"); }
}
