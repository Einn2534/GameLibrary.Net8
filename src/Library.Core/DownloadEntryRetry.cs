namespace Library.Core;

public sealed class DownloadEntryDeferredException : Exception
{
    internal const string Reason="この作品の取得を保留しました。後で再開できます。";
    public DownloadEntryDeferredException():base(Reason){}
}

public sealed partial class DownloadPipeline
{
    public async Task ContinueEntry(string id,string channel,Func<string,string,string?,CancellationToken,Task<string>> confirmGateway,IProgress<PipelineProgress>? progress=null,CancellationToken ct=default)
    {
        ArgumentNullException.ThrowIfNull(confirmGateway);
        if(channel is not ("primary" or "mirror"))throw new ArgumentException("主系統またはミラーを指定してください。",nameof(channel));
        string batch=GetEntry(id).BatchId;
        var batchGate=Gate(batch);
        await batchGate.WaitAsync(ct);
        try
        {
            int stage=channel=="primary"?3:5;
            await BatchState(batch,"running",stage,ct:ct);
            try
            {
                stage=await RetrySelectedEntry(id,channel=="primary",confirmGateway,progress,ct);
                await FinishEntryRetry(batch,stage,ct);
            }
            catch(Exception error){await BatchState(batch,"needs-review",stage,error.Message);throw;}
        }
        finally{batchGate.Release();}
    }

    public async Task<string> ContinuePending(string batch,Func<string,string,string?,CancellationToken,Task<string>> confirmGateway,IProgress<PipelineProgress>? progress=null,CancellationToken ct=default)
    {
        ArgumentNullException.ThrowIfNull(confirmGateway);
        var batchGate=Gate(batch);
        await batchGate.WaitAsync(ct);
        try
        {
            var receiver=new Downloads(store);
            int total=EntryCount(batch),position=0,newlySaved=0,awaitingChoice=0,failed=0,deferred=0,stage=3;
            var state=GetBatch(batch).State;
            if(total==0||state=="complete"&&SavedEntryCount(batch)==total)
            {
                string summary=$"保存済み {total}/{total}件。";
                progress?.Report(new(batch,stage,null,summary));
                return summary;
            }
            await BatchState(batch,"running",stage,ct:ct);
            try
            {
                for(int offset=0;offset<total;offset+=100)
                foreach(var entry in Entries(batch,offset))
                {
                    ct.ThrowIfCancellationRequested();
                    position++;
                    if(entry.PrimaryTransfer!=null&&receiver.Get(entry.PrimaryTransfer).State=="complete"||
                        entry.MirrorTransfer!=null&&receiver.Get(entry.MirrorTransfer).State=="complete")continue;
                    var stages=Stages(entry.Id);
                    if(!stages.Any(s=>s.Stage==2&&s.State=="complete"))continue;
                    static bool Pending(DownloadStageRow s)=>s.State is "failed" or "needs-review" or "cancelled" or "interrupted";
                    bool primaryPending=stages.Any(s=>s.Stage is 3 or 4&&Pending(s));
                    bool mirrorPending=stages.Any(s=>s.Stage is >=5 and <=7&&Pending(s));
                    // Saving a manual selection clears that channel's old stages and queues the entry.
                    bool newPrimary=entry.State=="queued"&&entry.PrimaryManual&&!stages.Any(s=>s.Stage==3);
                    bool newMirror=entry.State=="queued"&&entry.MirrorManual&&!stages.Any(s=>s.Stage==6);
                    if(!primaryPending&&!mirrorPending&&!newPrimary&&!newMirror)continue;
                    if(entry.PrimaryUrl==null&&entry.MirrorUrl==null){awaitingChoice++;continue;}
                    bool tried=false,unresolved=false;
                    foreach(bool primary in RetryOrder(entry,stages,newMirror&&!newPrimary))
                    {
                        if(primary?(entry.PrimaryUrl==null||!primaryPending&&!newPrimary&&!tried):
                            (entry.MirrorUrl==null||!mirrorPending&&!newMirror&&!tried&&entry.PrimaryUrl!=null))continue;
                        ct.ThrowIfCancellationRequested();
                        tried=true;
                        stage=primary?3:5;
                        progress?.Report(new(batch,stage,entry.Id,$"{position}/{total}件目「{entry.Title}」の{(primary?"主系統":"ミラー")}を確認します。"));
                        try
                        {
                            stage=await RetrySelectedEntry(entry.Id,primary,confirmGateway,progress,ct);
                            newlySaved++;unresolved=false;break;
                        }
                        catch(DownloadEntryDeferredException deferredEntry)
                        {
                            ct.ThrowIfCancellationRequested();
                            progress?.Report(new(batch,primary?3:6,entry.Id,deferredEntry.Message));
                            deferred++;unresolved=false;break;
                        }
                        catch(Exception error)when(error is HttpRequestException or InvalidDataException or DownloadVerificationRequiredException||error.GetType()==typeof(ArgumentException))
                        {
                            unresolved=true;
                            progress?.Report(new(batch,stage,entry.Id,entry.Title+"："+error.Message));
                        }
                    }
                    if(unresolved)failed++;
                }
                await FinishEntryRetry(batch,stage,ct);
                string deferredCount=deferred>0?$"保留 {deferred}件、":"";
                string summary=$"保存済み {SavedEntryCount(batch)}/{total}件（今回 {newlySaved}件）。リンク選択待ち {awaitingChoice}件、{deferredCount}再試行後も要確認 {failed}件。";
                progress?.Report(new(batch,stage,null,summary));
                return summary;
            }
            catch(Exception error){await BatchState(batch,"needs-review",stage,error.Message);throw;}
        }
        finally{batchGate.Release();}
    }

