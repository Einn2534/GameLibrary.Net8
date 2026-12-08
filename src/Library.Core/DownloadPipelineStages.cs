namespace Library.Core;

public sealed partial class DownloadPipeline
{
    async Task<DownloadEntryRow> PreferCachedLinks(DownloadEntryRow entry,CancellationToken ct)
    {
        if((entry.PrimaryUrl!=null||entry.PrimaryManual)&&(entry.MirrorUrl!=null||entry.MirrorManual))return entry;
        var links=Links(entry.Id).Select(l=>new ArticleDownloadLink(l.Channel,l.Platform,l.Url,l.Label)).ToArray();
        foreach(string channel in new[]{"primary","mirror"})
        {
            string? chosen=KimochiDownloads.PreferredUrl(links,channel);if(chosen==null)continue;
            await Write((c,t)=>
            {
                // Previously parsed articles may already have completed stage 2 with no selection.
                // Fill only untouched choices; preserve saved transfers, manual choices and retry states.
                int changed=Store.Exec(c,$"UPDATE DownloadEntry SET {channel}Url=$url,updatedUtc=$now WHERE id=$id AND {channel}Url IS NULL AND {channel}Manual=0 AND {channel}Resolved IS NULL AND {channel}Transfer IS NULL",t,("$url",chosen),("$now",Store.Now()),("$id",entry.Id));
                if(changed>0)Tags.Audit(c,t,"download-preferred-link",entry.Id,new{channel,url=chosen,preference="ja"});
            },ct);
        }
        return GetEntry(entry.Id);
    }
    async Task<bool> PrimaryComplete(DownloadEntryRow e,CancellationToken ct)
    {
        if(e.PrimaryTransfer==null)return false;var receiver=new Downloads(store);if(receiver.Get(e.PrimaryTransfer).State!="complete")return false;
        try{await receiver.Receive(e.PrimaryTransfer,ct:ct);return true;}catch(Exception error)when(error is IOException or InvalidDataException){await StageState(e.Id,4,"needs-review","主系統の保存ファイルを再検証できません："+error.Message);return false;}
    }
    async Task<string> ResolveDestination(string url,CancellationToken ct)
    {
        try{return resolveLink!=null?await resolveLink(url,ct):await new KimochiDownloads(store).Resolve(url,BrowserDownload!=null,ct);}
        catch(HumanVerificationRequiredException verification)when(BrowserDownload!=null){return verification.PageUrl;}
    }
    async Task<string?> PerformCore(DownloadEntryRow entry,int stage,IProgress<PipelineProgress>? progress,CancellationToken ct,Func<string,string,string?,CancellationToken,Task<string>>? confirmGateway=null)
    {
        if(stage>=5&&await PrimaryComplete(entry,ct))return "主系統の保存ファイルを検証できたためミラーを実行しません。";
        if(confirmGateway==null&&stage is 3 or 5 or 6)entry=await PreferCachedLinks(entry,ct);
        if(stage==2)
        {
            await RefreshArticle(entry,null,ct);return null;
        }
        if(stage==5)
        {
            var primary=Stages(entry.Id).SingleOrDefault(s=>s.Stage==4);if(confirmGateway==null&&(primary==null||primary.State is not("failed" or "needs-review" or "cancelled" or "interrupted")))throw new InvalidOperationException("ミラーは主系統の取得失敗・停止が記録された項目を対象にします。先に工程4を実行してください。");
            if(entry.MirrorUrl==null)throw new InvalidDataException("副配布先を選択してください。言語・機種・版が異なる候補は自動選択しません。");return null;
        }
        if(stage is 3 or 6)
        {
            bool primary=stage==3;string? link=primary?entry.PrimaryUrl:entry.MirrorUrl;if(link==null)throw new InvalidDataException("取得リンクが未選択です。記事の候補を確認し、主系統・ミラーを選択してください。");if(!primary&&Stages(entry.Id).SingleOrDefault(s=>s.Stage==5)?.State!="complete")throw new InvalidOperationException("先に工程5で主系統の失敗とミラー対象を確認してください。");string resolved;
            try{resolved=await ResolveDestination(link,ct);}
            catch(GatewayVerificationRequiredException gateway)when(confirmGateway!=null&&GatewayDownloadRules.IsGatewayPage(link)&&GatewayDownloadRules.IsGatewayPage(gateway.PageUrl)&&
                new Uri(link).AbsoluteUri.TrimEnd('/')==new Uri(gateway.PageUrl).AbsoluteUri.TrimEnd('/'))
            {
                var candidates=Links(entry.Id).Where(l=>l.Channel==(primary?"primary":"mirror")&&l.Url==link).ToArray();
                var candidate=candidates.Length==1?candidates[0]:null;
                string? expectedProviderHost=candidate==null?null:GatewayDownloadRules.ExpectedProviderHost(candidate.Label);
                string label=candidate==null?entry.Title:entry.Title+" · "+candidate.Label;
                var filePage=await confirmGateway(gateway.PageUrl,label,expectedProviderHost,ct);
                ct.ThrowIfCancellationRequested();
                if(!GatewayDownloadRules.IsFilePage(filePage))throw new InvalidDataException("対応する配布先のファイルページを確認できませんでした。");
                if(expectedProviderHost!=null&&!GatewayDownloadRules.IsExpectedFilePage(filePage,expectedProviderHost))
                    throw new InvalidDataException("選択した配布先と確認後のファイルページが一致しません。");
                resolved=await ResolveDestination(filePage,ct);
            }
            string field=primary?"primary":"mirror";
            await Write((c,t)=>{Store.Exec(c,$"UPDATE DownloadEntry SET {field}Resolved=$url,updatedUtc=$now WHERE id=$id",t,("$url",resolved),("$now",Store.Now()),("$id",entry.Id));Tags.Audit(c,t,"download-resolved-link",entry.Id,new{channel=field,link,resolved});},ct);return null;
        }
        if(stage is 4 or 7)
        {
            bool primary=stage==4;string field=primary?"primary":"mirror";string? resolved=primary?entry.PrimaryResolved:entry.MirrorResolved;if(resolved==null)throw new InvalidDataException("取得先が未解析です。工程3または6を実行してください。");string? id=primary?entry.PrimaryTransfer:entry.MirrorTransfer;var receiver=new Downloads(store);
            if(id==null||receiver.Get(id).RequestUrl!=resolved)
            {
                id=await receiver.Create(resolved,ct);string transfer=id;await Write((c,t)=>{Store.Exec(c,"INSERT INTO DownloadAttempt VALUES($entry,$channel,$transfer,$now)",t,("$entry",entry.Id),("$channel",field),("$transfer",transfer),("$now",Store.Now()));Store.Exec(c,$"UPDATE DownloadEntry SET {field}Transfer=$transfer WHERE id=$id",t,("$transfer",transfer),("$id",entry.Id));},ct);
            }
            string transferId=id;var transferProgress=new InlineProgress<TransferProgress>(p=>progress?.Report(new(entry.BatchId,stage,entry.Id,entry.Title,p)));
            if(BrowserDownloadRules.IsWorkuploadPage(resolved))
            {
                if(BrowserDownload==null)throw new HumanVerificationRequiredException(resolved);
                await receiver.ReceiveInBrowser(transferId,BrowserDownload,transferProgress,ct);
            }
            else await receiveFile(transferId,transferProgress,ct);Boundary?.Invoke("transfer-complete");
            try{if(CompletedDownload!=null)await CompletedDownload(transferId,ct);else await RegisterDownload(transferId,ct);}catch(OperationCanceledException){throw;}catch(Exception e){progress?.Report(new(entry.BatchId,stage,entry.Id,"取得は完了、登録・展開予約は未完了："+e.Message));}return null;
        }
        throw new ArgumentOutOfRangeException(nameof(stage));
    }
    sealed class InlineProgress<T>(Action<T> action):IProgress<T>{public void Report(T value)=>action(value);}
}
