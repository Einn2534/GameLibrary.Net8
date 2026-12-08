using Library.Core;
using System.Net;
using System.Reflection;
using System.Text.Json;

internal static class LinkRefreshSuite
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
                results.Add(new{name,passed=true,f.Reads,f.Resolutions,f.Receives});Console.WriteLine("PASS "+name);
            }
            catch(Exception e){failures++;results.Add(new{name,passed=false,error=e.ToString()});Console.WriteLine("FAIL "+name+": "+e.Message);}
        }
        await Test("completed-stage-2-reloads-article",async f=>
        {
            await f.Pipeline.Run(f.Batch,2,2);Check(f.Reads==1&&f.Entry.PrimaryUrl==Fixture.FreshPrimary&&f.Entry.MirrorUrl==Fixture.FreshMirror,"Completed article was not refreshed");
            Check(f.Stage(3)=="interrupted"&&f.Stage(4)=="interrupted","Dependent stages must remain eligible for failed-only retry");
        });
        foreach(int stage in new[]{3,6})foreach(var status in new[]{HttpStatusCode.Gone,HttpStatusCode.NotFound})
            await Test($"stage-{stage}-{(int)status}-refreshes-once",async f=>
            {
                f.Resolve=(_,_)=>f.Resolutions==1?Task.FromException<string>(Http(status)):Task.FromResult("https://example.org/fresh.bin");
                await f.Pipeline.Run(f.Batch,stage,stage,failedOnly:true);
                Check(f.Reads==1&&f.Resolutions==2&&f.Stage(stage)=="complete","Expected one refresh and one retry");
                Check(stage==3?f.Entry.PrimaryUrl==Fixture.FreshPrimary&&f.Entry.MirrorUrl==Fixture.OldMirror:f.Entry.MirrorUrl==Fixture.FreshMirror&&f.Entry.PrimaryUrl==Fixture.OldPrimary,"Only failing channel may change");
                Check(f.Stage(5)=="complete","Mirror eligibility was lost during refresh");
            });
        foreach(int stage in new[]{4,7})await Test($"stage-{stage}-404-reresolves-and-preserves-old-attempt",async f=>
        {
            string channel=stage==4?"primary":"mirror",old=await f.Transfer(channel,"failed");
            f.Receive=(id,_,_)=>f.Receives==1?Task.FromException<TransferRow>(Http(HttpStatusCode.NotFound)):Task.FromResult(new Downloads(f.Store).Get(id));
            await f.Perform(stage);
            string? current=stage==4?f.Entry.PrimaryTransfer:f.Entry.MirrorTransfer;
            Check(f.Reads==1&&f.Resolutions==1&&f.Receives==2&&current!=old,"Download did not resolve a fresh destination and retry");
            Check(new Downloads(f.Store).Get(old).State=="failed"&&f.Stage(stage==4?3:6)=="complete"&&f.Stage(5)=="complete","Old receipt or resolution/eligibility state lost");
            using var c=f.Store.Open();Check(Convert.ToInt32(Store.Scalar(c,"SELECT COUNT(*) FROM DownloadAttempt"))==2,"Attempts must be retained");
        });
        await Test("same-gateway-reresolves-cached-file-url",async f=>
        {
            string old=await f.Transfer("primary","failed");f.Article=f.Article with{Links=[new("primary","pc",Fixture.OldPrimary,"JP — Drive")]};
            f.Receive=(id,_,_)=>f.Receives==1?Task.FromException<TransferRow>(Http(HttpStatusCode.Gone)):Task.FromResult(new Downloads(f.Store).Get(id));
            await f.Perform(4);Check(f.Entry.PrimaryUrl==Fixture.OldPrimary&&f.Entry.PrimaryTransfer!=old&&f.Resolutions==1&&f.Receives==2,"Same gateway must resolve again");
        });
        await Test("second-410-stops-without-loop",async f=>
        {
            f.Resolve=(_,_)=>Task.FromException<string>(Http(HttpStatusCode.Gone));await f.Pipeline.Run(f.Batch,3,3);
            Check(f.Reads==1&&f.Resolutions==2&&f.Stage(3)=="failed","Retry loop was not bounded");
        });
        foreach(var status in new[]{HttpStatusCode.Unauthorized,HttpStatusCode.Forbidden,HttpStatusCode.TooManyRequests,HttpStatusCode.InternalServerError})
            await Test($"http-{(int)status}-does-not-refresh",async f=>
            {
                f.Resolve=(_,_)=>Task.FromException<string>(Http(status));await f.Pipeline.Run(f.Batch,3,3);
                Check(f.Reads==0&&f.Resolutions==1&&f.Entry.PrimaryUrl==Fixture.OldPrimary,"Unrelated failure refreshed links");
            });
        await Test("manual-selection-does-not-refresh-on-410",async f=>
        {
            await f.Pipeline.SelectLink(f.Id,"primary",Fixture.OldPrimary);f.Resolve=(_,_)=>Task.FromException<string>(Http(HttpStatusCode.Gone));await f.Pipeline.Run(f.Batch,3,3);
            Check(f.Reads==0&&f.Resolutions==1&&f.Entry.PrimaryManual&&f.Entry.PrimaryUrl==Fixture.OldPrimary,"Manual choice changed");
        });
        await Test("explicit-refresh-keeps-manual-and-completed-receipts",async f=>
        {
            string saved=await f.Transfer("primary","complete");var before=f.Pipeline.Stages(f.Id).Where(s=>s.Stage is 3 or 4).ToArray();
            await f.Pipeline.SelectLink(f.Id,"mirror",Fixture.OldMirror);await f.Perform(2);
            Check(f.Entry.PrimaryTransfer==saved&&f.Entry.PrimaryUrl==Fixture.OldPrimary&&f.Entry.MirrorManual&&f.Entry.MirrorUrl==Fixture.OldMirror,"Protected selections changed");
            Check(before.SequenceEqual(f.Pipeline.Stages(f.Id).Where(s=>s.Stage is 3 or 4)),"Completed channel stages changed");
        });
        await Test("article-fetch-failure-keeps-existing-links",async f=>
        {
            f.Resolve=(_,_)=>Task.FromException<string>(Http(HttpStatusCode.Gone));f.ReadFailure=Http(HttpStatusCode.ServiceUnavailable);
            await f.Pipeline.Run(f.Batch,3,3);Check(f.Reads==1&&f.Resolutions==1&&f.Entry.PrimaryUrl==Fixture.OldPrimary&&f.Entry.SourceId==null,"Failed refresh partially replaced article");
        });
        await Test("ambiguous-refreshed-pc-versions-do-not-guess",async f=>
        {
            f.Article=f.Article with{Links=[new("primary","pc",Fixture.FreshPrimary,"JP PC v1"),new("primary","pc","https://kimochi.info/download/fresh-pc-v2","JP PC v2")]};
            f.Resolve=(_,_)=>Task.FromException<string>(Http(HttpStatusCode.Gone));await f.Pipeline.Run(f.Batch,3,3);
            Check(f.Reads==1&&f.Resolutions==1&&f.Entry.PrimaryUrl==null&&f.Stage(3)=="needs-review","Ambiguous PC version was guessed");
        });
        await Test("cancelled-resolution-does-not-refresh",async f=>
        {
            f.Resolve=(_,_)=>Task.FromException<string>(new OperationCanceledException());try{await f.Pipeline.Run(f.Batch,3,3);}catch(OperationCanceledException){}
            Check(f.Reads==0&&f.Resolutions==1&&f.Stage(3)=="cancelled","Cancellation triggered refresh");
        });
        await Test("failed-only-continues-after-token-replacement",async f=>
        {
            await f.Pipeline.Run(f.Batch,2,2);await f.Pipeline.Run(f.Batch,3,3,failedOnly:true);
            Check(f.Reads==1&&f.Resolutions==1&&f.Stage(3)=="complete"&&f.Stage(4)=="interrupted","Token invalidation skipped failed-only dependencies");
        });
        await File.WriteAllTextAsync(Path.Combine(root,"results.json"),JsonSerializer.Serialize(new{scope="Controlled article/resolver/receiver delegates and actual SQLite pipeline transitions. No network, real archive receipt, expansion or live database writes.",results},new JsonSerializerOptions{WriteIndented=true}));
        Console.WriteLine("Evidence: "+root);if(failures>0)throw new Exception(failures+" link refresh tests failed.");
    }
    static void Check(bool condition,string message){if(!condition)throw new InvalidDataException(message);}
    static HttpRequestException Http(HttpStatusCode status)=>new("Controlled HTTP "+(int)status,null,status);
    sealed class Fixture
    {
        public const string OldPrimary="https://kimochi.info/download/expired-primary",OldMirror="https://kimochi.info/download/expired-mirror",FreshPrimary="https://kimochi.info/download/fresh-primary",FreshMirror="https://kimochi.info/download/fresh-mirror";
        public required Store Store;public DownloadPipeline Pipeline=null!;public string Batch="",Id=Store.Id();public int Reads,Resolutions,Receives;public Exception? ReadFailure;
        public DownloadEntryRow Entry=>Pipeline.GetEntry(Id);public string? Stage(int stage)=>Pipeline.Stages(Id).SingleOrDefault(s=>s.Stage==stage)?.State;
        public Func<string,CancellationToken,Task<string>> Resolve=(_,_)=>Task.FromResult("https://example.org/fresh.bin");
        public Func<string,IProgress<TransferProgress>?,CancellationToken,Task<TransferRow>>? Receive;
        public DownloadArticle Article=new(new("kimochi.info","https://kimochi.info/controlled-article","Controlled","","https://kimochi.info/controlled-article","",null,[],null,null,"https://kimochi.info/controlled-article","<section id='downloads'>controlled fixture</section>"),[new("primary","pc",FreshPrimary,"JP — Google Drive"),new("mirror","pc",FreshMirror,"JP — Workupload"),new("primary","pc","https://kimochi.info/download/english","ENG — Google Drive")]);
        public static async Task<Fixture> Create(string root)
        {
            var f=new Fixture{Store=new(root)};
            Func<string,CancellationToken,Task<DownloadArticle>> read=(_,_)=>{f.Reads++;return f.ReadFailure==null?Task.FromResult(f.Article):Task.FromException<DownloadArticle>(f.ReadFailure);};
            Func<string,CancellationToken,Task<string>> resolve=(u,ct)=>{f.Resolutions++;return f.Resolve(u,ct);};
            Func<string,IProgress<TransferProgress>?,CancellationToken,Task<TransferRow>> receive=(id,p,ct)=>{f.Receives++;return f.Receive?.Invoke(id,p,ct)??Task.FromResult(new Downloads(f.Store).Get(id));};
            f.Pipeline=(DownloadPipeline)Activator.CreateInstance(typeof(DownloadPipeline),BindingFlags.Instance|BindingFlags.NonPublic,null,[f.Store,read,resolve,receive],null)!;
            f.Batch=await f.Pipeline.Create("https://kimochi.info/",new(2026,10,8),new(2026,10,9));
            using var c=f.Store.Open();Store.Exec(c,"INSERT INTO DownloadEntry(id,batchId,articleUrl,title,primaryUrl,mirrorUrl,state,createdUtc,updatedUtc) VALUES($id,$batch,'https://kimochi.info/controlled-article','Controlled',$primary,$mirror,'needs-review',$now,$now)",null,("$id",f.Id),("$batch",f.Batch),("$primary",OldPrimary),("$mirror",OldMirror),("$now",Store.Now()));
            for(int stage=2;stage<=7;stage++)Store.Exec(c,"INSERT INTO DownloadStage VALUES($id,$stage,$state,NULL,$now)",null,("$id",f.Id),("$stage",stage),("$state",stage is 2 or 5?"complete":"failed"),("$now",Store.Now()));
            return f;
        }
        public async Task<string> Transfer(string channel,string state)
        {
            string id=await new Downloads(Store).Create("https://example.org/old.bin");using var c=Store.Open();Store.Exec(c,$"UPDATE DownloadTransfer SET state=$state WHERE id=$transfer;UPDATE DownloadEntry SET {channel}Resolved='https://example.org/old.bin',{channel}Transfer=$transfer WHERE id=$id;INSERT INTO DownloadAttempt VALUES($id,$channel,$transfer,$now)",null,("$state",state),("$id",Id),("$transfer",id),("$channel",channel),("$now",Store.Now()));return id;
        }
        public Task<string?> Perform(int stage)=>(Task<string?>)typeof(DownloadPipeline).GetMethod("Perform",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(Pipeline,[Entry,stage,null,CancellationToken.None])!;
    }
}