    bool[] RetryOrder(DownloadEntryRow entry,DownloadStageRow[] stages,bool newMirror)
    {
        var primary=stages.Where(s=>s.Stage is 3 or 4).MaxBy(s=>s.UpdatedUtc,StringComparer.Ordinal);
        var mirror=stages.Where(s=>s.Stage is 6 or 7).MaxBy(s=>s.UpdatedUtc,StringComparer.Ordinal);
        if(entry.MirrorUrl!=null&&mirror!=null&&
            (mirror.State is "cancelled" or "interrupted"||mirror.Error==DownloadEntryDeferredException.Reason)&&
            string.CompareOrdinal(mirror.UpdatedUtc,primary?.UpdatedUtc)>=0)
        {
            // Continue a paused mirror without revisiting a known-failed primary.
            if(primary?.State=="failed")return [false];
            if(mirror.Error==DownloadEntryDeferredException.Reason||RequiresGatewayConfirmation(stages,3))return [false,true];
        }
        return newMirror||PreferSelectedMirror(entry,stages)?[false,true]:[true,false];
    }

    static bool RequiresGatewayConfirmation(DownloadStageRow[] stages,int stage)=>
        stages.Any(s=>s.Stage==stage&&s.State=="needs-review"&&s.Error==GatewayVerificationRequiredException.ConfirmationMessage);

    bool PreferSelectedMirror(DownloadEntryRow entry,DownloadStageRow[] stages)
    {
        if(entry.PrimaryManual||entry.MirrorManual||entry.PrimaryTransfer!=null||entry.MirrorTransfer!=null||
            entry.PrimaryResolved!=null||entry.MirrorResolved!=null||entry.PrimaryUrl==null||entry.MirrorUrl==null||
            !GatewayDownloadRules.IsGatewayPage(entry.PrimaryUrl)||!GatewayDownloadRules.IsGatewayPage(entry.MirrorUrl)||
            !RequiresGatewayConfirmation(stages,3)||!RequiresGatewayConfirmation(stages,6))return false;

        var links=Links(entry.Id);
        var primary=links.Where(l=>l.Channel=="primary"&&l.Url==entry.PrimaryUrl).ToArray();
        var mirror=links.Where(l=>l.Channel=="mirror"&&l.Url==entry.MirrorUrl).ToArray();
        if(primary.Length!=1||mirror.Length!=1||primary[0].Platform!=mirror[0].Platform)return false;
        static string? Edition(string label)
        {
            int separator=label.LastIndexOf(" — ",StringComparison.Ordinal);
            return separator>0?label[..separator].Trim():null;
        }
        string? edition=Edition(primary[0].Label);
        return !string.IsNullOrEmpty(edition)&&edition==Edition(mirror[0].Label)&&
            GatewayDownloadRules.ExpectedProviderHost(primary[0].Label)=="drive.google.com"&&
            GatewayDownloadRules.ExpectedProviderHost(mirror[0].Label) is "workupload.com" or "mediafire.com";
    }

