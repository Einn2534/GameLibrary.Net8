using Library.Core;
using System.Net;
using System.Reflection;
using System.Text.Json;

internal static class MirrorFallbackSuite
{
    public static async Task Run(string parent)
    {
        parent=Path.GetFullPath(parent);if(!parent.StartsWith(Path.GetFullPath("artifacts")+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Owned artifacts required.");
        string root=Path.Combine(parent,"run-"+DateTime.UtcNow.ToString("yyyyMMdd-HHmmss")+"-"+Store.Id()[..8]);Directory.CreateDirectory(root);
        var results=new List<object>();int failures=0;
        async Task Test(string name,Func<Fixture,Task> action)
        {
            try
            {
                var f=await Fixture.Create(Path.Combine(root,name));await action(f);
                using var c=f.Store.Open();Check(Equals(Store.Scalar(c,"PRAGMA integrity_check"),"ok")&&Store.Read(c,"PRAGMA foreign_key_check",r=>r.GetValue(0)).Count==0,"Database integrity");
                results.Add(new{name,passed=true,f.Reads,f.Resolved,f.Received});Console.WriteLine("PASS "+name);
            }
            catch(Exception e){failures++;results.Add(new{name,passed=false,error=e.ToString()});Console.WriteLine("FAIL "+name+": "+e.Message);}
        }
        await Test("same-jp-edition-uses-both-hosts",f=>
        {
            Check(f.Pipeline.MirrorCandidates(f.Id).Select(l=>l.Url).SequenceEqual(new[]{Fixture.One,Fixture.Two}),"JP host list/order");return Task.CompletedTask;
        });
        await Test("article-refresh-retains-every-host-and-selects-first-jp",async f=>
        {
            using(var c=f.Store.Open())Store.Exec(c,"UPDATE DownloadEntry SET mirrorUrl=NULL WHERE id=$id",null,("$id",f.Id));
            await f.Perform(2);Check(f.Entry.MirrorUrl==Fixture.One&&f.Pipeline.MirrorCandidates(f.Id).Length==2&&f.Pipeline.Links(f.Id).Length==4,"Article lost host candidates");
        });
        await Test("cached-multiple-hosts-prepare-without-refetch",async f=>
        {
            using(var c=f.Store.Open())Store.Exec(c,"UPDATE DownloadEntry SET mirrorUrl=NULL WHERE id=$id",null,("$id",f.Id));
            await f.Perform(5);Check(f.Entry.MirrorUrl==Fixture.One&&f.Reads==0,"Stage 5 did not use cached candidates");
        });
        await Test("bot-check-continues-to-next-host",async f=>
        {
            f.Resolve=(url,_)=>url==Fixture.One?Task.FromException<string>(new InvalidDataException("Workuploadの人間確認ページが返されました。ブラウザーでの確認が必要です。")):Task.FromResult(Fixture.TwoFile);
            await f.Pipeline.Run(f.Batch,6,6);Check(f.Resolved.SequenceEqual(new[]{Fixture.One,Fixture.Two})&&f.Entry.MirrorUrl==Fixture.Two&&f.Entry.MirrorResolved==Fixture.TwoFile&&f.Stage(6)=="complete","Resolution fallback");
            Check(f.CandidateEvents()==2,"Host results missing");
        });
        await Test("download-failure-resolves-and-receives-next-host",async f=>
        {
            f.Receive=(id,_,_)=>f.Received.Count==1?Task.FromException<TransferRow>(Http(HttpStatusCode.NotFound)):Task.FromResult(new Downloads(f.Store).Get(id));
            await f.Perform(7);Check(f.Resolved.SequenceEqual(new[]{Fixture.One,Fixture.Two})&&f.Received.Count==2&&f.Received.Distinct().Count()==2&&f.Reads==0,"Cross-host receive or refresh");
            Check(f.Entry.MirrorUrl==Fixture.Two&&f.Stage(6)=="complete"&&new Downloads(f.Store).Get(f.Received[0]).RequestUrl==Fixture.OneFile,"Separate receipts");
            using var c=f.Store.Open();Check(Convert.ToInt32(Store.Scalar(c,"SELECT COUNT(*) FROM DownloadAttempt"))==2,"Failed attempt lost");
        });
        await Test("resume-selected-host-before-earlier-host",async f=>
        {
            using(var c=f.Store.Open())Store.Exec(c,"UPDATE DownloadEntry SET mirrorUrl=$url,mirrorResolved=$resolved WHERE id=$id",null,("$id",f.Id),("$url",Fixture.Two),("$resolved",Fixture.TwoFile));
            await f.Perform(7);Check(f.Resolved.Count==0&&f.Received.Count==1&&f.Entry.MirrorUrl==Fixture.Two,"Selected receipt was not resumed");
        });
        await Test("all-failures-name-each-host",async f=>
        {
            f.Resolve=(url,_)=>Task.FromException<string>(new InvalidDataException(url==Fixture.One?"human check":"file unavailable"));
            var error=await Error(()=>f.Perform(6));Check(error.Message.Contains("Workupload")&&error.Message.Contains("MediaFire")&&error.Message.Contains("human check")&&error.Message.Contains("file unavailable")&&f.CandidateEvents()==2,"Aggregate details");
        });
        await Test("refreshes-article-once-after-all-expired",async f=>
        {
            f.Resolve=(_,_)=>Task.FromException<string>(Http(HttpStatusCode.Gone));await Error(()=>f.Perform(6));
            Check(f.Reads==1&&f.Resolved.Count==4&&f.CandidateEvents()==4,"Refresh must be bounded per stage, not per host");
        });
        await Test("failed-only-run-reaches-next-host",async f=>
        {
            f.Resolve=(url,_)=>url==Fixture.One?Task.FromException<string>(Http(HttpStatusCode.NotFound)):Task.FromResult(Fixture.TwoFile);
            await f.Pipeline.Run(f.Batch,6,6,true);Check(f.Stage(6)=="complete"&&f.Entry.MirrorUrl==Fixture.Two&&f.Reads==0,"Failed-only fallback");
        });
        await Test("cancellation-does-not-advance-host",async f=>
        {
            f.Resolve=(_,_)=>Task.FromException<string>(new OperationCanceledException());var error=await Error(()=>f.Perform(6));Check(error is OperationCanceledException&&f.Resolved.Count==1&&f.Reads==0,"Cancellation swallowed");
        });
        await Test("local-io-error-does-not-advance-host",async f=>
        {
            f.Receive=(_,_,_)=>Task.FromException<TransferRow>(new IOException("Controlled disk error"));var error=await Error(()=>f.Perform(7));Check(error is IOException&&error is not InvalidDataException&&f.Received.Count==1&&f.Resolved.Count==1,"Local failure changed host");
        });
        await Test("manual-choice-uses-one-host",async f=>
        {
            await f.Pipeline.SelectLink(f.Id,"mirror",Fixture.One);f.State(5,"complete");f.Resolve=(_,_)=>Task.FromException<string>(Http(HttpStatusCode.Gone));await Error(()=>f.Perform(6));
            Check(f.Resolved.SequenceEqual(new[]{Fixture.One})&&f.Reads==0&&f.Entry.MirrorManual,"Manual choice overridden");
        });
        await Test("japanese-failure-does-not-switch-to-english",async f=>
        {
            f.Resolve=(_,_)=>Task.FromException<string>(new InvalidDataException("Controlled host failure"));await Error(()=>f.Perform(6));Check(f.Resolved.Count==2&&!f.Resolved.Contains(Fixture.English),"Language changed");
        });
        await Test("windows-mirror-is-preferred-over-android",f=>
        {
            f.Replace([new("mirror","windows",Fixture.One,"JP — Workupload"),new("mirror","android",Fixture.Two,"JP — MediaFire")]);Check(f.Pipeline.MirrorCandidates(f.Id).Select(l=>l.Url).SequenceEqual(new[]{Fixture.One}),"Desktop mirror preference");return Task.CompletedTask;
        });
        await Test("different-versions-stay-unselected",f=>
        {
            f.Replace([new("mirror","pc",Fixture.One,"JP v1 — Workupload"),new("mirror","pc",Fixture.Two,"JP v2 — MediaFire")]);Check(f.Pipeline.MirrorCandidates(f.Id).Length==0,"Version choice collapsed");return Task.CompletedTask;
        });
        await Test("same-host-multiple-files-stay-unselected",f=>
        {
            f.Replace([new("mirror","pc",Fixture.One,"JP — Workupload"),new("mirror","pc",Fixture.Two,"JP — Workupload")]);Check(f.Pipeline.MirrorCandidates(f.Id).Length==0,"Multiple files treated as hosts");return Task.CompletedTask;
        });
        await Test("different-parts-stay-unselected",f=>
        {
            f.Replace([new("mirror","pc",Fixture.One,"JP — Workupload Part 1"),new("mirror","pc",Fixture.Two,"JP — MediaFire Part 2")]);Check(f.Pipeline.MirrorCandidates(f.Id).Length==0,"Parts treated as complete alternatives");return Task.CompletedTask;
        });
        await Test("saved-mirror-is-not-disconnected",async f=>
        {
            string saved=await new Downloads(f.Store).Create(Fixture.OneFile);using(var c=f.Store.Open())Store.Exec(c,"UPDATE DownloadTransfer SET state='complete' WHERE id=$transfer;UPDATE DownloadEntry SET mirrorTransfer=$transfer,mirrorResolved=$url WHERE id=$id",null,("$id",f.Id),("$transfer",saved),("$url",Fixture.OneFile));
            f.Receive=(_,_,_)=>Task.FromException<TransferRow>(new InvalidDataException("Controlled saved-file verification failure"));await Error(()=>f.Perform(7));Check(f.Entry.MirrorTransfer==saved&&f.Entry.MirrorUrl==Fixture.One&&f.Resolved.Count==0&&f.Received.Count==1,"Saved receipt disconnected");
        });
        await Test("saved-mirror-skips-new-resolution",async f=>
        {
            string saved=await new Downloads(f.Store).Create(Fixture.OneFile);using(var c=f.Store.Open())Store.Exec(c,"UPDATE DownloadTransfer SET state='complete' WHERE id=$transfer;UPDATE DownloadEntry SET mirrorTransfer=$transfer,mirrorResolved=$url WHERE id=$id",null,("$id",f.Id),("$transfer",saved),("$url",Fixture.OneFile));
            string? skipped=await f.Perform(6);Check(skipped!=null&&f.Entry.MirrorTransfer==saved&&f.Resolved.Count==0&&f.Received.SequenceEqual(new[]{saved}),"Saved mirror resolved again");
        });
        await Test("workupload-challenge-is-identified",f=>
        {
            var check=typeof(KimochiDownloads).GetMethod("CheckHostPage",BindingFlags.Static|BindingFlags.NonPublic)!;
            try{check.Invoke(null,[new Uri("https://workupload.com/file/example"),"<title>workupload - Are you a human?</title>"]);throw new Exception("Challenge accepted");}
            catch(TargetInvocationException e)when(e.InnerException is HumanVerificationRequiredException error){Check(error.Message.Contains("人間確認")&&error.PageUrl=="https://workupload.com/file/example","Challenge reason missing");}
            check.Invoke(null,[new Uri("https://example.org/file"),"<title>workupload - Are you a human?</title>"]);
            check.Invoke(null,[new Uri("https://workupload.com/file/example"),"<title>workupload - download</title><a id='downloadButton'>Download File</a>"]);return Task.CompletedTask;
        });
        await File.WriteAllTextAsync(Path.Combine(root,"results.json"),JsonSerializer.Serialize(new{scope="Controlled resolver/receiver delegates, real SQLite transitions and article candidate selection. No network, archive receipt, extraction or live data changes.",results},new JsonSerializerOptions{WriteIndented=true}));
        Console.WriteLine("Evidence: "+root);if(failures>0)throw new Exception(failures+" mirror fallback checks failed.");
    }
    static void Check(bool condition,string message){if(!condition)throw new InvalidDataException(message);}
    static HttpRequestException Http(HttpStatusCode status)=>new("Controlled HTTP "+(int)status,null,status);
    static async Task<Exception> Error(Func<Task> action){try{await action();}catch(Exception e){return e;}throw new InvalidDataException("Expected failure");}
    sealed class Fixture
    {
        public const string One="https://kimochi.info/download/work",Two="https://kimochi.info/download/media",English="https://kimochi.info/download/en",OneFile="https://example.org/work.bin",TwoFile="https://example.org/media.bin";
        public required Store Store;public DownloadPipeline Pipeline=null!;public string Batch="",Id=Store.Id();public int Reads;public List<string> Resolved=[],Received=[];
        public DownloadEntryRow Entry=>Pipeline.GetEntry(Id);
        public Func<string,CancellationToken,Task<string>> Resolve=(url,_)=>Task.FromResult(url==One?OneFile:TwoFile);
        public Func<string,IProgress<TransferProgress>?,CancellationToken,Task<TransferRow>>? Receive;
        public ArticleDownloadLink[] Candidates=[new("primary","pc","https://kimochi.info/download/primary","JP — Google Drive"),new("mirror","pc",One,"JP — cloud_download Workupload arrow_forward"),new("mirror","pc",Two,"JP — whatshot MediaFire arrow_forward"),new("mirror","pc",English,"ENG — Workupload")];
        public static async Task<Fixture> Create(string root)
        {
            var f=new Fixture{Store=new(root)};
            Func<string,CancellationToken,Task<DownloadArticle>> read=(_,_)=>{f.Reads++;return Task.FromResult(new DownloadArticle(new("kimochi.info","https://kimochi.info/controlled-article","Controlled","","https://kimochi.info/controlled-article","",null,[],null,null,"https://kimochi.info/controlled-article","controlled"),f.Candidates));};
            Func<string,CancellationToken,Task<string>> resolve=(url,ct)=>{f.Resolved.Add(url);return f.Resolve(url,ct);};
            Func<string,IProgress<TransferProgress>?,CancellationToken,Task<TransferRow>> receive=(id,p,ct)=>{f.Received.Add(id);return f.Receive?.Invoke(id,p,ct)??Task.FromResult(new Downloads(f.Store).Get(id));};
            f.Pipeline=(DownloadPipeline)Activator.CreateInstance(typeof(DownloadPipeline),BindingFlags.Instance|BindingFlags.NonPublic,null,[f.Store,read,resolve,receive],null)!;
            f.Batch=await f.Pipeline.Create("https://kimochi.info/",new(2026,10,8),new(2026,10,9));
            using(var c=f.Store.Open())Store.Exec(c,"INSERT INTO DownloadEntry(id,batchId,articleUrl,title,mirrorUrl,state,createdUtc,updatedUtc) VALUES($id,$batch,'https://kimochi.info/controlled-article','Controlled',$url,'needs-review',$now,$now)",null,("$id",f.Id),("$batch",f.Batch),("$url",One),("$now",Store.Now()));
            f.Replace(f.Candidates);foreach(int stage in new[]{2,4,5,6,7})f.State(stage,stage is 2 or 5?"complete":"failed");return f;
        }
        public void Replace(ArticleDownloadLink[] links)
        {
            Candidates=links;using var c=Store.Open();Store.Exec(c,"DELETE FROM DownloadLink WHERE entryId=$id",null,("$id",Id));
            foreach(var link in links)Store.Exec(c,"INSERT INTO DownloadLink VALUES($id,$entry,$channel,$platform,$url,$label,1)",null,("$id",Store.Id()),("$entry",Id),("$channel",link.Channel),("$platform",link.Platform),("$url",link.Url),("$label",link.Label));
        }
        public void State(int stage,string state){using var c=Store.Open();Store.Exec(c,"INSERT OR REPLACE INTO DownloadStage VALUES($id,$stage,$state,NULL,$now)",null,("$id",Id),("$stage",stage),("$state",state),("$now",Store.Now()));}
        public string? Stage(int stage)=>Pipeline.Stages(Id).SingleOrDefault(s=>s.Stage==stage)?.State;
        public int CandidateEvents(){using var c=Store.Open();return Convert.ToInt32(Store.Scalar(c,"SELECT COUNT(*) FROM AuditEvent WHERE targetId=$id AND kind='download-mirror-candidate'",null,("$id",Id)));}
        public Task<string?> Perform(int stage)=>(Task<string?>)typeof(DownloadPipeline).GetMethod("Perform",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(Pipeline,[Entry,stage,null,CancellationToken.None])!;
    }
}
