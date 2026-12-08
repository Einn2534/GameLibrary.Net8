using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Text.Json;

namespace Library.Core;

public record DownloadBatchRow(string Id,string IndexUrl,string DateFrom,string DateTo,string? CursorUrl,bool CrawlComplete,string State,string? Error,string CreatedUtc,string UpdatedUtc);
public record DownloadEntryRow(string Id,string BatchId,string ArticleUrl,string? ArticleDate,string Title,string? SourceId,string? PrimaryUrl,string? MirrorUrl,bool PrimaryManual,bool MirrorManual,string? PrimaryResolved,string? MirrorResolved,string? PrimaryTransfer,string? MirrorTransfer,string State,string? Error);
public record DownloadLinkRow(string Id,string EntryId,string Channel,string Platform,string Url,string Label);
public record DownloadStageRow(string EntryId,int Stage,string State,string? Error,string UpdatedUtc);
public record PipelineProgress(string BatchId,int Stage,string? EntryId,string Message,TransferProgress? Transfer=null);
public record PipelineRunRequest(int StartStage=0,int EndStage=7,bool FailedOnly=false,int Pages=3);

public sealed partial class DownloadPipeline(Store store)
{
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string,SemaphoreSlim> Gates=new(StringComparer.OrdinalIgnoreCase);
    SemaphoreSlim Gate(string id)=>Gates.GetOrAdd(store.Root+"|"+id,_=>new(1,1));
    public static readonly string[] StageNames=["記事URL・日付の収集","期間選別・URLの重複排除","記事と主系統・ミラーの取得","主系統のリンク解析","主系統のダウンロード","主系統失敗分のミラー準備","ミラーのリンク解析","ミラーのダウンロード"];
    public Action<string>? Boundary{get;set;}
    public Action<string>? WorkRegistered{get;set;}
    public Func<string,CancellationToken,Task>? CompletedDownload{get;set;}
    public BrowserDownloadHandler? BrowserDownload {get;set;}
    async Task Write(Action<SqliteConnection,SqliteTransaction> action,CancellationToken ct=default)
    {
        await store.DownloadMutation.WaitAsync(ct);try{using var c=store.Open();using var t=c.BeginTransaction();action(c,t);t.Commit();}finally{store.DownloadMutation.Release();}
    }
    static string? Nullable(SqliteDataReader r,int i)=>r.IsDBNull(i)?null:r.GetString(i);
    static DownloadBatchRow Batch(SqliteDataReader r)=>new(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3),Nullable(r,4),r.GetInt32(5)!=0,r.GetString(6),Nullable(r,7),r.GetString(8),r.GetString(9));
    static DownloadEntryRow Entry(SqliteDataReader r)=>new(r.GetString(0),r.GetString(1),r.GetString(2),Nullable(r,3),r.GetString(4),Nullable(r,5),Nullable(r,6),Nullable(r,7),r.GetInt32(8)!=0,r.GetInt32(9)!=0,Nullable(r,10),Nullable(r,11),Nullable(r,12),Nullable(r,13),r.GetString(14),Nullable(r,15));
    public DownloadBatchRow GetBatch(string id){using var c=store.Open();return Store.Read(c,"SELECT * FROM DownloadBatch WHERE id=$id",Batch,null,("$id",id)).SingleOrDefault()??throw new KeyNotFoundException("取得工程がありません。");}
    public DownloadBatchRow[] Batches(){using var c=store.Open();return Store.Read(c,"SELECT * FROM DownloadBatch ORDER BY createdUtc DESC LIMIT 100",Batch).ToArray();}
    public DownloadEntryRow GetEntry(string id){using var c=store.Open();return Store.Read(c,"SELECT * FROM DownloadEntry WHERE id=$id",Entry,null,("$id",id)).SingleOrDefault()??throw new KeyNotFoundException("取得項目がありません。");}
    public DownloadEntryRow[] Entries(string batch,int offset=0,int limit=100)
    {
        if(offset<0||limit is <1 or >1000)throw new ArgumentOutOfRangeException(nameof(limit));using var c=store.Open();return Store.Read(c,"SELECT * FROM DownloadEntry WHERE batchId=$batch ORDER BY createdUtc,id LIMIT $limit OFFSET $offset",Entry,null,("$batch",batch),("$limit",limit),("$offset",offset)).ToArray();
    }
    public int EntryCount(string batch){using var c=store.Open();return Convert.ToInt32(Store.Scalar(c,"SELECT COUNT(*) FROM DownloadEntry WHERE batchId=$batch",null,("$batch",batch)));}
    public int SavedEntryCount(string batch)
    {
        using var c=store.Open();
        return Convert.ToInt32(Store.Scalar(c,"SELECT COUNT(*) FROM DownloadEntry e WHERE e.batchId=$batch AND EXISTS(SELECT 1 FROM DownloadTransfer t WHERE t.id IN(e.primaryTransfer,e.mirrorTransfer) AND t.state='complete')",null,("$batch",batch)));
    }
    const string SeenArticles="""
        WITH seen AS (
            SELECT url,articleDate,title,0 AS inherited,rowid AS position FROM DownloadDiscovery WHERE batchId=$batch
            UNION ALL
            SELECT url,NULLIF(articleDate,''),title,1,rowid FROM DownloadMergedDiscovery WHERE batchId=$batch
        )
        """;
    public int UnknownDates(string batch)
    {
        using var c=store.Open();
        return Convert.ToInt32(Store.Scalar(c,SeenArticles+"""
             SELECT COUNT(DISTINCT url) FROM seen a WHERE articleDate IS NULL
             AND NOT EXISTS(SELECT 1 FROM seen b WHERE b.url=a.url AND b.articleDate IS NOT NULL)
            """,null,("$batch",batch)));
    }
    public PipelineRunRequest LastRun(string batch){using var c=store.Open();string? json=Store.Scalar(c,"SELECT manifest FROM Job WHERE kind='download-pipeline' AND target=$id",null,("$id",batch)) as string;return json==null?new():JsonSerializer.Deserialize<PipelineRunRequest>(json)??new();}
    public DownloadLinkRow[] Links(string entry){using var c=store.Open();return Store.Read(c,"SELECT id,entryId,channel,platform,url,label FROM DownloadLink WHERE entryId=$id AND current=1 ORDER BY channel,platform,rowid",r=>new DownloadLinkRow(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetString(4),r.GetString(5)),null,("$id",entry)).ToArray();}
    public DownloadStageRow[] Stages(string entry){using var c=store.Open();return Store.Read(c,"SELECT * FROM DownloadStage WHERE entryId=$id ORDER BY stage",r=>new DownloadStageRow(r.GetString(0),r.GetInt32(1),r.GetString(2),Nullable(r,3),r.GetString(4)),null,("$id",entry)).ToArray();}
    public string[] FailedLinks(string batch)
    {
        using var c=store.Open();return Store.Read(c,"SELECT DISTINCT CASE WHEN s.stage<=4 THEN e.primaryUrl ELSE e.mirrorUrl END FROM DownloadEntry e JOIN DownloadStage s ON s.entryId=e.id WHERE e.batchId=$batch AND s.state IN('failed','needs-review','cancelled','interrupted')",r=>Nullable(r,0),null,("$batch",batch)).Where(s=>s!=null).Select(s=>s!).ToArray();
    }
    public async Task<string> Create(string indexUrl,DateOnly from,DateOnly to,CancellationToken ct=default)
    {
        if(from>to)throw new ArgumentException("開始日は終了日以前にしてください。");indexUrl=KimochiDownloads.Source(indexUrl).AbsoluteUri;string id=Store.Id();
        await Write((c,t)=>InsertBatch(c,t,id,indexUrl,from,to,false),ct);
        return id;
    }
    static void InsertBatch(SqliteConnection c,SqliteTransaction t,string id,string indexUrl,DateOnly from,DateOnly to,bool crawlComplete)
        =>Store.Exec(c,"""
            INSERT INTO DownloadBatch VALUES($id,$url,$from,$to,$cursor,$complete,'queued',NULL,$now,$now);
            INSERT INTO Job(id,kind,target,state,phase,manifest,updatedUtc)
            VALUES($job,'download-pipeline',$id,'queued','waiting',$manifest,$now);
            """,t,("$id",id),("$url",indexUrl),("$from",from.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture)),
            ("$to",to.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture)),("$cursor",crawlComplete?null:indexUrl),
            ("$complete",crawlComplete?1:0),("$now",Store.Now()),("$job",Store.Id()),("$manifest",JsonSerializer.Serialize(new{indexUrl,from,to})));
    async Task BatchState(string id,string state,int stage,string? error=null,CancellationToken ct=default)=>await Write((c,t)=>Store.Exec(c,"UPDATE DownloadBatch SET state=$state,error=$error,updatedUtc=$now WHERE id=$id;UPDATE Job SET state=$state,phase=$phase,error=$error,updatedUtc=$now WHERE kind='download-pipeline' AND target=$id",t,("$id",id),("$state",state),("$error",error),("$phase",stage.ToString(CultureInfo.InvariantCulture)),("$now",Store.Now())),ct);
    async Task StageState(string id,int stage,string state,string? error=null,CancellationToken ct=default)=>await Write((c,t)=>
    {
        Store.Exec(c,"INSERT INTO DownloadStage VALUES($id,$stage,$state,$error,$now) ON CONFLICT(entryId,stage) DO UPDATE SET state=excluded.state,error=excluded.error,updatedUtc=excluded.updatedUtc;UPDATE DownloadEntry SET state=$state,error=$error,updatedUtc=$now WHERE id=$id",t,("$id",id),("$stage",stage),("$state",state),("$error",error),("$now",Store.Now()));
        Tags.Audit(c,t,"download-stage",id,new{stage,state,error});
    },ct);
    public async Task Run(string batch,int startStage,int endStage,bool failedOnly=false,int pages=3,IProgress<PipelineProgress>? progress=null,CancellationToken ct=default)
    {
        if(startStage<0||endStage>7||startStage>endStage||pages is <1 or >100)throw new ArgumentException("工程は0〜7、1回の収集ページ数は1〜100です。");var gate=Gate(batch);await gate.WaitAsync(ct);int current=startStage;int errors=0;
        try
        {
            _ = GetBatch(batch);await Write((c,t)=>{Store.Exec(c,"UPDATE Job SET manifest=$manifest WHERE kind='download-pipeline' AND target=$id",t,("$manifest",JsonSerializer.Serialize(new PipelineRunRequest(startStage,endStage,failedOnly,pages))),("$id",batch));Tags.Audit(c,t,"download-run-range",batch,new{startStage,endStage,failedOnly,pages});},ct);await BatchState(batch,"running",current,ct:ct);
            for(current=startStage;current<=endStage;current++)
            {
                ct.ThrowIfCancellationRequested();await BatchState(batch,"running",current,ct:ct);progress?.Report(new(batch,current,null,StageNames[current]));
                if(current==0){await Crawl(batch,pages,progress,ct);continue;}
                if(current==1){await NormalizeCore(batch,ct);continue;}
                if(EntryCount(batch)==0)throw new InvalidOperationException("工程0・1で期間内の記事を用意してください。日付不明の記事は期間選別を保留します。");
                for(int offset=0;offset<EntryCount(batch);offset+=100)
                foreach(var entry in Entries(batch,offset))
                {
                    ct.ThrowIfCancellationRequested();var prior=Stages(entry.Id).SingleOrDefault(s=>s.Stage==current);
                    if(failedOnly&&(prior==null||prior.State is not("failed" or "needs-review" or "cancelled" or "interrupted")))continue;
                    if(!failedOnly&&prior?.State=="complete"&&current is not(2 or 4 or 7))continue;
                    var entryGate=Gate(entry.Id);await entryGate.WaitAsync(ct);
                    try
                    {
                        await StageState(entry.Id,current,"running",ct:ct);progress?.Report(new(batch,current,entry.Id,entry.Title));string? skipped=await Perform(GetEntry(entry.Id),current,progress,ct);await StageState(entry.Id,current,skipped==null?"complete":"skipped",skipped,ct);Boundary?.Invoke("stage-"+current);
                    }
                    catch(OperationCanceledException e){await StageState(entry.Id,current,"cancelled",e.Message);throw;}
                    catch(Exception e){errors++;await StageState(entry.Id,current,e is InvalidDataException or DownloadVerificationRequiredException?"needs-review":"failed",e.Message);progress?.Report(new(batch,current,entry.Id,e.Message));}
                    finally{entryGate.Release();}
                }
            }
            var row=GetBatch(batch);int unknown=UnknownDates(batch);using var proof=await VerifyCompleteEntries(batch,ct);bool allComplete=proof.AllComplete;
            bool unresolved=endStage>=4&&!allComplete;string state=errors>0||unknown>0||unresolved?"needs-review":!row.CrawlComplete&&startStage==0?"paused":endStage==7&&row.CrawlComplete&&allComplete?"complete":"range-complete";var messages=new List<string>();if(errors>0)messages.Add($"選択した工程で{errors}回の失敗・要確認を記録しました。");if(unresolved)messages.Add("記事情報または保存済みファイルを検証できない項目があります。項目別の工程を確認してください。");if(unknown>0)messages.Add($"日付不明の{unknown}記事は期間内と確認できず保留しています。");if(!row.CrawlComplete)messages.Add("一覧の収集は未完了です。保存した次ページから工程0を再開できます。");Boundary?.Invoke("batch-proof-ready");await FinishBatch(batch,state,endStage,messages.Count>0?string.Join(" ",messages):null,proof,ct);
        }
        catch(Exception e){await BatchState(batch,e is OperationCanceledException?"cancelled":e is InvalidDataException?"needs-review":"failed",Math.Min(current,7),e.Message);throw;}
        finally{gate.Release();}
    }
    async Task Crawl(string id,int pages,IProgress<PipelineProgress>? progress,CancellationToken ct)
    {
        for(int i=0;i<pages;i++)
        {
            var batch=GetBatch(id);if(batch.CrawlComplete)return;string url=batch.CursorUrl??throw new InvalidDataException("収集の次ページがありません。");using(var c=store.Open())if(Convert.ToInt32(Store.Scalar(c,"SELECT COUNT(*) FROM DownloadPage WHERE batchId=$id AND url=$url",null,("$id",id),("$url",url)))>0)throw new InvalidDataException("一覧の次ページが循環しています。");
            var page=await new KimochiDownloads(store).ReadIndex(url,ct);string pageId=Store.Id();bool dated=page.Articles.All(a=>a.Date!=null);bool descending=dated&&page.Articles.Zip(page.Articles.Skip(1)).All(pair=>pair.First.Date>=pair.Second.Date);
            string? previousOldest=null;using(var c=store.Open())
            {
                string? previous=Store.Scalar(c,"SELECT id FROM DownloadPage WHERE batchId=$id ORDER BY rowid DESC LIMIT 1",null,("$id",id)) as string;
                if(previous!=null){var old=Store.Read(c,"SELECT url,articleDate FROM DownloadDiscovery WHERE pageId=$page ORDER BY rowid",r=>new{Url=r.GetString(0),Date=Nullable(r,1)},null,("$page",previous));if(old.Select(a=>a.Url).SequenceEqual(page.Articles.Select(a=>a.Url)))throw new InvalidDataException("次ページが同じ記事一覧を返しました。収集を進めず、取得元と一覧URLを確認してください。");if(old.All(a=>a.Date!=null))previousOldest=old.Min(a=>a.Date);}
            }
            bool periodBoundary=page.NewestFirst&&descending&&string.CompareOrdinal(page.Articles.Max(a=>a.Date)!.Value.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture),batch.DateFrom)<0;
            if(periodBoundary&&previousOldest!=null&&string.CompareOrdinal(page.Articles.Max(a=>a.Date)!.Value.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture),previousOldest)>0)throw new InvalidDataException("記事一覧の日付順がページ間で変わっています。期間の収集完了を確定できません。");
            await Write((c,t)=>
            {
                Store.Exec(c,"INSERT INTO DownloadPage VALUES($page,$batch,$url,$response,$raw,$now)",t,("$page",pageId),("$batch",id),("$url",url),("$response",page.ResponseUrl),("$raw",page.Raw),("$now",Store.Now()));
                foreach(var article in page.Articles)Store.Exec(c,"INSERT INTO DownloadDiscovery VALUES($id,$batch,$page,$url,$date,$title)",t,("$id",Store.Id()),("$batch",id),("$page",pageId),("$url",article.Url),("$date",article.Date?.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture)),("$title",article.Title));
                Store.Exec(c,"UPDATE DownloadBatch SET cursorUrl=$next,crawlComplete=$complete,updatedUtc=$now WHERE id=$id",t,("$next",page.Next),("$complete",page.Next==null||periodBoundary?1:0),("$now",Store.Now()),("$id",id));Tags.Audit(c,t,"download-crawl-page",id,new{pageId,url,page.ResponseUrl,articles=page.Articles.Length,page.Next,page.Scope,page.NewestFirst,dated,descending,periodBoundary,previousOldest});
            },ct);progress?.Report(new(id,0,null,$"{url}：{page.Articles.Length}記事を保存"));Boundary?.Invoke("crawl-page");
        }
    }
    public async Task Normalize(string batch,CancellationToken ct=default){var gate=Gate(batch);await gate.WaitAsync(ct);try{await NormalizeCore(batch,ct);}finally{gate.Release();}}
    async Task NormalizeCore(string batch,CancellationToken ct)
    {
        var b=GetBatch(batch);
        await Write((c,t)=>NormalizeEntries(c,t,b.Id,b.DateFrom,b.DateTo,ct),ct);
    }
    static void NormalizeEntries(SqliteConnection c,SqliteTransaction t,string batch,string dateFrom,string dateTo,CancellationToken ct)
    {
        var rows=Store.Read(c,SeenArticles+" SELECT url,articleDate,title FROM seen ORDER BY inherited,position",
            r=>new{Url=r.GetString(0),Date=Nullable(r,1),Title=r.GetString(2)},t,("$batch",batch));
        int unknown=0;
        foreach(var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            if(row.Date==null){unknown++;continue;}if(string.CompareOrdinal(row.Date,dateFrom)<0||string.CompareOrdinal(row.Date,dateTo)>0)continue;var uri=DownloadHttp.PublicUrl(row.Url);var normalized=new UriBuilder(uri){Fragment=""}.Uri.AbsoluteUri;
            Store.Exec(c,"INSERT OR IGNORE INTO DownloadEntry(id,batchId,articleUrl,articleDate,title,state,createdUtc,updatedUtc) VALUES($id,$batch,$url,$date,$title,'queued',$now,$now)",t,("$id",Store.Id()),("$batch",batch),("$url",normalized),("$date",row.Date),("$title",row.Title),("$now",Store.Now()));
        }
        Tags.Audit(c,t,"download-date-selection",batch,new{DateFrom=dateFrom,DateTo=dateTo,unknownDateExcluded=unknown,discovered=rows.Count});
    }
    public async Task SelectLink(string entry,string channel,string url,CancellationToken ct=default)
    {
        if(channel is not("primary" or "mirror"))throw new ArgumentException("主系統またはミラーを指定してください。");url=DownloadHttp.PublicUrl(url).AbsoluteUri;string batch=GetEntry(entry).BatchId;var batchGate=Gate(batch);await batchGate.WaitAsync(ct);try{var gate=Gate(entry);await gate.WaitAsync(ct);try{await Write((c,t)=>{string field=channel=="primary"?"primary":"mirror";Store.Exec(c,$"UPDATE DownloadEntry SET {field}Url=$url,{field}Manual=1,{field}Resolved=NULL,{field}Transfer=NULL,state='queued',error=NULL,updatedUtc=$now WHERE id=$id;DELETE FROM DownloadStage WHERE entryId=$id AND stage IN ({(channel=="primary"?"3,4,5,6,7":"5,6,7")});UPDATE DownloadBatch SET state='queued',error=NULL,updatedUtc=$now WHERE id=$batch;UPDATE Job SET state='queued',error=NULL,updatedUtc=$now WHERE kind='download-pipeline' AND target=$batch",t,("$url",url),("$now",Store.Now()),("$id",entry),("$batch",batch));Tags.Audit(c,t,"download-manual-link",entry,new{channel,url});},ct);}finally{gate.Release();}}finally{batchGate.Release();}
    }
    sealed class CompletionProof:IDisposable
    {
        internal bool AllComplete=true;
        internal readonly Dictionary<string,Downloads.CompletedReceipt> Receipts=[];
        public void Dispose(){foreach(var receipt in Receipts.Values)receipt.Dispose();}
    }
    async Task FinishBatch(string batch,string state,int stage,string? error,CompletionProof proof,CancellationToken ct)
    {
        // File leases prevent writes while hashing; only the final DB comparison needs the writer gate.
        foreach(var receipt in proof.Receipts.Values)await receipt.Reverify(ct);
        await store.DownloadMutation.WaitAsync(ct);
        try
        {
            // Hold all selected file leases across the DB wait and compare the receipt again in the transaction.
            using var c=store.Open();using var t=c.BeginTransaction();
            if(proof.Receipts.Values.Any(receipt=>!receipt.MatchesDatabase(c,t)))throw new InvalidDataException("保存結果の容量・ハッシュ記録が一致しません。");
            Store.Exec(c,"UPDATE DownloadBatch SET state=$state,error=$error,updatedUtc=$now WHERE id=$id;UPDATE Job SET state=$state,phase=$phase,error=$error,updatedUtc=$now WHERE kind='download-pipeline' AND target=$id",t,("$id",batch),("$state",state),("$error",error),("$phase",stage.ToString(CultureInfo.InvariantCulture)),("$now",Store.Now()));t.Commit();
        }
        finally{store.DownloadMutation.Release();}
    }
    async Task<CompletionProof> VerifyCompleteEntries(string batch,CancellationToken ct)
    {
        var proof=new CompletionProof();try
        {
        for(int offset=0;offset<EntryCount(batch);offset+=100)foreach(var entry in Entries(batch,offset))
        {
            ct.ThrowIfCancellationRequested();if(!Stages(entry.Id).Any(s=>s.Stage==2&&s.State=="complete")){proof.AllComplete=false;continue;}bool verified=false;
            foreach(var channel in new[]{(Stage:4,Id:entry.PrimaryTransfer),(Stage:7,Id:entry.MirrorTransfer)})
            {
                if(channel.Id==null)continue;var receiver=new Downloads(store);if(receiver.Get(channel.Id).State!="complete")continue;
                try{await receiver.Receive(channel.Id,ct:ct);if(!proof.Receipts.ContainsKey(channel.Id))proof.Receipts.Add(channel.Id,await receiver.ProtectCompletedOutput(channel.Id,ct));verified=true;}catch(Exception error)when(error is IOException or InvalidDataException){await StageState(entry.Id,channel.Stage,"needs-review","保存済み取得ファイルを検証できません："+error.Message);}
            }
            if(!verified)proof.AllComplete=false;
        }
        return proof;
        }catch{proof.Dispose();throw;}
    }
    public async Task Recover(CancellationToken ct=default)=>await Write((c,t)=>Store.Exec(c,"UPDATE DownloadBatch SET state='interrupted',error='工程が中断しました。収集位置と項目別の工程を保持しています。' WHERE state='running';UPDATE DownloadEntry SET state='interrupted' WHERE state='running';UPDATE DownloadStage SET state='interrupted',error='工程の実行が中断しました。' WHERE state='running';UPDATE DownloadReservation SET state='interrupted',error='登録・展開が中断しました。' WHERE state='running';UPDATE Job SET state='interrupted',error='処理が中断しました。保存記録から再試行できます。',updatedUtc=$now WHERE kind IN('download-pipeline','download-reservation') AND state='running'",t,("$now",Store.Now())),ct);
}
