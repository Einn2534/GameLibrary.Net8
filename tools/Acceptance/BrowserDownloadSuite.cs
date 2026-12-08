using Library.Core;
using System.IO.Compression;
using System.Reflection;
using System.Text.Json;

internal static class BrowserDownloadSuite
{
    const string Page="https://workupload.com/file/BrowserFixture",FileUrl="https://download.workupload.com/download/fixture.zip";
    public static async Task Run(string parent)
    {
        parent=Path.GetFullPath(parent);if(!parent.StartsWith(Path.GetFullPath("artifacts")+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Owned artifacts required.");
        string root=Path.Combine(parent,"run-"+DateTime.UtcNow.ToString("yyyyMMdd-HHmmss")+"-"+Store.Id()[..8]);Directory.CreateDirectory(root);
        var results=new List<object>();int failures=0;byte[] bytes;
        using(var memory=new MemoryStream()){using(var zip=new ZipArchive(memory,ZipArchiveMode.Create,true)){using var writer=new StreamWriter(zip.CreateEntry("readme.txt").Open());writer.Write("Benign browser download acceptance fixture.");}bytes=memory.ToArray();}
        async Task Test(string name,Func<Store,Downloads,string,Task> action)
        {
            try
            {
                var store=new Store(Path.Combine(root,name));var settings=store.GetSettings();settings.SevenZip=@"C:\Users\einn\scoop\apps\7zip\current\7z.exe";store.SaveSettings(settings);var receiver=new Downloads(store);string id=await receiver.Create(Page);await action(store,receiver,id);
                using var c=store.Open();Check(Equals(Store.Scalar(c,"PRAGMA integrity_check"),"ok")&&Store.Read(c,"PRAGMA foreign_key_check",r=>r.GetValue(0)).Count==0,"Database integrity");
                results.Add(new{name,passed=true});Console.WriteLine("PASS "+name);
            }
            catch(Exception error){failures++;results.Add(new{name,passed=false,error=error.ToString()});Console.WriteLine("FAIL "+name+": "+error.Message);}
        }
        async Task<BrowserDownloadResult> Write(BrowserDownloadRequest request,IProgress<TransferProgress>? progress,CancellationToken ct)
        {
            await System.IO.File.WriteAllBytesAsync(request.StagePath,bytes,ct);return new(FileUrl,"fixture.zip",bytes.Length,bytes.Length);
        }
        await Test("article-title-and-main-cover-without-social-image",(store,receiver,id)=>
        {
            const string url="https://kimochi.info/owned-cover-fixture";
            const string html="<meta property='og:title' content='作品 &amp; 続編 [RJ01272146]&#x20;- Kimochi Gaming'><img src='https://kimochi.info/unrelated/RJ99999999_img_main.jpg'><img src='https://kimochi.info/covers/RJ01272146_img_main.webp'>";
            var article=WorkMetadata.ParseArticle(html,url);
            Check(article.Title=="作品 & 続編 [RJ01272146]"&&article.ImageUrl=="https://kimochi.info/covers/RJ01272146_img_main.webp","Site suffix/entities or article cover were not normalized");
            var social=WorkMetadata.ParseArticle(html+"<meta name='twitter:image' content='/social.jpg'>",url);
            Check(social.ImageUrl=="https://kimochi.info/social.jpg","Twitter cover was not preferred over body images");
            var unknown=WorkMetadata.ParseArticle("<h1>Kimochi Gaming - 作品</h1><img src='https://kimochi.info/unrelated/RJ99999999_img_main.jpg'>",url);
            Check(unknown.Title=="Kimochi Gaming - 作品"&&unknown.ImageUrl==null,"Mid-title text was stripped or an unrelated cover guessed");
            var untrusted=WorkMetadata.ParseArticle(html.Replace("https://kimochi.info/covers/","https://example.org/"),url);
            Check(untrusted.ImageUrl==null,"Unsupported cover host was accepted");
            return Task.CompletedTask;
        });
        await Test("browser-receipt-publishes-and-reverifies",async(store,receiver,id)=>
        {
            var row=await receiver.ReceiveInBrowser(id,Write);Check(row.State=="complete"&&row.Phase=="committed"&&row.PrefixHash==row.Sha256&&row.ReceivedBytes==bytes.Length&&await Files.Hash(row.OutputPath!)==row.Sha256,"Browser receipt");
            Check(!System.IO.File.Exists(row.StagePath),"Published file was duplicated");int calls=0;await receiver.ReceiveInBrowser(id,(_,_,_)=>{calls++;throw new Exception("Saved file should not reopen a browser");});Check(calls==0,"Browser reopened");await receiver.Receive(id);
        });
        await Test("completed-download-auto-registers-without-extracting-and-keeps-identity",async(store,receiver,id)=>
        {
            await receiver.ReceiveInBrowser(id,Write);
            string url="https://kimochi.info/owned-auto-registration";
            await AddArticle(store,id,new("kimochi",url,"ダウンロード済みの作品","保存済み記事",url,"",null,["自動登録"],null,null,url,"owned cached fixture"),false);
            int notifications=0;var pipeline=new DownloadPipeline(store){WorkRegistered=work=>
            {
                Check(new Catalog(store).Search(new("")).Items.Any(w=>w.Id==work),"Registered work was not searchable before extraction");
                using var c=store.Open();Check(Convert.ToInt32(Store.Scalar(c,"SELECT COUNT(*) FROM Materialization"))==0,"Registration extracted files");notifications++;
            }};
            var first=await pipeline.RegisterDownload(id);var second=await new DownloadPipeline(new Store(store.Root)).RegisterDownload(id);
            Check(first.State=="complete"&&!first.ExpandRequested&&first.WorkId==second.WorkId&&first.ArtifactId==second.ArtifactId&&notifications==2,"Automatic registration lost identity or extraction choice");
            var work=new Catalog(store).Detail(first.WorkId!);Check(work.Work.Title=="ダウンロード済みの作品"&&work.Work.Tags.Contains("自動登録"),"Automatic registration did not apply cached metadata");
            Check(new Catalog(store).Search(new("")).Total==1,"Retry duplicated the work");
            await pipeline.Reserve(id,true);var registered=await pipeline.RegisterDownload(id,registerOnly:true);
            Check(registered.State=="ready"&&registered.ExpandRequested&&registered.WorkId==first.WorkId,"Registration-only pass changed the pending extraction choice");
            var expanded=await pipeline.RegisterDownload(id);
            using var check=store.Open();Check(expanded.ExpandRequested&&expanded.WorkId==first.WorkId&&Convert.ToInt32(Store.Scalar(check,"SELECT COUNT(*) FROM Materialization WHERE state='complete'"))==1,"Explicit extraction did not reuse registered work");
        });
        foreach(string channel in new[]{"primary","mirror"})await Test("pipeline-"+channel+"-download-auto-registers-without-a-reservation",async(store,receiver,id)=>
        {
            var pipeline=new DownloadPipeline(store){BrowserDownload=Write};
            string batch=await pipeline.Create("https://kimochi.info/",new(2026,11,7),new(2026,11,8)),entry=Store.Id();
            using(var c=store.Open())Store.Exec(c,$"INSERT INTO DownloadEntry(id,batchId,articleUrl,title,{channel}Resolved,mirrorManual,state,createdUtc,updatedUtc) VALUES($id,$batch,'https://kimochi.info/owned-auto-pipeline','Auto pipeline',$page,1,'queued',$now,$now)",null,("$id",entry),("$batch",batch),("$page",Page),("$now",Store.Now()));
            int stage=channel=="primary"?4:7;await pipeline.Run(batch,stage,stage);var e=pipeline.GetEntry(entry);string transfer=(channel=="primary"?e.PrimaryTransfer:e.MirrorTransfer)!;var row=pipeline.Reservation(transfer);
            Check(row is{State:"complete",ExpandRequested:false,WorkId:not null}&&new Catalog(store).Search(new("")).Total==1,"Pipeline download required a manual reservation");
            using var check=store.Open();Check(Convert.ToInt32(Store.Scalar(check,"SELECT COUNT(*) FROM Materialization"))==0,"Pipeline extracted automatically");
        });
        await Test("browser-receipt-registers-and-expands",async(store,receiver,id)=>
        {
            await receiver.ReceiveInBrowser(id,Write);var pipeline=new DownloadPipeline(store);await pipeline.Reserve(id,true);var ready=pipeline.Reservation(id)!;Check(ready.State=="ready"&&ready.FileName=="fixture.zip"&&ready.TransferState=="complete","Completed receipt must be ready and identifiable");var result=await pipeline.ProcessReservation(id);Check(result.State=="complete"&&result.ArtifactId!=null&&result.WorkId!=null,"Reservation did not continue");
        });
        await Test("pending-reservation-explains-download-wait",async(store,receiver,id)=>
        {
            var pipeline=new DownloadPipeline(store);await pipeline.Reserve(id,true);var row=await pipeline.ProcessReservation(id);
            Check(row.State=="waiting"&&row.TransferState=="queued"&&row.Error?.Contains("ダウンロードの完了")==true&&row.WorkId==null,"Pending receipt must explain why it cannot register");
        });
        await Test("registration-applies-cached-article-and-keeps-manual-fields",async(store,receiver,id)=>
        {
            await receiver.ReceiveInBrowser(id,Write);string url="https://kimochi.info/owned-metadata-fixture";
            store.OfficialTagReader=(_,_)=>throw new IOException("Owned offline official-store failure");
            var document=new MetadataDocument("kimochi",url,"記事からの作品名&#x20;- Kimochi Gaming","記事の説明",url,"https://www.dlsite.com/maniax/work/=/product_id/RJ00000001.html",null,["RPG","日本語"],null,null,url,"<html>Owned cached article fixture</html>");
            string source=await AddArticle(store,id,document,true);var pipeline=new DownloadPipeline(store);await pipeline.Reserve(id,true);var row=await pipeline.ProcessReservation(id);string work=row.WorkId!;
            var catalog=new Catalog(store);var metadata=new WorkMetadata(store);var info=metadata.Get(work);var initial=catalog.Detail(work);
            Check(row.State=="complete"&&initial.Work.Title=="記事からの作品名"&&initial.Work.Description==document.Description&&initial.Work.Tags.Order().SequenceEqual(document.Tags.Order()),"Downloaded archive lost its article metadata or retained the site suffix");
            Check(info.ArticleUrl==url&&info.StoreUrl==document.StoreUrl&&info.Sources.Count(s=>s.Provider=="kimochi")==1&&info.Sources.Any(s=>s.Provider=="official-tags:dlsite"&&s.Error!=null)&&info.Thumbnail==null,"Cached provenance and registration must survive an unavailable official store");
            using(var c=store.Open())Check(Store.Scalar(c,"SELECT workId FROM SourceRecord WHERE id=$id",null,("$id",source)) is null or DBNull,"Pipeline snapshot was moved instead of copied");
            catalog.EditWork(work,"手動の作品名",initial.Work.Kind,"手動の説明",confirmKind:false);catalog.SetTag("work",[work],"RPG","exclude");catalog.SetTag("work",[work],"手動タグ","add");await metadata.SetLinks(work,"https://kimochi.info/manual-link","https://example.org/manual-store");
            await pipeline.ProcessReservation(id);var manual=catalog.Detail(work);var after=metadata.Get(work);
            Check(manual.Work.Title=="手動の作品名"&&manual.Work.Description=="手動の説明"&&manual.Work.Tags.Contains("手動タグ")&&!manual.Work.Tags.Contains("RPG")&&manual.Work.Tags.Contains("日本語"),"Automatic article application replaced manual fields or tag overrides");
            Check(after.ArticleUrl=="https://kimochi.info/manual-link"&&after.StoreUrl=="https://example.org/manual-store"&&after.Sources.Single(s=>s.Provider=="kimochi").Id==info.Sources.Single(s=>s.Provider=="kimochi").Id,"Retry changed provenance identity or manual links");
            using(var c=store.Open())
            {
                string job=(string)Store.Scalar(c,"SELECT id FROM Job WHERE kind='metadata' AND target=$target",null,("$target",work+"|"+url))!;
                await metadata.Retry(job);Check(metadata.Get(work).Error==null,"Cached metadata retry required a live fetch");
            }
        });
        await Test("ambiguous-article-does-not-block-extraction-or-guess-tags",async(store,receiver,id)=>
        {
            await receiver.ReceiveInBrowser(id,Write);
            foreach(string name in new[]{"first","second"})
            {
                string url="https://kimochi.info/owned-"+name;
                await AddArticle(store,id,new("kimochi",url,name,"",url,"",null,[name],null,null,url,"cached fixture"),false);
            }
            var pipeline=new DownloadPipeline(store);await pipeline.Reserve(id,true);var row=await pipeline.ProcessReservation(id);
            Check(row.State=="complete"&&new WorkMetadata(store).Get(row.WorkId!).Error?.Contains("複数") ==true&&new Catalog(store).Detail(row.WorkId!).Work.Tags.Length==0,"Ambiguous article was guessed or extraction was blocked");
        });
        foreach(string state in new[]{"needs-review","failed","cancelled","interrupted"})await Test("blocked-reservation-preserves-download-error-"+state,async(store,receiver,id)=>
        {
            using(var c=store.Open())Store.Exec(c,"UPDATE DownloadTransfer SET state=$state,fileName='old-file.rar',error='Controlled source failure' WHERE id=$id",null,("$state",state),("$id",id));
            var pipeline=new DownloadPipeline(store);await pipeline.Reserve(id,true);
            for(int attempt=0;attempt<2;attempt++)
            {
                try{await pipeline.ProcessReservation(id);throw new Exception("Failed download accepted");}catch(InvalidOperationException error){Check(error.Message.Contains("Controlled source failure"),"Download cause was hidden");}
                var row=pipeline.Reservation(id)!;Check(row.State=="needs-review"&&row.Error?.Contains("Controlled source failure")==true&&row.FileName=="old-file.rar"&&row.TransferState==state&&row.WorkId==null,"Failed download returned to waiting");
                using var c=store.Open();Check((string?)Store.Scalar(c,"SELECT phase FROM Job WHERE kind='download-reservation' AND target=$id",null,("$id",id))=="blocked-download","Job phase must show the blocked prerequisite");
            }
        });
        foreach(string mode in new[]{"html","empty","size-mismatch","total-mismatch","untrusted-response","executable","maximum"})await Test("reject-"+mode,async(store,receiver,id)=>
        {
            if(mode=="maximum")receiver.MaximumBytes=1;
            await Error(async()=>await receiver.ReceiveInBrowser(id,async(request,p,ct)=>
            {
                var result=await Write(request,p,ct);
                if(mode=="html"){await System.IO.File.WriteAllTextAsync(request.StagePath,"<!DOCTYPE html><html>verification</html>",ct);long n=new FileInfo(request.StagePath).Length;return result with{ReceivedBytes=n,TotalBytes=n};}
                if(mode=="empty"){await System.IO.File.WriteAllBytesAsync(request.StagePath,[],ct);return result with{ReceivedBytes=0,TotalBytes=0};}
                return mode switch{"size-mismatch"=>result with{ReceivedBytes=bytes.Length+1},"total-mismatch"=>result with{TotalBytes=bytes.Length+1},"untrusted-response"=>result with{ResponseUrl="https://example.org/advert.zip"},"executable"=>result with{FileName="advert.exe"},_=>result};
            }));
            Check(receiver.Get(id).State=="needs-review"&&receiver.Get(id).OutputPath==null&&System.IO.File.Exists(receiver.Get(id).StagePath),"Invalid file accepted or staging lost");
        });
        await Test("cancelled-browser-keeps-part-and-retries-separately",async(store,receiver,id)=>
        {
            string? first=null;await Error(async()=>await receiver.ReceiveInBrowser(id,async(request,_,_)=>{first=request.StagePath;await System.IO.File.WriteAllBytesAsync(first,[1,2,3]);throw new OperationCanceledException();}));
            Check(receiver.Get(id).State=="cancelled"&&System.IO.File.Exists(first),"Cancelled part lost");var result=await receiver.ReceiveInBrowser(id,Write);Check(result.State=="complete"&&result.StagePath!=first&&System.IO.File.ReadAllBytes(first!).SequenceEqual(new byte[]{1,2,3}),"Old partial was reused or lost");
        });
        await Test("restart-after-body-proof-uses-common-publisher",async(store,receiver,id)=>
        {
            using var cancel=new CancellationTokenSource();receiver.Boundary=name=>{if(name=="body-verified")cancel.Cancel();};await Error(async()=>await receiver.ReceiveInBrowser(id,Write,ct:cancel.Token));
            Check(receiver.Get(id).Phase=="body-verified","Proof checkpoint missing");receiver.Boundary=null;await receiver.Receive(id);Check(receiver.Get(id).State=="complete","Recovery required another browser");
        });
        await Test("tampered-saved-browser-file-is-rejected",async(store,receiver,id)=>
        {
            var row=await receiver.ReceiveInBrowser(id,Write);await System.IO.File.AppendAllTextAsync(row.OutputPath!,"changed");int calls=0;await Error(async()=>await receiver.ReceiveInBrowser(id,(_,_,_)=>{calls++;throw new Exception("Must not replace saved file");}));Check(calls==0&&receiver.Get(id).State=="needs-review","Saved content replaced");
        });
        await Test("changed-browser-directory-is-rejected",async(store,receiver,id)=>
        {
            await Error(async()=>await receiver.ReceiveInBrowser(id,async(request,p,ct)=>
            {
                var result=await Write(request,p,ct);string directory=Path.GetDirectoryName(request.StagePath)!,preserved=directory+"-preserved";
                if(!Path.GetFullPath(preserved).StartsWith(store.Root+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Owned fixture required");
                Directory.Move(directory,preserved);Directory.CreateDirectory(directory);await System.IO.File.WriteAllBytesAsync(request.StagePath,bytes,ct);return result;
            }));Check(receiver.Get(id).State=="needs-review"&&receiver.Get(id).OutputPath==null,"Replaced directory accepted");
        });
        await Test("selected-entry-continues-from-human-check-to-reservation",async(store,receiver,id)=>
        {
            string batch=await new DownloadPipeline(store).Create("https://kimochi.info/",new(2026,10,8),new(2026,10,9)),entry=Store.Id(),other=Store.Id();
            using(var c=store.Open())
            {
                foreach(string key in new[]{entry,other})Store.Exec(c,"INSERT INTO DownloadEntry(id,batchId,articleUrl,title,mirrorUrl,state,createdUtc,updatedUtc) VALUES($id,$batch,$article,'Fixture','https://kimochi.info/download/jp-work','needs-review',$now,$now)",null,("$id",key),("$batch",batch),("$article","https://kimochi.info/fixture-"+key),("$now",Store.Now()));
                Store.Exec(c,"UPDATE DownloadEntry SET mirrorResolved=$page,mirrorTransfer=$transfer WHERE id=$id",null,("$page",Page),("$transfer",id),("$id",entry));
                foreach(int stage in new[]{2,4})Store.Exec(c,"INSERT INTO DownloadStage VALUES($id,$stage,$state,NULL,$now)",null,("$id",entry),("$stage",stage),("$state",stage==2?"complete":"failed"),("$now",Store.Now()));
            }
            Func<string,CancellationToken,Task<DownloadArticle>> read=(_,_)=>throw new Exception("No refresh needed");
            Func<string,CancellationToken,Task<string>> resolve=(_,_)=>throw new HumanVerificationRequiredException(Page);
            Func<string,IProgress<TransferProgress>?,CancellationToken,Task<TransferRow>> receive=(_,_,_)=>throw new Exception("Browser session must handle the transfer");
            var pipeline=(DownloadPipeline)Activator.CreateInstance(typeof(DownloadPipeline),BindingFlags.Instance|BindingFlags.NonPublic,null,[store,read,resolve,receive],null)!;
            int browserCalls=0;pipeline.BrowserDownload=async(r,p,ct)=>{browserCalls++;return await Write(r,p,ct);};await pipeline.Reserve(id,true);
            string otherBefore=JsonSerializer.Serialize(pipeline.GetEntry(other));await pipeline.ContinueMirror(entry);var row=pipeline.GetEntry(entry);
            Check(browserCalls==1&&row.MirrorTransfer==id&&row.State=="complete"&&pipeline.Stages(entry).Where(s=>s.Stage is 6 or 7).All(s=>s.State=="complete")&&pipeline.Reservation(id)?.State=="complete","Entry/reservation did not complete");
            Check(JsonSerializer.Serialize(pipeline.GetEntry(other))==otherBefore&&pipeline.Stages(other).Length==0,"Another entry was started");
        });
        await Test("host-and-file-rules",(store,receiver,id)=>
        {
            Check(BrowserDownloadRules.IsWorkuploadPage(Page)&&BrowserDownloadRules.IsWorkuploadUrl(FileUrl),"Workupload rejected");
            foreach(string url in new[]{"http://workupload.com/file/test","https://workupload.com.evil.org/file/test","https://workupload.com:1234/file/test","https://user:secret@workupload.com/file/test","https://127.0.0.1/file/test","https://example.org/file/test"})Check(!BrowserDownloadRules.IsWorkuploadPage(url)&&!BrowserDownloadRules.IsWorkuploadUrl(url),"Untrusted URL accepted");return Task.CompletedTask;
        });
        await Test("browser-resolver-routes-file-page-without-http-probe",async(store,receiver,id)=>
        {
            // BrowserFixture is deliberately not a real file: an HTTP probe would fail here.
            var resolver=new KimochiDownloads(store);
            Check(await resolver.Resolve(Page,true)==Page,"Workupload did not reach the browser receiver");
            using var cancelled=new CancellationTokenSource();cancelled.Cancel();
            try{await resolver.Resolve(Page,true,cancelled.Token);throw new InvalidDataException("Cancelled browser route accepted");}
            catch(OperationCanceledException){}
        });
        await Test("automatic-start-keeps-file-identity-and-validates-host",async(store,receiver,id)=>
        {
            Check(BrowserDownloadRules.WorkuploadStartUrl(Page)=="https://workupload.com/start/BrowserFixture","Wrong start page");
            Check(BrowserDownloadRules.WorkuploadStartUrl("https://www.workupload.com/file/Ab123/?tracking=ignored#fragment")=="https://www.workupload.com/start/Ab123","Tracking data or trailing slash changed the file identity");
            foreach(string url in new[]{"http://workupload.com/file/test","https://workupload.com.evil.org/file/test","https://download.workupload.com/file/test","https://workupload.com:1234/file/test","https://user:secret@workupload.com/file/test","https://workupload.com/file/one/two","https://workupload.com/start/test"})
            {
                try{BrowserDownloadRules.WorkuploadStartUrl(url);throw new InvalidDataException("Untrusted start page accepted: "+url);}
                catch(ArgumentException){}
            }
            await Task.CompletedTask;
        });
        await System.IO.File.WriteAllTextAsync(Path.Combine(root,"results.json"),JsonSerializer.Serialize(new{scope="Synthetic browser callback with real file publication, SHA verification, SQLite transitions, cancellation/recovery and registration/extraction. No real site verification or archives fetched.",results},new JsonSerializerOptions{WriteIndented=true}));
        Console.WriteLine("Evidence: "+root);if(failures>0)throw new Exception(failures+" browser download checks failed.");
    }
    static void Check(bool value,string message){if(!value)throw new InvalidDataException(message);}
    static async Task<string> AddArticle(Store store,string transfer,MetadataDocument document,bool historicalOnly)
    {
        var pipeline=new DownloadPipeline(store);string batch=await pipeline.Create("https://kimochi.info/",new(2026,11,7),new(2026,11,8));string source=Store.Id(),entry=Store.Id();
        using var c=store.Open();using var t=c.BeginTransaction();
        Store.Exec(c,"INSERT INTO SourceRecord(id,workId,provider,url,fetchedUtc,raw,summary) VALUES($source,NULL,$provider,$url,'2026-11-07T00:00:00+00:00',$raw,$summary);INSERT INTO DownloadEntry(id,batchId,articleUrl,title,sourceId,mirrorTransfer,state,createdUtc,updatedUtc) VALUES($entry,$batch,$url,$title,$source,$transfer,'complete',$now,$now);INSERT INTO DownloadAttempt VALUES($entry,'mirror',$attempt,$now)",t,("$source",source),("$provider",document.Provider),("$url",document.Url),("$raw",JsonSerializer.Serialize(document)),("$summary",JsonSerializer.Serialize(document with{Raw=""})),("$entry",entry),("$batch",batch),("$title",document.Title),("$transfer",historicalOnly?null:transfer),("$attempt",transfer),("$now",Store.Now()));t.Commit();return source;
    }
    static async Task Error(Func<Task> action){try{await action();}catch(Exception){return;}throw new InvalidDataException("Expected failure");}
}
