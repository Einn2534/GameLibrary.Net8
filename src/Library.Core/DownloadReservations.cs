namespace Library.Core;

public record DownloadReservationRow(string TransferId,bool ExpandRequested,string State,string? ArtifactId,string? WorkId,string? Error,string UpdatedUtc)
{
    public string FileName {get;init;}="";
    public string TransferState {get;init;}="";
    public string DisplayState=>State=="waiting"&&TransferState=="complete"?"ready":State=="waiting"&&TransferState is not("queued" or "running")?"needs-review":State;
}
public sealed partial class DownloadPipeline
{
    public DownloadReservationRow? Reservation(string id)
    {
        using var c=store.Open();return Store.Read(c,"SELECT r.*,COALESCE(t.fileName,t.requestUrl),t.state FROM DownloadReservation r JOIN DownloadTransfer t ON t.id=r.transferId WHERE r.transferId=$id",ReadReservation,null,("$id",id)).SingleOrDefault();
    }
    public DownloadReservationRow[] Reservations()
    {
        using var c=store.Open();return Store.Read(c,"SELECT r.*,COALESCE(t.fileName,t.requestUrl),t.state FROM DownloadReservation r JOIN DownloadTransfer t ON t.id=r.transferId ORDER BY r.updatedUtc DESC LIMIT 500",ReadReservation).ToArray();
    }
    static DownloadReservationRow ReadReservation(Microsoft.Data.Sqlite.SqliteDataReader r)=>new(r.GetString(0),r.GetInt32(1)!=0,r.GetString(2),Nullable(r,3),Nullable(r,4),Nullable(r,5),r.GetString(6)){FileName=r.GetString(7),TransferState=r.GetString(8)};
    static string IncompleteDownload(TransferRow transfer)=>"ダウンロードが完了していないため登録・展開できません。ファイル取得キューで取得を再開してください。"+Environment.NewLine+(transfer.FileName??transfer.Id)+" · "+transfer.State+Environment.NewLine+transfer.Error;
    public async Task QueueRegistration(string id,CancellationToken ct=default)
    {
        await Reserve(id,false,true,ct);
        await Write((c,t)=>Store.Exec(c,"UPDATE DownloadReservation SET state='ready',updatedUtc=$now WHERE transferId=$id AND state IN('ready','waiting') AND EXISTS(SELECT 1 FROM DownloadTransfer WHERE id=$id AND state='complete');UPDATE Job SET state='queued',phase='queued-registration',updatedUtc=$now WHERE kind='download-reservation' AND target=$id AND EXISTS(SELECT 1 FROM DownloadReservation WHERE transferId=$id AND state='ready')",t,("$id",id),("$now",Store.Now())),ct);
    }
    public string? NextQueuedRegistration()
    {
        using var c=store.Open();return Store.Scalar(c,"SELECT r.transferId FROM DownloadReservation r JOIN DownloadTransfer t ON t.id=r.transferId JOIN Job j ON j.kind='download-reservation' AND j.target=r.transferId WHERE r.state='ready' AND t.state='complete' AND j.state='queued' AND j.phase='queued-registration' ORDER BY r.updatedUtc,r.transferId LIMIT 1") as string;
    }
    public async Task<DownloadReservationRow> RegisterDownload(string id,CancellationToken ct=default,bool registerOnly=false)
    {
        // Every completed download belongs in the library; extraction remains an explicit choice.
        // Preserve an existing request, including its extraction choice and retry history.
        await Reserve(id,false,true,ct);
        return await ProcessReservation(id,ct:ct,registerOnly:registerOnly);
    }
    public Task Reserve(string id,bool expand,CancellationToken ct=default)=>Reserve(id,expand,false,ct);
    async Task Reserve(string id,bool expand,bool onlyIfMissing,CancellationToken ct)
    {
        var transfer=new Downloads(store).Get(id);bool pending=transfer.State is "queued" or "running";string state=transfer.State=="complete"?"ready":pending?"waiting":"needs-review",phase=state=="ready"?"ready-to-register":pending?"waiting-download":"blocked-download";string? error=state=="needs-review"?IncompleteDownload(transfer):null;
        await Write((c,t)=>
        {
            if(onlyIfMissing&&Store.Scalar(c,"SELECT transferId FROM DownloadReservation WHERE transferId=$id",t,("$id",id))!=null)return;
            Store.Exec(c,"INSERT INTO DownloadReservation VALUES($id,$expand,$state,NULL,NULL,$error,$now) ON CONFLICT(transferId) DO UPDATE SET expandRequested=excluded.expandRequested,state=CASE WHEN DownloadReservation.state='running' THEN 'running' ELSE excluded.state END,error=CASE WHEN DownloadReservation.state='running' THEN DownloadReservation.error ELSE excluded.error END,updatedUtc=excluded.updatedUtc;INSERT INTO Job(id,kind,target,state,phase,error,updatedUtc) VALUES($job,'download-reservation',$id,$jobState,$phase,$error,$now) ON CONFLICT(kind,target) DO UPDATE SET state=CASE WHEN Job.state='running' THEN 'running' ELSE excluded.state END,phase=CASE WHEN Job.state='running' THEN Job.phase ELSE excluded.phase END,error=CASE WHEN Job.state='running' THEN Job.error ELSE excluded.error END,updatedUtc=excluded.updatedUtc",t,("$id",id),("$expand",expand?1:0),("$state",state),("$jobState",state=="needs-review"?state:"queued"),("$phase",phase),("$error",error),("$now",Store.Now()),("$job",Store.Id()));Tags.Audit(c,t,"download-reservation",id,new{expand});
        },ct);
    }
    async Task ReservationState(string id,string state,string phase,string? error=null,CancellationToken ct=default)=>await Write((c,t)=>Store.Exec(c,"UPDATE DownloadReservation SET state=$state,error=$error,updatedUtc=$now WHERE transferId=$id;UPDATE Job SET state=$state,phase=$phase,error=$error,updatedUtc=$now WHERE kind='download-reservation' AND target=$id",t,("$id",id),("$state",state),("$phase",phase),("$error",error),("$now",Store.Now())),ct);
    public async Task<DownloadReservationRow> ProcessReservation(string id,string password="",CancellationToken ct=default,bool registerOnly=false)
    {
        var gate=Gate("reservation|"+id);await gate.WaitAsync(ct);try
        {
            var request=Reservation(id)??throw new KeyNotFoundException("登録・展開予約がありません。");var receiver=new Downloads(store);var transfer=receiver.Get(id);
            if(transfer.State!="complete")
            {
                if(transfer.State is "queued" or "running"){await ReservationState(id,"waiting","waiting-download","ダウンロードの完了を待っています。ファイル取得キューで取得状況を確認してください。",ct);return Reservation(id)!;}
                string error=IncompleteDownload(transfer);await ReservationState(id,"needs-review","blocked-download",error,ct);throw new InvalidOperationException(error);
            }
            await ReservationState(id,"running","verifying-download",ct:ct);
            try
            {
                transfer=await receiver.Receive(id,ct:ct);ImportResult imported;
                using(var file=new Files.ReadProtection([transfer.OutputPath!],ct))
                {
                    if(await Files.Hash(transfer.OutputPath!,ct)!=transfer.Sha256)throw new InvalidDataException("予約した取得ファイルの内容が変わっています。");imported=await new Importer(store).Import(transfer.OutputPath!,password,ct);
                    using var check=store.Open();if((string?)Store.Scalar(check,"SELECT sha256 FROM Artifact WHERE id=$id",null,("$id",imported.ArtifactId))!=transfer.Sha256)throw new InvalidDataException("取得結果と登録保管物の内容証明が一致しません。");
                    await Write((c,t)=>Store.Exec(c,"UPDATE DownloadReservation SET artifactId=$artifact,workId=$work,updatedUtc=$now WHERE transferId=$id",t,("$artifact",imported.ArtifactId),("$work",imported.WorkId),("$now",Store.Now()),("$id",id)),ct);
                }
                WorkRegistered?.Invoke(imported.WorkId);
                await ApplyReservationMetadata(id,ct);
                WorkRegistered?.Invoke(imported.WorkId);
                Boundary?.Invoke("reservation-registered");request=Reservation(id)!;
                if(registerOnly&&request.ExpandRequested){await ReservationState(id,"ready","ready-to-expand",ct:ct);return Reservation(id)!;}
                if(request.ExpandRequested){await ReservationState(id,"running","expanding",ct:ct);await new Importer(store).Expand(imported.ArtifactId,password,ct);Boundary?.Invoke("reservation-expanded");}
                await ReservationState(id,"complete","committed",ct:ct);return Reservation(id)!;
            }
            catch(Exception e){await ReservationState(id,e is OperationCanceledException?"cancelled":"needs-review","retry",e.Message);throw;}
        }
        finally{gate.Release();}
    }
    public async Task<bool> ApplyReservationMetadata(string id,CancellationToken ct=default)
    {
        var reservation=Reservation(id)??throw new KeyNotFoundException("登録・展開予約がありません。");
        if(reservation.WorkId==null||reservation.ArtifactId==null)return false;
        string work=reservation.WorkId;
        try
        {
            string source;
            using(var c=store.Open())
            {
                work=Store.WorkId(c,work);var transfer=new Downloads(store).Get(id);
                string? artifactHash=Store.Scalar(c,"SELECT a.sha256 FROM Artifact a JOIN WorkArtifact wa ON wa.artifactId=a.id JOIN CanonicalWork cw ON cw.id=wa.workId WHERE a.id=$artifact AND cw.canonicalId=$work",null,("$artifact",reservation.ArtifactId),("$work",work)) as string;
                if(transfer.State!="complete"||transfer.Sha256==null||artifactHash!=transfer.Sha256)throw new InvalidDataException("取得結果と登録保管物の内容証明が一致しません。");
                var entries=Store.Read(c,"SELECT DISTINCT e.articleUrl,e.sourceId FROM DownloadEntry e LEFT JOIN DownloadAttempt a ON a.entryId=e.id WHERE e.primaryTransfer=$id OR e.mirrorTransfer=$id OR a.transferId=$id",r=>(Url:r.GetString(0),Source:Nullable(r,1)),null,("$id",id));
                if(entries.Count==0)return false;
                if(entries.Select(e=>KimochiDownloads.Source(e.Url).AbsoluteUri).Distinct(StringComparer.Ordinal).Count()!=1)throw new InvalidDataException("取得ファイルに対応する元記事が複数あります。作品情報を確認してください。");
                var candidates=entries.Where(e=>e.Source!=null).Select(e=>(Entry:e,Document:new WorkMetadata(store).SourceDocument(e.Source!))).ToArray();
                if(candidates.Length==0)return false;
                foreach(var candidate in candidates)
                    if(candidate.Document.Provider!="kimochi"||KimochiDownloads.Source(candidate.Document.Url).AbsoluteUri!=KimochiDownloads.Source(candidate.Entry.Url).AbsoluteUri||KimochiDownloads.Source(candidate.Document.ArticleUrl).AbsoluteUri!=KimochiDownloads.Source(candidate.Entry.Url).AbsoluteUri)throw new InvalidDataException("保存済み記事と取得項目の対応を確認できません。");
                // Repeated entries for one article may share the same completed file.
                source=candidates.OrderByDescending(x=>Store.Scalar(c,"SELECT fetchedUtc FROM SourceRecord WHERE id=$id",null,("$id",x.Entry.Source)) as string,StringComparer.Ordinal).First().Entry.Source!;
            }
            await new WorkMetadata(store).ApplyCachedSource(work,source,ct);
            await Write((c,t)=>Tags.Audit(c,t,"download-metadata-applied",id,new{work,source}),ct);return true;
        }
        catch(OperationCanceledException){throw;}
        catch(Exception error)
        {
            // Optional article enrichment must not prevent a verified archive from being extracted.
            await Write((c,t)=>{if(Store.WorkId(c,work,t)==work)Store.Exec(c,"INSERT OR IGNORE INTO WorkMetadata(workId) VALUES($work);UPDATE WorkMetadata SET error=$error WHERE workId=$work",t,("$work",work),("$error",error.Message));Tags.Audit(c,t,"download-metadata-needs-review",id,new{work,error=error.Message});});return false;
        }
    }
}
