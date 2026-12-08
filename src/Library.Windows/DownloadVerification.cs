using Library.Core;
using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Library.Windows;
public sealed partial class MainWindow
{
    async Task VerifyDownloadSelection(List<object> results)
    {
        bool timerWasRunning=jobTimer.IsEnabled;jobTimer.Stop();var pipeline=new DownloadPipeline(store);
        try
        {
            string a=await pipeline.Create("https://kimochi.info/",new(2026,10,1),new(2026,10,2)),b=await pipeline.Create("https://kimochi.info/",new(2026,10,3),new(2026,10,4));string a1=Store.Id(),b1=Store.Id(),b2=Store.Id();
            using(var c=store.Open())foreach(var(id,batch,title)in new[]{(a1,a,"owned A1"),(b1,b,"owned B1"),(b2,b,"owned B2")})Store.Exec(c,"INSERT INTO DownloadEntry(id,batchId,articleUrl,articleDate,title,state,createdUtc,updatedUtc) VALUES($id,$batch,$url,'2026-10-04',$title,'queued',$now,$now)",null,("$id",id),("$batch",batch),("$url","https://kimochi.info/owned-host-fixture/"+id),("$title",title),("$now",Store.Now()));
            Navigate("downloads");await RefreshDownloads();downloadBatches.SelectedItem=downloadBatches.Items.Cast<DownloadBatchRow>().Single(r=>r.Id==a);await RefreshDownloads();downloadEntries.SelectedItem=downloadEntries.Items.Cast<DownloadEntryRow>().Single(r=>r.Id==a1);
            var reached=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var resume=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            downloadRefreshBarrier=()=>{downloadRefreshBarrier=null;reached.TrySetResult();return resume.Task;};var stale=RefreshDownloads();
            try{await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));downloadBatches.SelectedItem=downloadBatches.Items.Cast<DownloadBatchRow>().Single(r=>r.Id==b);await RefreshDownloads();resume.TrySetResult();await stale;}
            finally{resume.TrySetResult();downloadRefreshBarrier=null;}
            if(downloadBatchId!=b||(downloadBatches.SelectedItem as DownloadBatchRow)?.Id!=b||downloadEntries.Items.Cast<DownloadEntryRow>().Any(r=>r.BatchId!=b)||downloadEntryDetails.Children.Count!=0)throw new InvalidDataException("Stale download read replaced the newer batch selection/details");
            results.Add(new{scenario="download-refresh-retains-new-batch-selection",passed=true,oldBatch=a,currentBatch=b,scope="Actual WPF SelectionChanged and real DB read with a controlled asynchronous pause; no HTTP fixture execution"});
            downloadEntries.SelectedItem=downloadEntries.Items.Cast<DownloadEntryRow>().Single(r=>r.Id==b1);reached=new(TaskCreationOptions.RunContinuationsAsynchronously);resume=new(TaskCreationOptions.RunContinuationsAsynchronously);
            downloadRefreshBarrier=()=>{downloadRefreshBarrier=null;reached.TrySetResult();return resume.Task;};stale=RefreshDownloads();
            try
            {
                await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));downloadEntries.SelectedItem=downloadEntries.Items.Cast<DownloadEntryRow>().Single(r=>r.Id==b2);
                var url=downloadEntryDetails.Children.OfType<TextBox>().Single();url.Text="https://example.org/owned-B2-file.bin";
                var confirm=downloadEntryDetails.Children.OfType<Button>().Single(button=>button.Content as string==UiText.T("取得リンクを手動確定"));confirm.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                var deadline=DateTime.UtcNow.AddSeconds(10);while(!pipeline.GetEntry(b2).PrimaryManual&&DateTime.UtcNow<deadline)await Task.Delay(15);
                while((operation!=null||downloadCancellation!=null)&&DateTime.UtcNow<deadline)await Task.Delay(15);await Dispatcher.InvokeAsync(()=>{},DispatcherPriority.ContextIdle);
                resume.TrySetResult();await stale;var saved=pipeline.GetEntry(b2);
                if(downloadEntryId!=b2||(downloadEntries.SelectedItem as DownloadEntryRow)?.Id!=b2||saved.PrimaryUrl!=url.Text||!saved.PrimaryManual||pipeline.GetEntry(b1).PrimaryManual||pipeline.GetEntry(b1).PrimaryUrl!=null||!downloadEntryDetails.Children.OfType<TextBlock>().Any(t=>t.Text=="owned B2"))throw new InvalidDataException("Pending download refresh reverted the new entry or manual link saved to the old entry");
                results.Add(new{scenario="download-refresh-manual-link-saves-new-entry-only",passed=true,oldEntry=b1,currentEntry=b2,savedUrl=saved.PrimaryUrl,manual=saved.PrimaryManual,scope="Actual WPF selection/button handler and real SQLite SelectLink; example.org URL is stored only, never fetched"});
            }
            finally{resume.TrySetResult();downloadRefreshBarrier=null;}
            await VerifyDownloadBatchMerge(results);
        }
        finally{downloadRefreshBarrier=null;if(timerWasRunning)jobTimer.Start();}
        await VerifyDownloadRegistration(results);
    }
    async Task VerifyDownloadBatchMerge(List<object> results)
    {
        const string source="https://kimochi.info/";
        const string article="https://kimochi.info/owned-merge-article";
        const string found="https://kimochi.info/owned-merge-discovery";
        const string unresolved="https://kimochi.info/owned-merge-unknown-date";
        string link="https://workupload.com/file/OwnedMergeFixture";
        var pipeline=new DownloadPipeline(store);
        var receiver=new Downloads(store);
        string saved=await receiver.Create(link);
        using var archive=new MemoryStream();
        using(var zip=new ZipArchive(archive,ZipArchiveMode.Create,true))
        {
            using var file=new StreamWriter(zip.CreateEntry("fixture.txt").Open());
            file.Write("Owned merge fixture.");
        }
        byte[] contentBytes=archive.ToArray();
        var transfer=await receiver.ReceiveInBrowser(saved,async(request,_,ct)=>
        {
            await File.WriteAllBytesAsync(request.StagePath,contentBytes,ct);
            return new("https://download.workupload.com/download/owned-merge.zip","owned-merge.zip",contentBytes.Length,contentBytes.Length);
        });
        string a=await pipeline.Create(source,new(2026,10,5),new(2026,10,6));
        string b=await pipeline.Create(source,new(2026,10,6),new(2026,10,7));
        string c=await pipeline.Create(source,new(2026,10,8),new(2026,10,8));
        string entry=Store.Id(),page=Store.Id(),now=Store.Now();
        using(var connection=store.Open())Store.Exec(connection,"""
            INSERT INTO DownloadEntry(id,batchId,articleUrl,articleDate,title,primaryUrl,primaryManual,primaryResolved,primaryTransfer,state,createdUtc,updatedUtc)
            VALUES($entry,$a,$article,'2026-10-06','Owned saved article',$link,1,$link,$transfer,'complete',$now,$now);
            INSERT INTO DownloadEntry(id,batchId,articleUrl,articleDate,title,state,createdUtc,updatedUtc)
            VALUES($duplicate,$b,$article,'2026-10-06','Owned duplicate article','queued',$now,$now);
            INSERT INTO DownloadLink VALUES($candidate,$entry,'primary','workupload',$link,'Owned link',1);
            INSERT INTO DownloadStage VALUES($entry,4,'complete',NULL,$now);
            INSERT INTO DownloadAttempt VALUES($entry,'primary',$transfer,$now);
            INSERT INTO DownloadPage VALUES($page,$c,$source,$source,'fixture',$now);
            INSERT INTO DownloadDiscovery VALUES($known,$c,$page,$found,'2026-10-08','Owned discovered article');
            INSERT INTO DownloadDiscovery VALUES($unknown,$c,$page,$unresolved,NULL,'Owned unknown date');
            UPDATE DownloadBatch SET crawlComplete=1,cursorUrl=NULL WHERE id IN ($a,$b);
            """,null,("$entry",entry),("$a",a),("$b",b),("$c",c),("$article",article),("$link",link),("$transfer",saved),
            ("$now",now),("$duplicate",Store.Id()),("$candidate",Store.Id()),("$page",page),("$source",source),("$known",Store.Id()),
            ("$found",found),("$unknown",Store.Id()),("$unresolved",unresolved));

        await RefreshDownloads();
        downloadBatches.SelectedItems.Clear();
        var originals=new[]{a,b,c};
        foreach(var batch in downloadBatches.Items.Cast<DownloadBatchRow>().Where(b=>originals.Contains(b.Id)))
            downloadBatches.SelectedItems.Add(batch);
        await RefreshDownloads();
        if(downloadBatches.SelectedItems.Count!=3)throw new InvalidDataException("Refreshing downloads cleared the merge selection.");
        await WorkflowClick("選択した期間を統合",()=>downloadBatches.SelectedItem is DownloadBatchRow row&&row.DateFrom=="2026-10-05"&&row.DateTo=="2026-10-08");
        string merged=downloadBatchId??throw new InvalidDataException("The merged batch was not selected.");
        await pipeline.Normalize(merged);
        var batchResult=pipeline.GetBatch(merged);
        var articles=pipeline.Entries(merged);
        var savedArticle=articles.Single(row=>row.ArticleUrl==article);
        if(batchResult.CrawlComplete||batchResult.CursorUrl!=source||articles.Length!=2||!articles.Any(row=>row.ArticleUrl==found)||
            pipeline.UnknownDates(merged)!=1||pipeline.UnknownDates(c)!=1||pipeline.EntryCount(a)!=1||pipeline.EntryCount(b)!=1||
            savedArticle.PrimaryTransfer!=saved||!savedArticle.PrimaryManual||savedArticle.PrimaryUrl!=link||
            pipeline.Links(savedArticle.Id).Single().Url!=link||pipeline.Stages(savedArticle.Id).Single().State!="complete"||
            transfer.OutputPath==null||!File.ReadAllBytes(transfer.OutputPath).SequenceEqual(contentBytes))
            throw new InvalidDataException("Merged dates, discovered articles, source pipelines or existing transfer were lost.");
        results.Add(new{scenario="download-merges-selected-ranges-through-wpf",passed=true,merged,originals,articleCount=articles.Length,transfer=saved});

        string complete=await pipeline.MergeBatches([a,b]);
        if(pipeline.GetBatch(complete) is not{CrawlComplete:true,CursorUrl:null})
            throw new InvalidDataException("Merging collected ranges scheduled a redundant crawl.");
        string gap=await pipeline.Create(source,new(2026,10,10),new(2026,10,10));
        string alternate=await pipeline.Create("https://kimochi.info/page/2/",new(2026,10,9),new(2026,10,9));
        int count=pipeline.Batches().Length;
        foreach(var other in new[]{gap,alternate})
        {
            try{await pipeline.MergeBatches([merged,other]);}
            catch(InvalidOperationException){continue;}
            throw new InvalidDataException("A gap or another download source was accepted.");
        }
        if(pipeline.Batches().Length!=count)throw new InvalidDataException("A rejected merge created a partial batch.");
        results.Add(new{scenario="download-merge-retains-collection-status-and-rejects-incompatible-dates",passed=true});
    }
    async Task VerifyDownloadRegistration(List<object> results)
    {
        var pipeline=new DownloadPipeline(store);var receiver=new Downloads(store);byte[] bytes;
        using(var memory=new MemoryStream())
        {
            using(var zip=new ZipArchive(memory,ZipArchiveMode.Create,true))
            {
                using var writer=new StreamWriter(zip.CreateEntry("game.exe").Open());writer.Write("Inert owned registration fixture; never executed.");
            }
            bytes=memory.ToArray();
        }
        string ready=await receiver.Create("https://workupload.com/file/UiReservationFixture");
        await receiver.ReceiveInBrowser(ready,async(request,_,ct)=>{await File.WriteAllBytesAsync(request.StagePath,bytes,ct);return new("https://download.workupload.com/download/owned-game.zip","owned-game.zip",bytes.Length,bytes.Length);});
        string failed=await receiver.Create("https://example.org/old-missing.rar");
        using(var c=store.Open())Store.Exec(c,"UPDATE DownloadTransfer SET state='needs-review',fileName='old-missing.rar',error='Controlled source missing' WHERE id=$id",null,("$id",failed));
        await pipeline.Reserve(failed,true);Navigate("downloads");await RefreshDownloads();
        string article="https://kimochi.info/owned-registration-article",source=Store.Id(),entry=Store.Id();
        string batch=await pipeline.Create("https://kimochi.info/",new(2026,11,7),new(2026,11,8));
        var realCover=await new WorkMetadata(store).ReadSource("https://store.steampowered.com/app/620/");
        store.OfficialTagReader=(url,_)=>Task.FromResult(new MetadataDocument("official-tags:steam",url,"Owned official store fixture","","",url,null,["Owned official attribute"],null,null,url,"owned official tag fixture"));
        var document=new MetadataDocument("kimochi",article,"取得元のゲーム名","元記事の説明",article,realCover.StoreUrl,realCover.ImageUrl,["Owned RPG"],null,null,article,"cached owned fixture");
        using(var c=store.Open())Store.Exec(c,"INSERT INTO SourceRecord(id,workId,provider,url,fetchedUtc,raw) VALUES($source,NULL,'kimochi',$url,$now,$raw);INSERT INTO DownloadEntry(id,batchId,articleUrl,title,sourceId,mirrorTransfer,state,createdUtc,updatedUtc) VALUES($entry,$batch,$url,$title,$source,$transfer,'complete',$now,$now)",null,("$source",source),("$url",article),("$now",Store.Now()),("$raw",System.Text.Json.JsonSerializer.Serialize(document)),("$entry",entry),("$batch",batch),("$title",document.Title),("$transfer",ready));
        Navigate("library");await InteractivePipeline().RegisterDownload(ready);await Refresh();
        var automatic=pipeline.Reservation(ready)!;
        if(automatic is not{State:"complete",ExpandRequested:false,WorkId:not null}||!works.Items.Cast<WorkRow>().Any(w=>w.Id==automatic.WorkId&&w.Title==document.Title))throw new InvalidDataException("Downloaded archive did not appear in the WPF library before extraction");
        using(var c=store.Open())if(Convert.ToInt32(Store.Scalar(c,"SELECT COUNT(*) FROM Materialization WHERE artifactId=$id",null,("$id",automatic.ArtifactId)))!=0)throw new InvalidDataException("Automatic registration unexpectedly extracted the archive");
        results.Add(new{scenario="download-auto-registers-in-library-before-extraction",passed=true,work=automatic.WorkId});
        if(!catalog.Detail(automatic.WorkId!).Work.Tags.Contains("Owned official attribute"))throw new InvalidDataException("Registration did not enrich official store tags");
        results.Add(new{scenario="registration-automatically-adds-official-store-tags",passed=true,scope="Real registration handler and SQLite; injected owned official-tag response."});
        await Open(automatic.WorkId!);var summary=detail.Children[0];
        if(!WorkflowTree(summary).OfType<Button>().Any(b=>b.Content as string==UiText.T("ゲームを展開"))||WorkflowTree(summary).OfType<Button>().Any(b=>b.Content as string==UiText.T("ゲームを起動")))throw new InvalidDataException("Unextracted game did not offer extraction instead of launch");
        await WorkflowClick("ゲームを展開",()=>selected?.Work.Id==automatic.WorkId&&selected.Installations.Length==1,summary);
        if(expansionProgressState.Last?.Phase!="complete"||expansionProgressState.Value!=100)throw new InvalidDataException("Actual extraction did not flush its final progress to the screen");
        if(WorkflowTree(detail.Children[0]).OfType<Button>().Any(b=>b.Content as string==UiText.T("ゲームを展開"))||!WorkflowTree(detail.Children[0]).OfType<Button>().Any(b=>b.Content as string==UiText.T("ゲームを起動")))throw new InvalidDataException("Extraction did not switch the summary action to launch");
        results.Add(new{scenario="game-summary-extracts-and-switches-to-launch",passed=true});
        Navigate("downloads");await RefreshDownloads();
        downloadTransfers.SelectedItem=downloadTransfers.Items.Cast<TransferRow>().Single(r=>r.Id==ready);
        await WorkflowClick("選択ファイルの登録・展開を予約",()=>(downloadReservations.SelectedItem as DownloadReservationRow)?.TransferId==ready);
        if((downloadReservations.SelectedItem as DownloadReservationRow)?.FileName!="owned-game.zip")throw new InvalidDataException("Reservation did not select the named ready file");
        results.Add(new{scenario="download-reservation-shows-file-name-and-selects-new-reservation",passed=true});
        downloadReservations.SelectedItem=downloadReservations.Items.Cast<DownloadReservationRow>().Single(r=>r.TransferId==failed);
        await WorkflowClick("選択した予約を実行・再試行",()=>pipeline.Reservation(failed)?.State=="needs-review"&&status.Text.StartsWith(UiText.T("失敗：")),expectFailure:true);
        if(!downloadReservationDetails.Text.Contains("old-missing.rar")||!downloadReservationDetails.Text.Contains("Controlled source missing")||pipeline.Reservation(ready)?.State!="ready")throw new InvalidDataException("Blocked reservation hid its cause or changed the other file");
        results.Add(new{scenario="download-failed-prerequisite-shows-wrapped-source-error",passed=true});
        downloadTransfers.SelectedItem=downloadTransfers.Items.Cast<TransferRow>().Single(r=>r.Id==ready);
        await WorkflowClick("選択ファイルを登録・展開",()=>screen=="library"&&selected?.Work.Kind=="game"&&selected.Installations.Length==1);
        var result=pipeline.Reservation(ready)!;
        if(result.State!="complete"||selected!.Work.Id!=result.WorkId||selected.Work.Title!=document.Title||!selected.Work.Tags.Contains("Owned RPG")||!File.Exists(Path.Combine(selected.Installations.Single().Root,"game.exe")))throw new InvalidDataException("Direct registration did not expand and open the selected work with article metadata");
        results.Add(new{scenario="download-ready-file-directly-registers-expands-and-opens-work",passed=true,scope="Actual WPF button handler, real ZIP/7-Zip, SQLite and owned inert exe bytes; never launches the file"});
        await VerifyWorkCards(result.WorkId!,results);
        await VerifyEncryptedGameExpansion(results);
    }
}
