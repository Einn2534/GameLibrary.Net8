using System.Net;
using System.Text.Json;

namespace Library.Core;

public sealed partial class DownloadPipeline
{
    readonly Func<string,CancellationToken,Task<DownloadArticle>> readArticle=new KimochiDownloads(store).ReadArticle;
    readonly Func<string,CancellationToken,Task<string>>? resolveLink;
    readonly Func<string,IProgress<TransferProgress>?,CancellationToken,Task<TransferRow>> receiveFile=new Downloads(store).Receive;

    internal DownloadPipeline(Store store,Func<string,CancellationToken,Task<DownloadArticle>> readArticle,Func<string,CancellationToken,Task<string>> resolveLink,Func<string,IProgress<TransferProgress>?,CancellationToken,Task<TransferRow>> receiveFile):this(store)
    {this.readArticle=readArticle;this.resolveLink=resolveLink;this.receiveFile=receiveFile;}

    async Task<string?> Perform(DownloadEntryRow entry,int stage,IProgress<PipelineProgress>? progress,CancellationToken ct)
    {
        if(stage is 6 or 7&&!entry.MirrorManual)return await PerformMirrors(entry,stage,progress,ct);
        return await PerformWithRefresh(entry,stage,progress,ct);
    }

    async Task<string?> PerformWithRefresh(DownloadEntryRow entry,int stage,IProgress<PipelineProgress>? progress,CancellationToken ct)
    {
        try{return await PerformCore(entry,stage,progress,ct);}
        catch(HttpRequestException error)when(error.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone&&stage is 3 or 4 or 6 or 7&&!(stage<=4?entry.PrimaryManual:entry.MirrorManual))
        {
            ct.ThrowIfCancellationRequested();string channel=stage<=4?"primary":"mirror";
            progress?.Report(new(entry.BatchId,stage,entry.Id,"取得リンクが無効なため、記事情報を更新して一度だけ再試行します。"));
            await RefreshArticle(GetEntry(entry.Id),channel,ct);
            await StageState(entry.Id,2,"complete",ct:ct);
            if(stage is 4 or 7)
            {
                int resolution=stage==4?3:6;
                // Re-resolve even if the article returned the same gateway URL: its destination can change.
                try{await PerformCore(GetEntry(entry.Id),resolution,progress,ct);await StageState(entry.Id,resolution,"complete",ct:ct);}
                catch(OperationCanceledException){await StageState(entry.Id,resolution,"cancelled");throw;}
                catch(Exception e){await StageState(entry.Id,resolution,e is InvalidDataException or DownloadVerificationRequiredException?"needs-review":"failed",e.Message);throw;}
            }
            // Deliberately call the core, not this wrapper: a second 404/410 ends the attempt.
            return await PerformCore(GetEntry(entry.Id),stage,progress,ct);
        }
    }

    async Task RefreshArticle(DownloadEntryRow entry,string? onlyChannel,CancellationToken ct)
    {
        var article=await readArticle(entry.ArticleUrl,ct);string source=Store.Id();
        await Write((c,t)=>
        {
            var m=article.Metadata;
            Store.Exec(c,"INSERT INTO SourceRecord(id,workId,provider,url,fetchedUtc,raw,error,summary) VALUES($id,NULL,$provider,$url,$now,$raw,NULL,$summary)",t,("$id",source),("$provider",m.Provider),("$url",m.Url),("$now",Store.Now()),("$raw",JsonSerializer.Serialize(m)),("$summary",JsonSerializer.Serialize(m with{Raw=""})));
            Store.Exec(c,"UPDATE DownloadLink SET current=0 WHERE entryId=$id",t,("$id",entry.Id));
            foreach(var link in article.Links)Store.Exec(c,"INSERT INTO DownloadLink VALUES($id,$entry,$channel,$platform,$url,$label,1) ON CONFLICT(entryId,channel,platform,url) DO UPDATE SET label=excluded.label,current=1",t,("$id",Store.Id()),("$entry",entry.Id),("$channel",link.Channel),("$platform",link.Platform),("$url",link.Url),("$label",link.Label));
            Store.Exec(c,"UPDATE DownloadEntry SET title=CASE WHEN $title='' THEN title ELSE $title END,sourceId=$source,updatedUtc=$now WHERE id=$id",t,("$title",m.Title),("$source",source),("$now",Store.Now()),("$id",entry.Id));
            foreach(string channel in new[]{"primary","mirror"})
            {
                if(onlyChannel!=null&&channel!=onlyChannel)continue;
                bool primary=channel=="primary",manual=primary?entry.PrimaryManual:entry.MirrorManual;
                string? prior=primary?entry.PrimaryUrl:entry.MirrorUrl,transfer=primary?entry.PrimaryTransfer:entry.MirrorTransfer;
                // Expiring gateway tokens must not disconnect a successfully saved file or a manual choice.
                if(manual||transfer!=null&&Equals(Store.Scalar(c,"SELECT state FROM DownloadTransfer WHERE id=$id",t,("$id",transfer)),"complete"))continue;
                string? chosen=KimochiDownloads.PreferredUrl(article.Links,channel);
                if(chosen==prior)continue;
                Store.Exec(c,$"UPDATE DownloadEntry SET {channel}Url=$url,{channel}Resolved=NULL,{channel}Transfer=NULL WHERE id=$id",t,("$url",chosen),("$id",entry.Id));
                // Keep retry eligibility and unrelated mirror/primary results when a token changes.
                Store.Exec(c,$"UPDATE DownloadStage SET state='interrupted',error=$error,updatedUtc=$now WHERE entryId=$id AND stage IN ({(primary?"3,4":"6,7")})",t,("$id",entry.Id),("$error","記事のリンクを更新したため、この工程を再実行します。"),("$now",Store.Now()));
            }
            Tags.Audit(c,t,"download-article-source",entry.Id,new{source,article.Metadata.Url,linkCount=article.Links.Length,onlyChannel});
        },ct);
    }
}
