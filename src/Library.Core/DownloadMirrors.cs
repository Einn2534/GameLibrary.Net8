using System.Net;
using System.Runtime.ExceptionServices;

namespace Library.Core;

public sealed partial class DownloadPipeline
{
    public async Task ContinueMirror(string id,IProgress<PipelineProgress>? progress=null,CancellationToken ct=default)
    {
        string batch=GetEntry(id).BatchId;var batchGate=Gate(batch);await batchGate.WaitAsync(ct);
        try
        {
            var entryGate=Gate(id);await entryGate.WaitAsync(ct);
            try
            {
                for(int stage=5;stage<=7;stage++)
                {
                    ct.ThrowIfCancellationRequested();await StageState(id,stage,"running",ct:ct);
                    try{string? skipped=await Perform(GetEntry(id),stage,progress,ct);await StageState(id,stage,skipped==null?"complete":"skipped",skipped,ct);}
                    catch(Exception error){await StageState(id,stage,error is OperationCanceledException?"cancelled":error is InvalidDataException or DownloadVerificationRequiredException?"needs-review":"failed",error.Message);throw;}
                }
            }
            finally{entryGate.Release();}
        }
        finally{batchGate.Release();}
    }

    public ArticleDownloadLink[] MirrorCandidates(string entry)
    {
        var row=GetEntry(entry);
        if(row.MirrorManual)return row.MirrorUrl==null?[]:[new("mirror","unspecified",row.MirrorUrl,"手動指定")];
        return KimochiDownloads.PreferredLinks(Links(entry).Select(l=>new ArticleDownloadLink(l.Channel,l.Platform,l.Url,l.Label)).ToArray(),"mirror");
    }

    async Task SelectMirrorCandidate(string entry,ArticleDownloadLink candidate,CancellationToken ct)
    {
        await Write((c,t)=>
        {
            int changed=Store.Exec(c,"UPDATE DownloadEntry SET mirrorUrl=$url,mirrorResolved=NULL,mirrorTransfer=NULL,updatedUtc=$now WHERE id=$id AND mirrorManual=0 AND mirrorUrl IS NOT $url",t,("$url",candidate.Url),("$id",entry),("$now",Store.Now()));
            if(changed>0)
            {
                Store.Exec(c,"UPDATE DownloadStage SET state='interrupted',error=$error,updatedUtc=$now WHERE entryId=$id AND stage IN (6,7)",t,("$id",entry),("$error","次の副配布先を確認します。"),("$now",Store.Now()));
                Tags.Audit(c,t,"download-mirror-selected",entry,new{candidate.Url,candidate.Label});
            }
        },ct);
    }

    async Task MirrorResult(string entry,int stage,ArticleDownloadLink candidate,Exception? error,CancellationToken ct)=>await Write((c,t)=>
        Tags.Audit(c,t,"download-mirror-candidate",entry,new{stage,candidate.Url,candidate.Label,state=error==null?"complete":"failed",error=error?.Message,transfer=Store.Scalar(c,"SELECT mirrorTransfer FROM DownloadEntry WHERE id=$id",t,("$id",entry))}),ct);

    async Task<string?> PerformMirrors(DownloadEntryRow entry,int stage,IProgress<PipelineProgress>? progress,CancellationToken ct)
    {
        if(await PrimaryComplete(entry,ct))return "主系統の保存ファイルを検証できたためミラーを実行しません。";
        // Reverify a saved mirror in place. A damaged local receipt is not a remote-host failure.
        if(entry.MirrorTransfer!=null&&new Downloads(store).Get(entry.MirrorTransfer).State=="complete")
        {
            if(stage==6){await receiveFile(entry.MirrorTransfer,null,ct);return "副配布先の保存ファイルを検証できたためリンク解析を省略します。";}
            return await PerformCore(entry,stage,progress,ct);
        }
        var failures=new List<(ArticleDownloadLink Link,Exception Error)>();bool multiple=false;
        for(int round=0;round<2;round++)
        {
            entry=GetEntry(entry.Id);var links=MirrorCandidates(entry.Id);
            // Old databases can contain a selected URL before article candidates were recorded.
            if(links.Length==0&&Links(entry.Id).Length==0&&entry.MirrorUrl!=null)links=[new("mirror","unspecified",entry.MirrorUrl,"ミラー")];
            if(links.Length==0)throw new InvalidDataException("副配布先を選択してください。言語・機種・版が異なる候補は自動選択しません。");
            multiple|=links.Length>1;
            // Resume the current host first; switching hosts must never reuse its partial file.
            links=links.OrderBy(l=>l.Url==entry.MirrorUrl?0:1).ToArray();
            bool expired=false;
            foreach(var candidate in links)
            {
                ct.ThrowIfCancellationRequested();await SelectMirrorCandidate(entry.Id,candidate,ct);
                progress?.Report(new(entry.BatchId,stage,entry.Id,"副配布先を確認します："+candidate.Label));
                bool resolving=stage==6;
                try
                {
                    var current=GetEntry(entry.Id);
                    if(stage==7&&(round>0||current.MirrorResolved==null))
                    {
                        resolving=true;await PerformCore(current,6,progress,ct);await StageState(entry.Id,6,"complete",ct:ct);resolving=false;
                    }
                    string? skipped=await PerformCore(GetEntry(entry.Id),stage,progress,ct);
                    await MirrorResult(entry.Id,stage,candidate,null,ct);return skipped;
                }
                catch(OperationCanceledException){if(resolving&&stage==7)await StageState(entry.Id,6,"cancelled");throw;}
                catch(Exception error)when(error is HttpRequestException or InvalidDataException or DownloadVerificationRequiredException)
                {
                    if(resolving&&stage==7)await StageState(entry.Id,6,error is InvalidDataException or DownloadVerificationRequiredException?"needs-review":"failed",error.Message,ct);
                    failures.Add((candidate,error));expired|=error is HttpRequestException{StatusCode:HttpStatusCode.NotFound or HttpStatusCode.Gone};
                    await MirrorResult(entry.Id,stage,candidate,error,ct);
                    progress?.Report(new(entry.BatchId,stage,entry.Id,candidate.Label+"："+error.Message));
                }
            }
            if(round>0||!expired)break;
            ct.ThrowIfCancellationRequested();progress?.Report(new(entry.BatchId,stage,entry.Id,"取得リンクが無効なため、記事情報を更新して一度だけ再試行します。"));
            await RefreshArticle(GetEntry(entry.Id),"mirror",ct);await StageState(entry.Id,2,"complete",ct:ct);
        }
        if(!multiple)ExceptionDispatchInfo.Capture(failures[^1].Error).Throw();
        throw new InvalidDataException("すべての副配布先で取得に失敗しました。\n"+string.Join("\n",failures.DistinctBy(f=>(f.Link.Label,f.Error.Message)).Select(f=>f.Link.Label+"："+f.Error.Message)));
    }
}
