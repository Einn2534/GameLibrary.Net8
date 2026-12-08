using System.Reflection;
using Library.Core;

internal static class GatewayRetrySuite
{
    const string Gateway="https://kimochi.info/download/header.payload.signature/";
    const string Mirror="https://kimochi.info/download/header.mirror.signature/";
    const string Drive="https://drive.google.com/file/d/0123456789fixture/view?usp=sharing";
    const string Workupload="https://workupload.com/file/Test123";
    // Reduced from the public form, with only its visible structure and a synthetic ticket.
    const string Form="""
        <form method="post" action="https://kimochi.info/download/file/" class="download-form" id="downloadForm">
          <div class="cf-turnstile"></div>
          <button type="submit" class="download-btn" id="downloadBtn">Download File</button>
        </form>
        """;
    static void Check(bool ok,string message){if(!ok)throw new InvalidDataException(message);}
    static bool RequiresConfirmation(string url,string html)
    {
        var method=typeof(KimochiDownloads).GetMethod("CheckHostPage",BindingFlags.Static|BindingFlags.NonPublic)!;
        try{method.Invoke(null,[new Uri(url),html]);return false;}
        catch(TargetInvocationException e)when(e.InnerException is GatewayVerificationRequiredException request&&request.PageUrl==url){return true;}
    }

