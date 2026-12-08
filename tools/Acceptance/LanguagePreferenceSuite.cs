using Library.Core;
using System.Reflection;
using System.Text.Json;

internal static class LanguagePreferenceSuite
{
    public static async Task Run(string parent)
    {
        parent=Path.GetFullPath(parent);if(!parent.StartsWith(Path.GetFullPath("artifacts")+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Owned artifacts required.");
        string root=Path.Combine(parent,"run-"+DateTime.UtcNow.ToString("yyyyMMdd-HHmmss")+"-"+Store.Id()[..8]);Directory.CreateDirectory(root);
        var method=typeof(KimochiDownloads).GetMethod("PreferredUrl",BindingFlags.Static|BindingFlags.NonPublic)!;
        var results=new List<object>();int failures=0;
        string? Select(ArticleDownloadLink[] links,string channel)=>(string?)method.Invoke(null,[links,channel]);
        void Test(string name,ArticleDownloadLink[] links,string? primary,string? mirror)
        {
            string? actualPrimary=Select(links,"primary"),actualMirror=Select(links,"mirror");bool passed=actualPrimary==primary&&actualMirror==mirror;if(!passed)failures++;
            results.Add(new{name,passed,actualPrimary,actualMirror,expectedPrimary=primary,expectedMirror=mirror});Console.WriteLine((passed?"PASS ":"FAIL ")+name);
        }
        ArticleDownloadLink Link(string language,string channel,string id,string platform="unspecified")=>new(channel,platform,"https://example.org/"+id,language+" — "+(channel=="primary"?"Google Drive":"Workupload"));
        const string html="<section id='downloads'><h2>Download</h2><span>folder_zip</span><span>ENG</span><a href='/download/en-drive'>Google Drive</a><a href='/download/en-media'>MediaFire</a><a href='/download/en-work'>Workupload</a><span>folder_zip</span><span>JP</span><a href='/download/jp-drive'>Google Drive</a><a href='/download/jp-work'>Workupload</a></section>";
        var parsed=KimochiDownloads.ParseLinks(html,"https://kimochi.info/controlled-article");
        Test("jp-and-eng-group-markup",parsed,"https://kimochi.info/download/jp-drive","https://kimochi.info/download/jp-work");
        Test("source-order-independent",parsed.Reverse().ToArray(),"https://kimochi.info/download/jp-drive","https://kimochi.info/download/jp-work");
        foreach(string label in new[]{"jp","[JP] v1.01","JPN","JA","Japanese","日本語版","日文","日語","JP+ENG"})
            Test("japanese-marker-"+label,[Link("ENG","primary","en"),Link(label,"primary","jp"),Link(label,"mirror","mirror-jp")],"https://example.org/jp","https://example.org/mirror-jp");
        Test("english-only-fallback",[Link("ENG","primary","en"),Link("ENG","mirror","en-mirror")],"https://example.org/en","https://example.org/en-mirror");
        Test("unlabelled-single-link",[Link("","primary","one")],"https://example.org/one",null);
        Test("unlabelled-ambiguity",[Link("","primary","one"),Link("","primary","two")],null,null);
        Test("avoid-english-mirror-for-jp",[Link("JP","primary","jp"),Link("ENG","mirror","en-mirror")],"https://example.org/jp",null);
        Test("jp-mirror-without-jp-primary",[Link("ENG","primary","en"),Link("JP","mirror","jp-mirror")],null,"https://example.org/jp-mirror");
        Test("windows-selected-over-jp-android",[Link("JP Windows","primary","windows","windows"),Link("JP Android","primary","android","android"),Link("ENG","primary","en")],"https://example.org/windows",null);
        Test("multiple-jp-mirrors-remain-unselected",[Link("JP","primary","jp"),Link("JP","mirror","one"),Link("JP","mirror","two")],"https://example.org/jp",null);
        Test("duplicate-url-not-ambiguity",[Link("JP","primary","jp"),Link("Japanese","primary","jp"),Link("ENG","primary","en")],"https://example.org/jp",null);
        Test("embedded-letters-not-language",[Link("JPG","primary","one"),Link("ProjectJP","primary","two"),Link("Java","primary","three")],null,null);
        Test("english-label-japanese-title-not-language",[Link("ENG ゲーム名","primary","one"),Link("ENG","primary","two")],null,null);
        Test("empty-candidates",[],null,null);
        const string pcHtml="<section id='downloads'><span>folder_zip</span><span>PC</span><a href='/download/pc-drive'>Google Drive</a><a href='/download/pc-work'>Workupload</a><span>folder_zip</span><span>Android</span><a href='/download/android-drive'>Google Drive</a><a href='/download/android-work'>Workupload</a></section>";
        var pcParsed=KimochiDownloads.ParseLinks(pcHtml,"https://kimochi.info/controlled-pc-article");
        Test("dualis-pc-and-android-markup",pcParsed,"https://kimochi.info/download/pc-drive","https://kimochi.info/download/pc-work");
        Test("pc-preference-source-order-independent",pcParsed.Reverse().ToArray(),"https://kimochi.info/download/pc-drive","https://kimochi.info/download/pc-work");
        Test("pc-japanese-preferred-within-platform",[Link("JP Android","primary","ja-mobile","android"),Link("ENG Windows","primary","en-pc","windows"),Link("JP PC","primary","ja-pc","pc"),Link("JP PC","mirror","ja-pc-mirror","pc"),Link("ENG PC","mirror","en-pc-mirror","pc")],"https://example.org/ja-pc","https://example.org/ja-pc-mirror");
        Test("pc-takes-priority-over-android-only-japanese",[Link("JP Android","primary","ja-mobile","android"),Link("JP Android","mirror","ja-mobile-mirror","android"),Link("ENG PC","primary","en-pc","pc"),Link("ENG PC","mirror","en-pc-mirror","pc")],"https://example.org/en-pc","https://example.org/en-pc-mirror");
        Test("pc-primary-does-not-select-android-mirror",[Link("PC","primary","pc","pc"),Link("Android","mirror","mobile","android")],"https://example.org/pc",null);
        Test("pc-mirror-does-not-select-android-primary",[Link("Android","primary","mobile","android"),Link("PC","mirror","pc","pc")],null,"https://example.org/pc");
        Test("only-android-retains-single-platform-fallback",[Link("JP Android","primary","mobile","android"),Link("JP Android","mirror","mobile-mirror","android")],"https://example.org/mobile","https://example.org/mobile-mirror");
        Test("multiple-pc-versions-remain-unselected",[Link("JP PC v1","primary","v1","pc"),Link("JP PC v2","primary","v2","pc"),Link("JP Android","primary","mobile","android")],null,null);
        Test("windows-over-mac-and-linux",[Link("JP Linux","primary","linux","linux"),Link("JP Mac","primary","mac","mac"),Link("JP Windows","primary","windows","Windows")],"https://example.org/windows",null);
        var jpPcParsed=KimochiDownloads.ParseLinks(pcHtml.Replace("<span>PC</span>","<span>JP PC v1.2</span>"),"https://kimochi.info/controlled-jp-pc");
        Test("pc-marker-after-language-is-parsed",jpPcParsed,"https://kimochi.info/download/pc-drive","https://kimochi.info/download/pc-work");
        if(jpPcParsed.Where(l=>l.Label.StartsWith("JP PC",StringComparison.Ordinal)).Any(l=>l.Platform!="pc"))throw new InvalidDataException("PC platform marker not parsed");
        var store=new Store(Path.Combine(root,"db"));var pipeline=new DownloadPipeline(store);
        string batch=await pipeline.Create("https://kimochi.info/",new(2026,10,8),new(2026,10,8));
        var cached=typeof(DownloadPipeline).GetMethod("PreferCachedLinks",BindingFlags.Instance|BindingFlags.NonPublic)!;
        async Task CachedTest(string name,string? selected,bool manual,bool resolved,bool obsolete)
        {
            string id=Store.Id();using(var c=store.Open())
            {
                Store.Exec(c,"INSERT INTO DownloadEntry(id,batchId,articleUrl,title,primaryUrl,primaryManual,primaryResolved,state,createdUtc,updatedUtc) VALUES($id,$batch,$article,'Controlled fixture',$selected,$manual,$resolved,'needs-review',$now,$now)",null,("$id",id),("$batch",batch),("$article","https://kimochi.info/fixture-"+id),("$selected",selected),("$manual",manual?1:0),("$resolved",resolved?"https://example.org/existing":null),("$now",Store.Now()));
                foreach(var link in parsed)Store.Exec(c,"INSERT INTO DownloadLink VALUES($id,$entry,$channel,$platform,$url,$label,$current)",null,("$id",Store.Id()),("$entry",id),("$channel",link.Channel),("$platform",link.Platform),("$url",link.Url),("$label",link.Label),("$current",obsolete&&link.Label.StartsWith("JP")?0:1));
                Store.Exec(c,"INSERT INTO DownloadStage VALUES($id,2,'complete',NULL,$now);INSERT INTO DownloadStage VALUES($id,3,'needs-review','link missing',$now);INSERT INTO DownloadStage VALUES($id,4,'needs-review','unresolved',$now)",null,("$id",id),("$now",Store.Now()));
            }
            var before=pipeline.Stages(id);var row=await (Task<DownloadEntryRow>)cached.Invoke(pipeline,[pipeline.GetEntry(id),CancellationToken.None])!;
            string? expected=selected??(manual||resolved?null:obsolete?"https://kimochi.info/download/en-drive":"https://kimochi.info/download/jp-drive");
            bool passed=row.PrimaryUrl==expected&&row.PrimaryManual==manual&&row.PrimaryResolved==(resolved?"https://example.org/existing":null)&&before.SequenceEqual(pipeline.Stages(id))&&row.MirrorUrl==(obsolete?"https://kimochi.info/download/en-media":"https://kimochi.info/download/jp-work");
            if(!passed)failures++;results.Add(new{name,passed});Console.WriteLine((passed?"PASS ":"FAIL ")+name);
        }
        await CachedTest("completed-article-stage-uses-cached-jp",null,false,false,false);
        await CachedTest("manual-english-choice-retained","https://example.org/manual-en",true,false,false);
        await CachedTest("existing-auto-choice-retained","https://example.org/existing",false,false,false);
        await CachedTest("existing-resolution-retained",null,false,true,false);
        await CachedTest("obsolete-jp-candidates-ignored",null,false,false,true);
        {
            string id=Store.Id();using(var c=store.Open())
            {
                Store.Exec(c,"INSERT INTO DownloadEntry(id,batchId,articleUrl,title,state,createdUtc,updatedUtc) VALUES($id,$batch,$article,'Cached PC fixture','needs-review',$now,$now)",null,("$id",id),("$batch",batch),("$article","https://kimochi.info/fixture-pc-"+id),("$now",Store.Now()));
                foreach(var link in pcParsed)Store.Exec(c,"INSERT INTO DownloadLink VALUES($id,$entry,$channel,$platform,$url,$label,1)",null,("$id",Store.Id()),("$entry",id),("$channel",link.Channel),("$platform",link.Platform),("$url",link.Url),("$label",link.Label));
                Store.Exec(c,"INSERT INTO DownloadStage VALUES($id,2,'complete',NULL,$now)",null,("$id",id),("$now",Store.Now()));
            }
            var row=await (Task<DownloadEntryRow>)cached.Invoke(pipeline,[pipeline.GetEntry(id),CancellationToken.None])!;
            bool passed=row.PrimaryUrl=="https://kimochi.info/download/pc-drive"&&row.MirrorUrl=="https://kimochi.info/download/pc-work"&&!row.PrimaryManual&&!row.MirrorManual;
            if(!passed)failures++;results.Add(new{name="cached-completed-article-selects-both-pc-channels",passed});Console.WriteLine((passed?"PASS ":"FAIL ")+"cached-completed-article-selects-both-pc-channels");
        }
        using(var c=store.Open())if(!Equals(Store.Scalar(c,"PRAGMA integrity_check"),"ok")||Store.Read(c,"PRAGMA foreign_key_check",r=>r.GetValue(0)).Count!=0)throw new InvalidDataException("Fixture database integrity failed.");
        await File.WriteAllTextAsync(Path.Combine(root,"results.json"),JsonSerializer.Serialize(new{scope="Synthetic article markup and language preference decisions; no network, archive downloads or live database writes.",results},new JsonSerializerOptions{WriteIndented=true}));
        Console.WriteLine("Evidence: "+root);if(failures>0)throw new Exception(failures+" language preference checks failed.");
    }
}
