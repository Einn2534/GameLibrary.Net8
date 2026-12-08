using Library.Core;
using System.Text.Json;

internal static class OfficialTagSuite
{
    const string Shop="https://www.dlsite.com/maniax/work/=/product_id/RJ01724608.html";
    static void Check(bool value,string message){if(!value)throw new InvalidDataException(message);}
    public static async Task Run(string root)
    {
        root=Path.GetFullPath(root);if(!root.StartsWith(Path.GetFullPath("artifacts")+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new ArgumentException("Owned artifacts required");Directory.CreateDirectory(root);
        var results=new List<object>();int failures=0;
        async Task Test(string name,Func<Task> run){try{await run();results.Add(new{name,passed=true});Console.WriteLine("PASS "+name);}catch(Exception error){failures++;results.Add(new{name,passed=false,error=error.ToString()});Console.WriteLine("FAIL "+name+": "+error.Message);}}
        Store Fixture(string name,out string work)
        {
            var store=new Store(Path.Combine(root,name,Store.Id()));using var c=store.Open();work=Store.Id();Store.Exec(c,"INSERT INTO Work(id,title,kind,description,createdUtc,updatedUtc) VALUES($w,'Preserved title','game','Preserved description',$now,$now);INSERT INTO WorkMetadata(workId,storeUrl) VALUES($w,$url)",null,("$w",work),("$url",Shop),("$now",Store.Now()));return store;
        }
        MetadataDocument Doc(string url,params string[] tags)=>new("official-tags:dlsite",url,"Official title","","",url,null,tags,null,null,url,"owned source response");
        await Test("real-response-parsers",async()=>
        {
            foreach(var pair in new[]{("dlsite",Shop),("aix","https://www.dlsite.com/aix/work/=/product_id/RJ01737679.html"),("itch","https://endlesschance.itch.io/genes-of-glory"),("steam","https://store.steampowered.com/app/620/")})
            {
                var doc=WorkMetadata.ParseOfficialTags(await File.ReadAllTextAsync("artifacts/official-store-tags/pages/"+pair.Item1+".html"),pair.Item2);
                Check(doc.Tags.Length>=5&&doc.Tags.All(t=>!t.Contains("<!--")),"Actual product tags missing or malformed: "+pair.Item1);
                if(pair.Item1=="dlsite")Check(doc.Tags.Contains("アクション")&&doc.Tags.Length==8,"DLsite product rows must exclude navigation and reviews");
                if(pair.Item1=="aix")Check(doc.Tags.Contains("音声あり")&&doc.Tags.Contains("音楽あり"),"Work format attributes missing");
                if(pair.Item1=="itch")Check(doc.Tags.Contains("Role Playing")&&doc.Tags.Contains("Pixel Art")&&!doc.Tags.Contains("Construct"),"itch metadata rows not isolated");
            }
        });
        await Test("legacy-and-unrelated-tags",()=>
        {
            string html="<meta property='og:title' content='Fixture'><link rel='canonical' href='"+Shop+"'><a href='/genre/99'>Navigation</a><table><tr><th>ジャンル</th><td><a>属性 &amp; タグ</a></td></tr><tr><th>作品形式</th><td><a>RPG</a></td></tr></table><a>Recommendation</a>";
            Check(WorkMetadata.ParseOfficialTags(html,Shop).Tags.SequenceEqual(new[]{"属性 & タグ","RPG"}),"Legacy product rows or HTML entities failed");
            foreach(string bad in new[]{html.Replace("RJ01724608.html'","RJ99999999.html'"),"<h1>Access check</h1>"}){bool rejected=false;try{WorkMetadata.ParseOfficialTags(bad,Shop);}catch(Exception e)when(e is InvalidDataException or ArgumentException){rejected=true;}Check(rejected,"Wrong product/challenge page accepted");}
            foreach(string bad in new[]{"http://www.dlsite.com/maniax/work/=/product_id/RJ01724608.html","https://evil.example/game","https://creator.itch.io/","https://127.0.0.1/game","https://store.steampowered.com/app/620garbage/"}){bool rejected=false;try{WorkMetadata.OfficialStoreUrl(bad);}catch(ArgumentException){rejected=true;}Check(rejected,"Invalid product URL accepted");}return Task.CompletedTask;
        });
        await Test("cached-article-automatically-enriches-official-tags",async()=>
        {
            var store=Fixture("automatic",out string work);int requests=0;store.OfficialTagReader=(url,_)=>{requests++;return Task.FromResult(Doc(url,"Official attribute","RPG"));};
            string article="https://kimochi.info/owned-official-tags",source=Store.Id();var doc=new MetadataDocument("kimochi",article,"Article title","Article description",article,Shop,null,["Article tag"],null,null,article,"owned article");
            using(var c=store.Open())Store.Exec(c,"INSERT INTO SourceRecord(id,provider,url,fetchedUtc,raw) VALUES($id,'kimochi',$url,$now,$raw)",null,("$id",source),("$url",article),("$now",Store.Now()),("$raw",JsonSerializer.Serialize(doc)));
            var service=new WorkMetadata(store);await service.ApplyCachedSource(work,source);await service.ApplyCachedSource(work,source);var detail=new Catalog(store).Detail(work);
            Check(requests==1&&detail.Work.Title=="Article title"&&detail.Work.Tags.Order().SequenceEqual(new[]{"Article tag","Official attribute","RPG"}.Order()),"Automatic article enrichment/cache failed");
            using var check=store.Open();Check((string?)Store.Scalar(check,"SELECT provider FROM SourceRecord WHERE id=(SELECT sourceId FROM WorkMetadata WHERE workId=$w)",null,("$w",work))=="kimochi","Official source replaced article/image provenance");
        });
        await Test("manual-priority-idempotence-restart-and-failure",async()=>
        {
            var store=Fixture("priority",out string work);store.OfficialTagReader=(url,_)=>Task.FromResult(Doc(url,"RPG","Old attribute"));var service=new WorkMetadata(store);var catalog=new Catalog(store);new Tags(store).SetAutomatic("work",work,"kimochi:article",["Article tag"]);
            await service.RefreshOfficialTags(work);catalog.SetTag("work",[work],"RPG","exclude");catalog.SetTag("work",[work],"Manual tag","add");store.OfficialTagReader=(url,_)=>Task.FromResult(Doc(url,"RPG","New attribute"));await service.RefreshOfficialTags(work);await service.RefreshOfficialTags(work);
            var before=catalog.Detail(work);Check(before.Work.Title=="Preserved title"&&before.Work.Description=="Preserved description"&&before.Work.Tags.Order().SequenceEqual(new[]{"Article tag","Manual tag","New attribute"}.Order()),"Manual priority/replaced store tags/preserved fields failed");
            string source=service.Get(work).Sources.Single().Id;store.OfficialTagReader=(_,_)=>throw new IOException("Owned unavailable store");var failed=await service.RefreshOfficialTags(work);
            Check(failed.Status=="failed"&&catalog.Detail(work).Work.Tags.SequenceEqual(before.Work.Tags)&&service.Get(work).Sources.Single().Id==source&&service.SourceDocument(source).Tags.Contains("New attribute"),"Failure lost successful data or fixed source ID");
            var restarted=new Store(store.Root);Check(new Catalog(restarted).Detail(work).Work.Tags.SequenceEqual(before.Work.Tags),"Restart lost tags");
            restarted.OfficialTagReader=(url,_)=>Task.FromResult(Doc(url,"RPG","New attribute"));using var c=restarted.Open();string job=(string)Store.Scalar(c,"SELECT id FROM Job WHERE state='failed'")!;await new WorkMetadata(restarted).Retry(job);Check(new WorkMetadata(restarted).Get(work).Sources.Single().Error==null,"Persistent retry failed");
            Check((string?)Store.Scalar(c,"PRAGMA integrity_check")=="ok"&&Store.Read(c,"PRAGMA foreign_key_check",r=>r.GetValue(0)).Count==0,"Integrity failed");
            await new AppBackup(restarted).Create(Path.Combine(root,"priority-backup",Store.Id()));
        });
        await Test("late-results-never-follow-merge-or-link-change",async()=>
        {
            foreach(bool merge in new[]{false,true})
            {
                var store=Fixture("late",out string work);var service=new WorkMetadata(store);store.OfficialTagReader=(url,_)=>Task.FromResult(Doc(url,"Late tag"));
                service.Boundary=phase=>{if(phase!="official-tags-fetched")return;if(merge){using var c=store.Open();string other=Store.Id();Store.Exec(c,"INSERT INTO Work(id,title,kind,createdUtc,updatedUtc) VALUES($w,'Other','game',$now,$now)",null,("$w",other),("$now",Store.Now()));new Identity(store).Merge(work,other,"Owned tag concurrency fixture");}else{using var c=store.Open();Store.Exec(c,"UPDATE WorkMetadata SET storeUrl='https://other.itch.io/game' WHERE workId=$w",null,("$w",work));}};
                try{await service.RefreshOfficialTags(work);}catch(InvalidOperationException){}
                using var check=store.Open();Check(Convert.ToInt32(Store.Scalar(check,"SELECT COUNT(*) FROM TagAssignment WHERE source LIKE 'official-store:%'"))==0,"Late tags applied after ownership changed");Check((string?)Store.Scalar(check,"SELECT state FROM Job")=="needs-review","Changed owner not recorded for review");
            }
        });
        await Test("cancellation-preserves-tags",async()=>
        {
            var store=Fixture("cancel",out string work);store.OfficialTagReader=(url,_)=>Task.FromResult(Doc(url,"Saved tag"));var service=new WorkMetadata(store);await service.RefreshOfficialTags(work);using var ct=new CancellationTokenSource();service.Boundary=phase=>{if(phase=="official-tags-fetched")ct.Cancel();};bool cancelled=false;try{await service.RefreshOfficialTags(work,ct.Token);}catch(OperationCanceledException){cancelled=true;}
            Check(cancelled&&new Catalog(store).Detail(work).Work.Tags.Contains("Saved tag"),"Cancelled result replaced prior tags");
        });
        await File.WriteAllTextAsync(Path.Combine(root,"results.json"),JsonSerializer.Serialize(results,new JsonSerializerOptions{WriteIndented=true}));if(failures>0)throw new Exception(failures+" official tag checks failed");
    }
}