    public static async Task Run(string parent)
    {
        if(!Path.GetFullPath(parent).StartsWith(Path.GetFullPath("artifacts")+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new ArgumentException("Owned test root required.");
        string root=Path.Combine(parent,Store.Id());
        Check(RequiresConfirmation(Gateway,Form),"Public form did not receive an explicit diagnostic");
        foreach(string invalid in new[]{Form.Replace("post","get"),Form.Replace("id=\"downloadBtn\"","id=\"other\""),Form.Replace("kimochi.info/download/file","example.org/download/file"),Form.Replace("download/file/","download/elsewhere/"),"<!--"+Form+"-->","<script>"+Form+"</script>"})
            Check(!RequiresConfirmation(Gateway,invalid),"Unrelated markup accepted");
        foreach(string invalid in new[]{Gateway.Replace("https:","http:"),Gateway.Replace("kimochi.info","kimochi.info.example.org"),Gateway.Replace("kimochi.info","example.org@kimochi.info"),Gateway.Replace("kimochi.info","kimochi.info:8443"),Gateway+"?next=1",Gateway.Replace("header.payload.signature","file"),Gateway.Replace("header.payload.signature","header/payload/signature")})
            Check(!RequiresConfirmation(invalid,Form)&&!GatewayDownloadRules.IsGatewayPage(invalid),"Wrong origin or path accepted");
        foreach(string allowed in new[]{Drive,"https://drive.google.com/open?id=0123456789fixture",Workupload,"https://www.mediafire.com/file/ticket/file_name.zip/file"})
            Check(GatewayDownloadRules.IsFilePage(allowed),"Public file page rejected");
        foreach(string invalid in new[]{"https://accounts.google.com/","https://example.org/file/test","https://drive.google.com/drive/folders/0123456789fixture","https://workupload.com/start/Test123","https://example.org@workupload.com/file/Test123","https://workupload.com:8080/file/Test123","https://www.mediafire.com/login",Gateway})
            Check(!GatewayDownloadRules.IsFilePage(invalid),"Unexpected destination accepted");
        Console.WriteLine("PASS gateway, form and destination recognition");

        var store=new Store(root);
        var receiver=new Downloads(store);
        string? redirect=null;
        bool primaryMissing=false;
        int confirmed=0,received=0,registered=0;
        Func<string,CancellationToken,Task<DownloadArticle>> read=(_,_)=>throw new Exception("Unexpected article refresh");
        Func<string,CancellationToken,Task<string>> resolve=(url,ct)=>
        {
            ct.ThrowIfCancellationRequested();
            if(GatewayDownloadRules.IsGatewayPage(url))throw new GatewayVerificationRequiredException(redirect??url);
            if(url is not (Drive or Workupload))throw new Exception("Unexpected source URL");
            return Task.FromResult(url);
        };
        Func<string,IProgress<TransferProgress>?,CancellationToken,Task<TransferRow>> receive=async (id,_,ct)=>
        {
            if(primaryMissing)
            {
                using var db=store.Open();Store.Exec(db,"UPDATE DownloadTransfer SET state='failed' WHERE id=$id",null,("$id",id));
                throw new HttpRequestException("Fixture file missing",null,System.Net.HttpStatusCode.NotFound);
            }
            received++;
            string stagePath=(string)typeof(Downloads).GetMethod("Stage",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(receiver,[id])!;
            Directory.CreateDirectory(Path.GetDirectoryName(stagePath)!);
            await File.WriteAllBytesAsync(stagePath,[1,2,3,4],ct);
            string hash=await Files.Hash(stagePath,ct);
            using(var db=store.Open())Store.Exec(db,"UPDATE DownloadTransfer SET phase='body-verified',stagePath=$path,fileName='fixture.zip',totalBytes=4,receivedBytes=4,sha256=$hash,prefixHash=$hash WHERE id=$id",null,("$path",stagePath),("$hash",hash),("$id",id));
            return await receiver.Receive(id,ct:ct);
        };
        var pipeline=(DownloadPipeline)Activator.CreateInstance(typeof(DownloadPipeline),BindingFlags.Instance|BindingFlags.NonPublic,null,[store,read,resolve,receive],null)!;
        pipeline.CompletedDownload=(_,_)=>{registered++;return Task.CompletedTask;};
        pipeline.BrowserDownload=async(request,_,ct)=>
        {
            Check(request.PageUrl==Workupload,"Wrong browser transfer");
            received++;await File.WriteAllBytesAsync(request.StagePath,[1,2,3,4],ct);
            return new("https://workupload.com/download/fixture","fixture.zip",4,4);
        };
        string batch=await pipeline.Create("https://kimochi.info/",new(2026,12,1),new(2026,12,3));
        string first=Store.Id(),other=Store.Id();
        using(var db=store.Open())
        {
            Store.Exec(db,"UPDATE DownloadBatch SET crawlComplete=1 WHERE id=$id",null,("$id",batch));
            foreach(string id in new[]{first,other})
            {
                Store.Exec(db,"INSERT INTO DownloadEntry(id,batchId,articleUrl,title,primaryUrl,mirrorUrl,state,createdUtc,updatedUtc) VALUES($id,$batch,$article,'Fixture',$primary,$mirror,'needs-review',$now,$now); INSERT INTO DownloadStage VALUES($id,2,'complete',NULL,$now); INSERT INTO DownloadLink VALUES($link,$id,'primary','pc',$primary,'JP — Google Drive',1)",null,("$id",id),("$batch",batch),("$article","https://kimochi.info/"+id),("$primary",Gateway),("$mirror",Mirror),("$now",Store.Now()),("$link",Store.Id()));
            }
        }
        await pipeline.Run(batch,3,3);
        Check(pipeline.Entries(batch).All(e=>pipeline.Stages(e.Id).Single(s=>s.Stage==3) is {State:"needs-review",Error:var error}&&error!.Contains("確認操作"))&&received==0,"Batch must stop at the visible form");
        var untouched=pipeline.GetEntry(other);
        var untouchedStages=pipeline.Stages(other);
        Task<string> Confirm(string gateway,string label,string? expectedProviderHost,CancellationToken ct)
        {
            Check(label==(gateway==Gateway?"Fixture · JP — Google Drive":"Fixture"),"Selected item/provider missing from confirmation");
            Check(expectedProviderHost==(gateway==Gateway?"drive.google.com":null),"Expected host taken from wrong candidate");
            confirmed++;return Task.FromResult(gateway==Gateway?Drive:Workupload);
        }
        async Task Expect<T>(Func<Task> work) where T:Exception
        {
            try{await work();}catch(T){return;}
            throw new Exception("Expected "+typeof(T).Name);
        }
        await Expect<OperationCanceledException>(()=>pipeline.ContinueEntry(first,"primary",(_,_,_,_)=>throw new OperationCanceledException()));
        Check(pipeline.Stages(first).Single(s=>s.Stage==3).State=="cancelled"&&received==0,"Cancellation wrote a transfer");
        await Expect<InvalidDataException>(()=>pipeline.ContinueEntry(first,"primary",(_,_,_,_)=>Task.FromResult("https://example.org/file")));
        await Expect<InvalidDataException>(()=>pipeline.ContinueEntry(first,"primary",(_,_,_,_)=>Task.FromResult(Workupload)));
        redirect=Mirror;
        await Expect<GatewayVerificationRequiredException>(()=>pipeline.ContinueEntry(first,"primary",Confirm));
        redirect=null;
        Check(confirmed==0&&received==0&&pipeline.GetEntry(first).PrimaryResolved==null,"Invalid or redirected gateway entered receiver");
        Console.WriteLine("PASS batch, cancellation, rejected provider and redirected ticket");
        await pipeline.ContinueEntry(first,"primary",Confirm);
        var done=pipeline.GetEntry(first);
        Check(done.PrimaryUrl==Gateway&&done.PrimaryResolved==Drive&&done.PrimaryTransfer!=null&&receiver.Get(done.PrimaryTransfer).State=="complete"&&pipeline.SavedEntryCount(batch)==1&&pipeline.GetBatch(batch).State=="needs-review","First verified transfer or batch progress was lost");
        Check(pipeline.GetEntry(other)==untouched&&pipeline.Stages(other).SequenceEqual(untouchedStages),"Sibling entry was modified");
        await pipeline.ContinueEntry(first,"mirror",Confirm);
        Check(confirmed==1&&received==1&&registered==1&&pipeline.GetEntry(first).PrimaryTransfer==done.PrimaryTransfer&&pipeline.GetEntry(first).MirrorTransfer==null,"Retry downloaded a saved file again");
        await pipeline.ContinueEntry(other,"mirror",Confirm);
        Check(confirmed==2&&received==2&&registered==2&&pipeline.GetEntry(other).MirrorResolved==Workupload&&!pipeline.Stages(other).Any(s=>s.Stage==4),"Selected mirror changed the primary attempt");
        Check(pipeline.SavedEntryCount(batch)==2&&pipeline.GetBatch(batch).State=="complete","Last entry did not finish batch");
        using(var db=store.Open())
        {
            Store.Exec(db,"UPDATE DownloadEntry SET mirrorTransfer=primaryTransfer WHERE id=$id",null,("$id",first));
            Check(pipeline.SavedEntryCount(batch)==2,"One entry counted twice");
            Check(Equals(Store.Scalar(db,"PRAGMA integrity_check"),"ok")&&Store.Read(db,"PRAGMA foreign_key_check",r=>r.GetValue(0)).Count==0,"Invalid SQLite references");
        }
        Console.WriteLine("PASS primary and explicit mirror, unchanged sibling, saved receipt reuse and batch counts");

        string queue=await pipeline.Create("https://kimochi.info/",new(2026,12,1),new(2026,12,3));
        string[] items=Enumerable.Range(0,5).Select(_=>Store.Id()).ToArray();
        using(var db=store.Open())
        {
            Store.Exec(db,"UPDATE DownloadBatch SET crawlComplete=1 WHERE id=$batch",null,("$batch",queue));
            for(int i=0;i<items.Length;i++)
            {
                Store.Exec(db,"INSERT INTO DownloadEntry(id,batchId,articleUrl,title,primaryUrl,mirrorUrl,primaryTransfer,state,createdUtc,updatedUtc) VALUES($id,$batch,$article,$title,$primary,$mirror,$saved,'needs-review',$time,$time); INSERT INTO DownloadStage VALUES($id,2,'complete',NULL,$time); INSERT INTO DownloadStage VALUES($id,3,'needs-review',NULL,$time)",null,
                    ("$id",items[i]),("$batch",queue),("$article","https://kimochi.info/"+items[i]),("$title","Queue "+i),("$primary",i==3?null:Gateway),("$mirror",i==1?Mirror:null),("$saved",i==4?done.PrimaryTransfer:null),("$time",DateTimeOffset.UtcNow.AddMinutes(i).ToString("O")));
            }
        }
        var untouchedQueue=pipeline.GetEntry(items[1]);
        int calls=0;
        await Expect<OperationCanceledException>(()=>pipeline.ContinuePending(queue,(_,label,_,_)=>{calls++;Check(label=="Queue 0","Order changed");throw new OperationCanceledException();}));
        Check(calls==1&&pipeline.GetEntry(items[1])==untouchedQueue&&pipeline.SavedEntryCount(queue)==1,"Closing the first window advanced the queue");
        var confirmations=new List<string>();
        int windows=0;
        string? summary=null;
        var meter=new Reports(p=>{if(p.EntryId==null)summary=p.Message;});
        using(var locked=new FileStream(receiver.Get(done.PrimaryTransfer!).OutputPath!,FileMode.Open,FileAccess.Read,FileShare.None))
        {
            await pipeline.ContinuePending(queue,async(url,label,_,ct)=>
            {
                Check(++windows==1,"Concurrent confirmation windows");
                try
                {
                    await Task.Yield();ct.ThrowIfCancellationRequested();confirmations.Add(label);
                    if(label=="Queue 2"||label=="Queue 1"&&url==Gateway)throw new InvalidDataException("Fixture provider unavailable");
                    return url==Mirror?Workupload:Drive;
                }
                finally{windows--;}
            },meter);
        }
        Check(confirmations.SequenceEqual(new[]{"Queue 0","Queue 1","Queue 1","Queue 2"})&&windows==0,"Queue order or retained channel changed");
        Check(pipeline.GetEntry(items[1]).MirrorResolved==Workupload&&pipeline.GetEntry(items[2]).PrimaryTransfer==null&&pipeline.GetEntry(items[3]).PrimaryUrl==null&&pipeline.GetEntry(items[4]).PrimaryTransfer==done.PrimaryTransfer,"Skipped or failed item changed");
        Check(pipeline.SavedEntryCount(queue)==3&&pipeline.GetBatch(queue).State=="needs-review"&&summary?.Contains("3/5") == true&&summary.Contains("リンク選択待ち 1件"),"Queue summary inconsistent");
        Console.WriteLine("PASS sequential queue, per-item fallback, skipped choices/receipts, cancellation and counts");

        primaryMissing=true;
        foreach(bool stopDuringTransfer in new[]{false,true})
        {
            string restartBatch=await pipeline.Create("https://kimochi.info/",new(2026,12,1),new(2026,12,3)),id=Store.Id();
            using(var db=store.Open())Store.Exec(db,"UPDATE DownloadBatch SET crawlComplete=1 WHERE id=$batch; INSERT INTO DownloadEntry(id,batchId,articleUrl,title,primaryUrl,mirrorUrl,state,createdUtc,updatedUtc) VALUES($id,$batch,$article,'Google Drive adventure',$primary,$mirror,'needs-review',$now,$now); INSERT INTO DownloadStage VALUES($id,2,'complete',NULL,$now); INSERT INTO DownloadStage VALUES($id,3,'needs-review',NULL,$now); INSERT INTO DownloadLink VALUES($link,$id,'mirror','pc',$mirror,$label,1)",null,
                ("$id",id),("$batch",restartBatch),("$article","https://kimochi.info/"+id),("$primary",Gateway),("$mirror",Mirror),("$link",Store.Id()),("$label",stopDuringTransfer?"MediaFire adventure — cloud_download Workupload arrow_forward":"JP — Workupload / MediaFire"),("$now",Store.Now()));
            var visited=new List<string>();
            bool stop=true;
            Task<string> ResumeGate(string url,string label,string? host,CancellationToken ct)
            {
                visited.Add(url);
                Check(host==(url==Mirror&&stopDuringTransfer?"workupload.com":null),"Inferred provider from the article, edition or ambiguous candidate");
                if(url==Mirror&&stop&&!stopDuringTransfer)throw new OperationCanceledException();
                return Task.FromResult(url==Gateway?Drive:Workupload);
            }
            var browser=pipeline.BrowserDownload!;
            if(stopDuringTransfer)pipeline.BrowserDownload=(_,_,_)=>throw new OperationCanceledException();
            await Expect<OperationCanceledException>(()=>pipeline.ContinuePending(restartBatch,ResumeGate));
            var interrupted=pipeline.GetEntry(id);
            Check(visited.SequenceEqual(new[]{Gateway,Mirror})&&interrupted.PrimaryTransfer!=null&&receiver.Get(interrupted.PrimaryTransfer).State=="failed","Primary failure and cancelled mirror were not recorded");
            if(stopDuringTransfer)
            {
                // A process exit during stage 7 has the same saved transfer/selection. Exercise startup recovery.
                using(var db=store.Open())Store.Exec(db,"UPDATE DownloadStage SET state='running' WHERE entryId=$id AND stage=7",null,("$id",id));
                await pipeline.Recover();
            }
            else
            {
                var paused=new List<string>();
                await pipeline.ContinuePending(restartBatch,(url,_,_,_)=>{paused.Add(url);throw new DownloadEntryDeferredException();});
                Check(paused.SequenceEqual(new[]{Mirror})&&pipeline.Stages(id).Any(s=>s.Stage==6&&s.State=="needs-review"&&s.Error==new DownloadEntryDeferredException().Message),"Deferring a paused mirror did not leave it available");
            }
            stop=false;visited.Clear();pipeline.BrowserDownload=browser;
            await pipeline.ContinuePending(restartBatch,ResumeGate);
            var finished=pipeline.GetEntry(id);
            Check(visited.SequenceEqual(stopDuringTransfer?Array.Empty<string>():new[]{Mirror}),"Resumed queue prompted for a known-failed primary or already-resolved mirror");
            Check(finished.PrimaryTransfer==interrupted.PrimaryTransfer&&finished.PrimaryResolved==Drive&&finished.MirrorUrl==Mirror&&receiver.Get(finished.MirrorTransfer!).State=="complete"&&
                (!stopDuringTransfer||finished.MirrorTransfer==interrupted.MirrorTransfer)&&pipeline.GetBatch(restartBatch).State=="complete","Recovery replaced the selected URL, transfer or batch outcome");
            using var check=store.Open();
            Check(Convert.ToInt32(Store.Scalar(check,"SELECT COUNT(*) FROM DownloadAttempt WHERE entryId=$id AND channel='primary'",null,("$id",id)))==1,"Recovery duplicated primary attempt");
        }
        Console.WriteLine("PASS cancelled mirror confirmation, interrupted mirror transfer and candidate-bound provider");

        primaryMissing=false;
        string orderBatch=await pipeline.Create("https://kimochi.info/",new(2026,12,1),new(2026,12,3));
        string[] cases=["Workupload","MediaFire","Different edition","Different platform","Manual choice","Known resolution","Unknown issue","Missing heading"];
        string[] orderIds=cases.Select(_=>Store.Id()).ToArray();
        for(int i=0;i<cases.Length;i++)
        {
            string issue=new GatewayVerificationRequiredException(Gateway).Message;
            string mirrorLabel=cases[i] switch
            {
                "MediaFire"=>"JP — whatshot MediaFire arrow_forward",
                "Different edition"=>"EN — Workupload",
                "Missing heading"=>"Workupload",
                _=>"JP — cloud_download Workupload arrow_forward"
            };
            using var db=store.Open();
            Store.Exec(db,"""
                INSERT INTO DownloadEntry(id,batchId,articleUrl,title,primaryUrl,mirrorUrl,primaryManual,primaryResolved,state,createdUtc,updatedUtc)
                VALUES($id,$batch,$article,$title,$primary,$mirror,$manual,$resolved,'needs-review',$time,$time);
                INSERT INTO DownloadStage VALUES($id,2,'complete',NULL,$time);
                INSERT INTO DownloadStage VALUES($id,3,'needs-review',$issue,$time);
                INSERT INTO DownloadStage VALUES($id,6,'needs-review',$mirrorIssue,$time);
                INSERT INTO DownloadLink VALUES($first,$id,'primary','pc',$primary,'JP — add_to_drive Google Drive arrow_forward',1);
                INSERT INTO DownloadLink VALUES($second,$id,'mirror',$platform,$mirror,$label,1);
                """,null,("$id",orderIds[i]),("$batch",orderBatch),("$article","https://kimochi.info/"+orderIds[i]),
                ("$title",cases[i]),("$primary",Gateway),("$mirror",Mirror),("$manual",cases[i]=="Manual choice"?1:0),
                ("$resolved",cases[i]=="Known resolution"?Drive:null),("$time",DateTimeOffset.UtcNow.AddSeconds(i-cases.Length).ToString("O")),
                ("$issue",issue),("$mirrorIssue",cases[i]=="Unknown issue"?"missing":issue),
                ("$first",Store.Id()),("$second",Store.Id()),("$platform",cases[i]=="Different platform"?"android":"pc"),("$label",mirrorLabel));
        }
        var order=new List<string>();
        var finalSummary=await pipeline.ContinuePending(orderBatch,(url,_,_,_)=>
        {
            order.Add(url);
            if(order.Count==1)return Task.FromResult(Workupload);
            throw new DownloadEntryDeferredException();
        },meter);
        Check(order.SequenceEqual(new[]{Mirror,Mirror,Gateway,Gateway,Gateway,Gateway,Gateway,Gateway}),"Same-edition preference, defer or explicit-choice precedence changed");
        Check(pipeline.SavedEntryCount(orderBatch)==1&&summary==finalSummary&&summary.Contains("保留 7件")&&summary.Contains("再試行後も要確認 0件"),"Deferred entries counted as failures");
        var pausedMirror=pipeline.GetEntry(orderIds[1]);
        Check(pausedMirror.State=="needs-review"&&pausedMirror.PrimaryTransfer==null&&pausedMirror.MirrorTransfer==null,"Deferred item created a transfer");
        order.Clear();
        await Expect<OperationCanceledException>(()=>pipeline.ContinuePending(orderBatch,(url,_,_,_)=>{order.Add(url);throw new OperationCanceledException();}));
        Check(order.SequenceEqual(new[]{Mirror}),"Closed deferred mirror resumed the primary or advanced the queue");
        Console.WriteLine("PASS matching-edition mirror preference, exclusions, per-item deferral and queue cancellation");
    }

    sealed class Reports(Action<PipelineProgress> report):IProgress<PipelineProgress>{public void Report(PipelineProgress value)=>report(value);}
}