    async Task<int> RetrySelectedEntry(string id,bool primary,Func<string,string,string?,CancellationToken,Task<string>> confirmGateway,IProgress<PipelineProgress>? progress,CancellationToken ct)
    {
        var entryGate=Gate(id);
        await entryGate.WaitAsync(ct);
        try{return await RetryChannel(GetEntry(id),primary,confirmGateway,progress,ct);}
        finally{entryGate.Release();}
    }

    async Task<int> RetryChannel(DownloadEntryRow entry,bool primary,Func<string,string,string?,CancellationToken,Task<string>> confirmGateway,IProgress<PipelineProgress>? progress,CancellationToken ct)
    {
        int stage=primary?3:5;
        int last=primary?4:7;
        int? activeStage=null;
        var receiver=new Downloads(store);
        try
        {
            // Reuse either channel's verified file, even when retry was requested on the other channel.
            foreach(var existing in new[]{(Id:entry.PrimaryTransfer,Stage:4),(Id:entry.MirrorTransfer,Stage:7)})
            {
                if(existing.Id==null||receiver.Get(existing.Id).State!="complete")continue;
                stage=existing.Stage;
                activeStage=stage;
                await receiver.Receive(existing.Id,ct:ct);
                await StageState(entry.Id,stage,"complete",ct:ct);
                activeStage=null;
                return stage;
            }
            string? resolved=primary?entry.PrimaryResolved:entry.MirrorResolved;
            string? transfer=primary?entry.PrimaryTransfer:entry.MirrorTransfer;
            // If the user stopped after link resolution, resume the existing transfer.
            if(resolved!=null&&Stages(entry.Id).Any(s=>s.Stage==last-1&&s.State=="complete")&&
                (transfer==null||receiver.Get(transfer).State is "queued" or "paused" or "cancelled" or "interrupted"))
                stage=last;
            for(;stage<=last;stage++)
            {
                ct.ThrowIfCancellationRequested();
                activeStage=stage;
                await StageState(entry.Id,stage,"running",ct:ct);
                progress?.Report(new(entry.BatchId,stage,entry.Id,StageNames[stage]));
                // A single user selection never walks the list of automatic mirror alternatives.
                string? skipped=await PerformCore(GetEntry(entry.Id),stage,progress,ct,confirmGateway);
                await StageState(entry.Id,stage,skipped==null?"complete":"skipped",skipped,ct);
                activeStage=null;
            }
            return last;
        }
        catch(Exception error)
        {
            if(activeStage.HasValue)
            {
                string state=error is OperationCanceledException?"cancelled":error is InvalidDataException or DownloadVerificationRequiredException or DownloadEntryDeferredException?"needs-review":"failed";
                await StageState(entry.Id,activeStage.Value,state,error.Message);
            }
            throw;
        }
    }

    async Task FinishEntryRetry(string batch,int stage,CancellationToken ct)
    {
        if(SavedEntryCount(batch)<EntryCount(batch))
        {
            await BatchState(batch,"needs-review",stage,"未保存の項目があります。項目別の工程を確認してください。",ct);
            return;
        }
        bool crawlComplete=GetBatch(batch).CrawlComplete;
        using var proof=await VerifyCompleteEntries(batch,ct);
        bool complete=proof.AllComplete&&crawlComplete&&UnknownDates(batch)==0;
        await FinishBatch(batch,complete?"complete":"needs-review",stage,complete?null:"記事の収集・期間選別、または保存結果を確認してください。",proof,ct);
    }
}
