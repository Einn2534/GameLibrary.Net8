using Library.Core;
using System.Text.Json;

internal static class BrowseSuite
{
    public static async Task Run(string parent)
    {
        string allowed=Path.GetFullPath("artifacts")+Path.DirectorySeparatorChar;parent=Path.GetFullPath(parent);if(!parent.StartsWith(allowed,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Browse tests require isolated artifacts root.");
        string root=Path.Combine(parent,"run-"+DateTime.UtcNow.ToString("yyyyMMdd-HHmmss")+"-"+Store.Id()[..8]);Directory.CreateDirectory(root);var results=new List<object>();int failures=0;
        async Task Test(string name,Func<Store,string,Task<object>> body)
        {
            string path=Path.Combine(root,name);Directory.CreateDirectory(path);var store=new Store(Path.Combine(path,"db"));var s=store.GetSettings();s.SevenZip=@"C:\Users\einn\scoop\apps\7zip\current\7z.exe";store.SaveSettings(s);
            try{object evidence=await body(store,path);using var c=store.Open();Check((string?)Store.Scalar(c,"PRAGMA integrity_check")=="ok"&&Store.Read(c,"PRAGMA foreign_key_check",r=>r.GetValue(0)).Count==0,"DB integrity/FK");results.Add(new{name,passed=true,evidence});Console.WriteLine("PASS "+name);}catch(Exception e){failures++;results.Add(new{name,passed=false,error=e.ToString()});Console.WriteLine("FAIL "+name+": "+e.Message);}
            await File.WriteAllTextAsync(Path.Combine(root,"results.json"),JsonSerializer.Serialize(results,new JsonSerializerOptions{WriteIndented=true}));
        }
        string Input(string path){string dest=Path.Combine(path,"ten-videos.zip");File.Copy(Path.GetFullPath("artifacts/fixtures/ten-videos.zip"),dest);return dest;}
        await Test("work-pages-retain-totals-sort-and-canonical-tag-exclusions",async(store,path)=>
        {
            var catalog=new Catalog(store);var tags=new Tags(store);var ids=new List<string>();
            for(int i=0;i<12;i++)
            {
                string input=Path.Combine(path,$"clip-{i:D2}.mp4");await File.WriteAllTextAsync(input,"nonplayed unique pagination fixture "+i);
                var imported=await new Importer(store).Import(input);ids.Add(imported.WorkId);catalog.EditWork(imported.WorkId,$"page {i:D2}","video","page query");
                using var c=store.Open();Store.Exec(c,"UPDATE Work SET createdUtc=$added,updatedUtc=$updated WHERE id=$id",null,("$id",imported.WorkId),("$added",$"2026-01-{i+1:D2}T00:00:00Z"),("$updated",$"2026-02-{12-i:D2}T00:00:00Z"));
                tags.SetAutomatic("work",imported.WorkId,"fixture",["source tag"]);catalog.SetTag("work",[imported.WorkId],i%2==0?"first":"second","add");
                if(i%3==0)catalog.SetTag("work",[imported.WorkId],"source tag","exclude");
            }
            var dictionary=catalog.TagDictionary();tags.Merge(dictionary.Single(t=>t.Name=="second").Id,dictionary.Single(t=>t.Name=="first").Id);tags.Rename(dictionary.Single(t=>t.Name=="first").Id,"canonical name");
            foreach(string sort in new[]{"title","added","updated"})
            {
                string[] expected=sort=="added"?ids.AsEnumerable().Reverse().ToArray():ids.ToArray();var actual=new List<string>();
                for(int page=0;page<4;page++)
                {
                    var result=catalog.Search(new(Text:"page query",Sort:sort,Page:page,PageSize:4,Tags:["second"]));Check(result.Total==12&&result.Items.Length==(page<3?4:0),"out-of-range pages retain complete match total");actual.AddRange(result.Items.Select(w=>w.Id));
                    foreach(var work in result.Items)Check(work.Tags.SequenceEqual(catalog.Detail(work.Id).Work.Tags),"batched page tags agree with fixed-ID detail after canonical merge and exclusions");
                }
                Check(actual.SequenceEqual(expected),"stable ordering without skipped or duplicate pages: "+sort);
            }
            var filtered=catalog.Search(new(Tags:["first"],ExcludeTags:["source tag"],PageSize:4));Check(filtered.Total==4&&filtered.Items.Select(w=>w.Id).ToHashSet().SetEquals(ids.Where((_,index)=>index%3==0)),"source exclusion remains per work after tag merge");
            var empty=catalog.Search(new(Text:"no such query",Page:3));Check(empty.Total==0&&empty.Items.Length==0,"zero matches still return a total row safely");return new{ids,filtered,empty};
        });
        await Test("work-and-media-tag-filters-after-merge", async (store, path) =>
        {
            string folder = Path.Combine(path, "collection");
            Directory.CreateDirectory(folder);
            await File.WriteAllTextAsync(Path.Combine(folder, "first.mp4"), "first test clip");
            await File.WriteAllTextAsync(Path.Combine(folder, "second.mp4"), "second test clip");
            string singlePath = Path.Combine(path, "standalone.mp4");
            await File.WriteAllTextAsync(singlePath, "standalone test clip");

            var importer = new Importer(store);
            string collection = (await importer.Import(folder)).WorkId;
            string standalone = (await importer.Import(singlePath)).WorkId;
            var catalog = new Catalog(store);
            var children = catalog.Detail(collection).Media;
            string inherited = children[0].Id, excluded = children[1].Id;
            string singleClip = catalog.Detail(standalone).Media.Single().Id;

            var tags = new Tags(store);
            tags.SetAutomatic("work", collection, "fixture", ["Former"]);
            catalog.SetTag("media", [excluded], "Former", "exclude");
            catalog.SetTag("media", [singleClip], "Featured", "add");
            catalog.SetTag("work", [standalone], "Bonus", "add");
            catalog.SetTag("media", [excluded], "Bonus", "add");
            var dictionary = catalog.TagDictionary();
            string former = dictionary.Single(t => t.Name == "Former").Id;
            tags.AddAlias(former, "Pick");
            tags.Merge(former, dictionary.Single(t => t.Name == "Featured").Id);

            var searches = new List<object>();
            void Expect(SearchRequest query, string[] workIds, string[] mediaIds)
            {
                var works = catalog.Search(query);
                var media = catalog.SearchMedia(query);
                Check(works.Total == workIds.Length && works.Items.Select(w => w.Id).ToHashSet().SetEquals(workIds),
                    "work tag matches: " + JsonSerializer.Serialize(query));
                Check(media.Total == mediaIds.Length && media.Items.Select(m => m.Id).ToHashSet().SetEquals(mediaIds),
                    "media tag matches: " + JsonSerializer.Serialize(query));
                searches.Add(new { query, workIds, mediaIds });
            }
            foreach (string name in new[] { "Featured", "Former", "  ｐｉｃｋ  " })
                Expect(new(Tags: [name]), [collection], [inherited, singleClip]);
            Expect(new(Tags: ["Pick", "Bonus"]), [], [singleClip]);
            Expect(new(Tags: ["Pick", "Bonus"], TagMode: "or"), [collection, standalone], [inherited, excluded, singleClip]);
            Expect(new(Tags: ["Bonus"], ExcludeTags: ["Pick"]), [standalone], [excluded]);
            return searches;
        });
        await Test("parent-child-path-counts-short-literal-and-matching-targets",async(store,path)=>
        {
            string folder=Path.Combine(path,"input");foreach(var(name,source) in new[]{("hidden-clips/one.mp4","01.mp4"),("hidden-clips/two.mp4","02.mp4"),("%_/three.mp4","03.mp4")}){string target=Path.Combine(folder,name);Directory.CreateDirectory(Path.GetDirectoryName(target)!);File.Copy(Path.GetFullPath("artifacts/fixtures/ten-videos/"+source),target);}
            var imported=await new Importer(store).Import(folder);var catalog=new Catalog(store);catalog.EditWork(imported.WorkId,"only-parent-query","video","saved description");
            foreach(var(text,expected) in new[]{("hidden-clips",2),("hi",2),("%_",1),("only-parent-query",0),("in",0)})
            {
                var result=catalog.Search(new(Text:text));var matched=catalog.MatchingMediaIds(imported.WorkId,text);Check(result.Total==1&&result.Items.Single().MatchCount==expected&&matched.Length==expected,"parent count and exact child target agree for "+text);
                if(expected>0)Check(matched.Order().SequenceEqual(catalog.SearchMedia(new(Text:text),imported.WorkId).Items.Select(m=>m.Id).Order()),"opening matches returns exact media IDs once");
            }
            Check(catalog.Search(new()).Items.Single().MatchCount==0&&catalog.MatchingMediaIds(imported.WorkId,"").Length==0,"no search does not manufacture child matches");return new{imported,queries=new[]{"hidden-clips","hi","%_","only-parent-query","in"}.Select(text=>new{text,result=catalog.Search(new(Text:text)),ids=catalog.MatchingMediaIds(imported.WorkId,text)}).ToArray()};
        });
        await Test("folder-preview-is-read-only-and-imports-default-parent",async(store,path)=>
        {
            string folder=Path.Combine(path,"collection");Directory.CreateDirectory(folder);File.Copy(Path.GetFullPath("artifacts/fixtures/ten-videos/01.mp4"),Path.Combine(folder,"one.mp4"));await File.WriteAllTextAsync(Path.Combine(folder,"one.srt"),"copied subtitle fixture");
            var preview=await new ImportPreview(store).Folder(folder);Check(preview.ProposedKind=="video"&&preview.VideoCount==1&&preview.AttachmentCount==1&&preview.Title=="collection","video folder proposes one parent and preserves attachment paths");using(var c=store.Open())Check(Convert.ToInt32(Store.Scalar(c,"SELECT COUNT(*) FROM Work"))==0&&Convert.ToInt32(Store.Scalar(c,"SELECT COUNT(*) FROM Job"))==0,"preview creates no work or job");
            File.Copy(Path.GetFullPath("artifacts/fixtures/ten-videos/02.mp4"),Path.Combine(folder,"two.mp4"));var changed=await new ImportPreview(store).Folder(folder);Check(changed.StructureStamp!=preview.StructureStamp&&changed.VideoCount==2,"added file invalidates earlier structure proposal");var before=await Files.Inventory(folder);var imported=await new Importer(store).Import(folder);Check(new Catalog(store).Search(new()).Total==1&&new Catalog(store).Detail(imported.WorkId).Media.Length==2,"default folder registration creates one collection and two fixed children");await Files.Verify(folder,before);
            await File.WriteAllTextAsync(Path.Combine(folder,"helper.exe"),"nonexecuted fixture helper");var mixed=await new ImportPreview(store).Folder(folder);Check(mixed.ProposedKind=="mixed"&&mixed.ExecutableCount==1,"EXE inside video folder remains reviewable mixed proposal");return new{preview,changed,imported,mixed};
        });
        await Test("global-media-inheritance-and-or-exclusion-alias-pagination",async(store,path)=>
        {
            var result=await new Importer(store).Import(Input(path));var catalog=new Catalog(store);var all=catalog.SearchMedia(new(PageSize:3));Check(all.Total==10&&all.Items.Length==3,"global list paginates fixed ten children");catalog.SetTag("work",[result.WorkId],"親タグ","add");catalog.SetTag("media",[all.Items[0].Id],"個別","add");catalog.SetTag("media",[all.Items[1].Id],"親タグ","exclude");
            var and=catalog.SearchMedia(new(Tags:["親タグ","個別"]));var or=catalog.SearchMedia(new(Tags:["親タグ","個別"],TagMode:"or"));var excluded=catalog.SearchMedia(new(Tags:["親タグ"],ExcludeTags:["個別"]));Check(and.Total==1&&and.Items.Single().Id==all.Items[0].Id&&or.Total==9&&excluded.Total==8,"AND OR child exclusion and explicit negative apply per child");
            string tag=catalog.TagDictionary().Single(t=>t.Name=="個別").Id;new Tags(store).Rename(tag,"個別改名");Check(catalog.SearchMedia(new(Tags:["個別"])).Total==1,"old alias resolves to renamed canonical tag");Check(new Tags(store).Origins("media",all.Items[1].Id).Any(o=>o.Origin=="manual-exclude"),"origins retain child override");return new{all,and,or,excluded,origins=new Tags(store).Origins("media",all.Items[1].Id)};
        });
        await Test("stored-expanded-partial-missing-restored-same-ids",async(store,path)=>
        {
            string input=Input(path);var importer=new Importer(store);var imported=await importer.Import(input);var catalog=new Catalog(store);var presence=new Presence(store);var before=await presence.Refresh(imported.WorkId);Check(before.State=="stored"&&catalog.SearchMedia(new(State:"stored")).Total==10,"archive children stored without extraction");await importer.Expand(imported.ArtifactId);var available=await presence.Refresh(imported.WorkId);Check(available.State=="available"&&available.AvailableMedia==10,"real ten expanded files available");
            var ids=catalog.Detail(imported.WorkId).Media.Select(m=>m.Id).Order().ToArray();var clip=catalog.Detail(imported.WorkId).Media[0];catalog.SetTag("media",[clip.Id],"不足後も保持","add");File.Delete(clip.Path!);var partial=await presence.Refresh(imported.WorkId);Check(partial.State=="partial"&&partial.AvailableMedia==9&&catalog.Search(new(State:"partial")).Total==1,"one missing expanded clip keeps archive source and partial parent");File.Delete(input);var missing=await presence.Refresh(imported.WorkId);Check(catalog.SearchMedia(new(State:"missing")).Total==1&&catalog.SearchMedia(new(State:"available")).Total==9,"missing original does not hide nine playable children");
            File.Copy(Path.GetFullPath("artifacts/fixtures/ten-videos.zip"),input);await importer.Import(input);await importer.Expand(imported.ArtifactId);var restored=await presence.Refresh(imported.WorkId);Check(restored.State=="available"&&catalog.Detail(imported.WorkId).Media.Select(m=>m.Id).Order().SequenceEqual(ids)&&catalog.SearchMedia(new(Tags:["不足後も保持"])).Total==1,"repair reuses fixed IDs and tag");return new{before,available,partial,missing,restored,ids};
        });
        await Test("offline-drive-keeps-records-tags-and-retry-path",async(store,path)=>
        {
            var imported=await new Importer(store).Import(Input(path));var catalog=new Catalog(store);var ids=catalog.Detail(imported.WorkId).Media.Select(m=>m.Id).Order().ToArray();catalog.SetTag("work",[imported.WorkId],"不在ドライブ","add");string? absent=Enumerable.Range('Z'-10,11).Select(ch=>((char)ch)+@":\").Reverse().FirstOrDefault(p=>!new DriveInfo(p).IsReady);if(absent==null)throw new Exception("No actual absent local drive available for read-only test");using(var c=store.Open())Store.Exec(c,"UPDATE FileLocation SET path=$path WHERE artifactId=$a",null,("$a",imported.ArtifactId),("$path",Path.Combine(absent,"GameLibrary-isolated-test", "ten-videos.zip")));
            var observed=await new Presence(store).Refresh(imported.WorkId);Check(observed.State=="offline"&&catalog.Search(new(State:"offline",Tags:["不在ドライブ"])).Total==1&&catalog.SearchMedia(new(State:"offline")).Total==10,"actual unmounted drive recorded offline without deleting library");Check(catalog.Detail(imported.WorkId).Media.Select(m=>m.Id).Order().SequenceEqual(ids)&&observed.Error!=null,"fixed child IDs and reconnect guidance survive");return new{absent,observed,detail=catalog.Detail(imported.WorkId)};
        });
        await Test("path-index-follows-manual-split-and-new-source",async(store,path)=>
        {
            string folder=Path.Combine(path,"nested");Directory.CreateDirectory(Path.Combine(folder,"subfolder"));File.Copy(Path.GetFullPath("artifacts/fixtures/ten-videos/01.mp4"),Path.Combine(folder,"subfolder","same.mp4"));var importer=new Importer(store);var imported=await importer.Import(folder);var catalog=new Catalog(store);var found=catalog.SearchMedia(new(Text:"subfolder"));Check(found.Total==1,"trigram internal path search matches nested path");string id=found.Items[0].Id;string split=new Identity(store).SplitVideos(imported.WorkId,[id],"手動分割");File.Copy(Path.GetFullPath("artifacts/fixtures/ten-videos/02.mp4"),Path.Combine(folder,"subfolder","added.mp4"));await importer.Import(folder);var again=catalog.SearchMedia(new(Text:"subfolder"));Check(again.Total==2&&again.Items.Single(m=>m.Id==id).WorkId==split,"new source indexes existing split child once");return new{found,again,split};
        });
        await Test("v07-same-name-different-content-and-real-reencode-retained",async(store,path)=>
        {
            var importer=new Importer(store);var inputs=new List<string>();foreach(string name in new[]{"original","different","reencoded","copy"}){string dir=Path.Combine(path,name);Directory.CreateDirectory(dir);inputs.Add(Path.Combine(dir,"same.mp4"));}
            File.Copy(Path.GetFullPath("artifacts/fixtures/ten-videos/01.mp4"),inputs[0]);File.Copy(Path.GetFullPath("artifacts/fixtures/ten-videos/02.mp4"),inputs[1]);File.Copy(inputs[0],inputs[3]);await Files.Run(@"C:\Program Files\ImageMagick-7.1.1-Q16-HDRI\ffmpeg.exe",["-nostdin","-i",inputs[0],"-vf","scale=160:90","-c:v","mpeg4","-q:v","8",inputs[2]]);
            var imports=new List<ImportResult>();foreach(string input in inputs)imports.Add(await importer.Import(input));var catalog=new Catalog(store);Check(imports.Take(3).Select(i=>i.ArtifactId).Distinct().Count()==3&&imports[3].ArtifactId==imports[0].ArtifactId,"only exact bytes reuse artifact; name/same footage never removes different encoding");Check(catalog.SearchMedia(new()).Total==3&&inputs.All(File.Exists),"three necessary media and all original inputs retained");return new{imports,detail=catalog.SearchMedia(new()),proofs=await Task.WhenAll(inputs.Select(async p=>new{path=p,bytes=new FileInfo(p).Length,sha256=await Files.Hash(p)})),reencodeCommand="ffmpeg -nostdin -i original/same.mp4 -vf scale=160:90 -c:v mpeg4 -q:v 8 reencoded/same.mp4"};
        });
        await Test("missing-game-payload-and-added-DLL-not-available-mutable-save-excluded",async(store,path)=>
        {
            string input=Path.Combine(path,"game");Directory.CreateDirectory(input);await File.WriteAllTextAsync(Path.Combine(input,"game.exe"),"nonexecuted fixture executable");await File.WriteAllTextAsync(Path.Combine(input,"data.dat"),"registered data");var importer=new Importer(store);var imported=await importer.Import(input);var catalog=new Catalog(store);var installation=catalog.Detail(imported.WorkId).Installations.Single();await new InstallationSafety(store).ChooseExecutable(installation.Id,Path.Combine(input,"game.exe"));catalog.SetTag("work",[imported.WorkId],"本体不足でも保持","add");var before=await new Presence(store).Refresh(imported.WorkId);Check(before.State=="available","registered game payload present");File.Delete(Path.Combine(input,"game.exe"));var missing=await new Presence(store).Refresh(imported.WorkId);Check(missing.State=="missing"&&missing.Error!=null&&catalog.Search(new(State:"available")).Total==0,"root presence never substitutes for missing executable");await File.WriteAllTextAsync(Path.Combine(input,"game.exe"),"nonexecuted fixture executable");await File.WriteAllTextAsync(Path.Combine(input,"unexpected.dll"),"added DLL");var changed=await new Presence(store).Refresh(imported.WorkId);Check(changed.State=="changed","unknown additional DLL not marked available");File.Delete(Path.Combine(input,"unexpected.dll"));Directory.CreateDirectory(Path.Combine(input,"save"));await File.WriteAllTextAsync(Path.Combine(input,"save","slot.sav"),"mutable actual file");await new Saves(store).Configure(installation.Id,["save"],true,"explicit fixture confirms save");var saved=await new Presence(store).Refresh(imported.WorkId);Check(saved.State=="available"&&catalog.Search(new(Tags:["本体不足でも保持"])).Total==1,"configured mutable save does not invalidate immutable availability or tag");return new{before,missing,changed,saved,installation};
        });
        await Test("app-backup-clears-stale-presence-on-separate-root",async(store,path)=>
        {
            var imported=await new Importer(store).Import(Input(path));await new Presence(store).Refresh(imported.WorkId);string package=await new AppBackup(store).Create(Path.Combine(path,"backups"));string restored=await new AppBackup(store).Restore(package,Path.Combine(path,"restored"));var restoredStore=new Store(restored);Check(new Catalog(restoredStore).Presence(imported.WorkId)==null,"rebase invalidates path observations instead of showing old root as verified");Check(new Catalog(restoredStore).SearchMedia(new()).Total==10,"restored path search and child IDs retained");return new{package,restored,observed=await new Presence(restoredStore).Refresh(imported.WorkId)};
        });
        Console.WriteLine("Evidence: "+Path.Combine(root,"results.json"));if(failures>0)throw new Exception(failures+" browse tests failed.");
    }
    static void Check(bool value,string reason){if(!value)throw new Exception(reason);}
}
