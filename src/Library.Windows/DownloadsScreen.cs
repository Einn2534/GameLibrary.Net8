using Library.Core;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;

namespace Library.Windows;

public sealed partial class MainWindow
{
    readonly StackPanel downloadPanel=new();
    readonly ListView downloadBatches=new(){Height=155,SelectionMode=SelectionMode.Extended};
    readonly ListView downloadEntries=new(){Height=220};
    readonly ListView downloadTransfers=new(){Height=180};
    readonly ListView downloadReservations=new(){Height=150};
    readonly TextBox downloadReservationDetails=new(){IsReadOnly=true,AcceptsReturn=true,TextWrapping=TextWrapping.Wrap,Height=100,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
    readonly StackPanel downloadEntryDetails=new();
    readonly TextBlock downloadPageCount=new();
    readonly TextBox downloadLog=new(){IsReadOnly=true,AcceptsReturn=true,TextWrapping=TextWrapping.Wrap,Height=145,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
    readonly ListView downloadStageDetails=new(){Height=130};
    bool refreshingDownloads;int downloadEntryOffset,downloadRefreshSequence;Func<Task>? downloadRefreshBarrier;
    string? downloadBatchId;string? downloadEntryId;
    void DownloadsScreen()
    {
        content.Children.Add(downloadPanel);if(downloadPanel.Children.Count>0){_ = RefreshDownloads();return;}
        downloadPanel.Children.Add(Heading(UiText.T("ダウンロード")));downloadPanel.Children.Add(new TextBlock{Text=UiText.T("取得元の一覧から期間を選び、工程を指定して実行します。停止した工程・途中ファイル・選択したリンクは保存されます。取得ファイルの登録・展開を予約できます。"),TextWrapping=TextWrapping.Wrap});
        var index=new TextBox{Text="https://kimochi.info/"};var from=new DatePicker{SelectedDate=DateTime.Today.AddDays(-1)};var to=new DatePicker{SelectedDate=DateTime.Today};var pages=new TextBox{Text="3"};
        Label(downloadPanel,UiText.T("取得元の一覧URL"),index);var period=new WrapPanel();Label(period,UiText.T("開始日（含む）"),from);Label(period,UiText.T("終了日（含む）"),to);Label(period,UiText.T("1回に収集するページ数"),pages);downloadPanel.Children.Add(period);
        downloadPanel.Children.Add(AsyncButton(UiText.T("期間を指定して工程を作成"),async()=>
        {
            string url=index.Text;if(from.SelectedDate==null||to.SelectedDate==null){status.Text=UiText.T("開始日と終了日を選択してください。");return;}var first=DateOnly.FromDateTime(from.SelectedDate.Value);var last=DateOnly.FromDateTime(to.SelectedDate.Value);string? id=null;
            if(await RunDownload(async ct=>id=await new DownloadPipeline(store).Create(url,first,last,ct),UiText.T("取得工程を保存しました。"))){SetDownloadBatch(id);await RefreshDownloads();}
        }));
        downloadBatches.View=new GridView{Columns={Column(UiText.T("開始日"),nameof(DownloadBatchRow.DateFrom),120),Column(UiText.T("終了日"),nameof(DownloadBatchRow.DateTo),120),Column(UiText.T("状態"),nameof(DownloadBatchRow.State),125),Column(UiText.T("作成日時"),nameof(DownloadBatchRow.CreatedUtc),240),Column(UiText.T("取得元の一覧URL"),nameof(DownloadBatchRow.IndexUrl),240)}};AutomationProperties.SetName(downloadBatches,UiText.T("保存した取得工程"));downloadPanel.Children.Add(downloadBatches);
        var merge=AsyncButton(UiText.T("選択した期間を統合"),MergeDownloadBatches);
        merge.IsEnabled=false;
        merge.ToolTip=UiText.T("Ctrl または Shift を押しながら同じ取得元の期間を複数選択します。元の取得工程は残ります。");
        ToolTipService.SetShowOnDisabled(merge,true);
        downloadPanel.Children.Add(merge);
        downloadBatches.SelectionChanged+=async(_,_)=>
        {
            merge.IsEnabled=downloadBatches.SelectedItems.Count>=2;
            if(refreshingDownloads)return;
            SetDownloadBatch(downloadBatches.SelectedItems.Count==1?(downloadBatches.SelectedItem as DownloadBatchRow)?.Id:null);
            await RefreshDownloads();
        };
        var stages=Enumerable.Range(0,8).Select(i=>new Choice(i.ToString(),$"{i}：{DownloadPipeline.StageNames[i]}")).ToArray();var start=new ComboBox{ItemsSource=stages,SelectedIndex=0,Width=320};var end=new ComboBox{ItemsSource=stages,SelectedIndex=7,Width=320};var failed=new CheckBox{Content=UiText.T("失敗・中断した工程だけ再実行")};var range=new WrapPanel();Label(range,UiText.T("開始工程"),start);Label(range,UiText.T("終了工程"),end);range.Children.Add(failed);downloadPanel.Children.Add(range);
        var actions=new WrapPanel();actions.Children.Add(AsyncButton(UiText.T("選択した工程を実行・再開"),async()=>
        {
            if(downloadBatchId==null){status.Text=UiText.T("取得工程を選択してください。");return;}if(!int.TryParse(pages.Text,out int limit)||limit is <1 or >100){status.Text=UiText.T("収集ページ数は1〜100です。");return;}string id=downloadBatchId;int first=start.SelectedIndex,last=end.SelectedIndex;bool retry=failed.IsChecked==true;using var progress=DownloadProgress<PipelineProgress>(p=>{string message=UiText.F($"工程{p.Stage}：{UiText.Diagnostic(p.Message)}");if(p.Transfer!=null)message+=$" · {p.Transfer.Received:N0} / {(p.Transfer.Total?.ToString("N0")??UiText.T("容量未確定"))} bytes";downloadActivity.Text=message;AppendDownloadLog(message);});
            if(await RunDownload(ct=>InteractivePipeline().Run(id,first,last,retry,limit,progress,ct))){var result=new DownloadPipeline(store).GetBatch(id);downloadActivity.Text=UiText.F($"選択工程の結果：{result.State}\n{UiText.Diagnostic(result.Error)}");}await RefreshDownloads();
        }));actions.Children.Add(Button(UiText.T("失敗リンクをコピー"),()=>{if(downloadBatchId==null)return;var links=new DownloadPipeline(store).FailedLinks(downloadBatchId);if(links.Length==0){status.Text=UiText.T("コピーする失敗リンクはありません。");return;}Clipboard.SetText(string.Join(Environment.NewLine,links));status.Text=UiText.F($"失敗リンク{links.Length}件をコピーしました。");}));actions.Children.Add(AsyncButton(UiText.T("取得状況を更新"),RefreshDownloads));downloadPanel.Children.Add(actions);
        var resumePending=AsyncButton(UiText.T("要確認の項目を順に再開"),ResumePendingDownloads);
        resumePending.ToolTip=UiText.T("同じ版のミラーを優先します。人間確認が出たら操作してください。Download File が有効になると自動で進みます。");
        actions.Children.Insert(1,resumePending);
        downloadPanel.Children.Add(Heading(UiText.T("期間内の取得項目")));downloadEntries.View=new GridView{Columns={Column(UiText.T("記事"),nameof(DownloadEntryRow.Title),310),Column(UiText.T("記事の日付"),nameof(DownloadEntryRow.ArticleDate),110),Column(UiText.T("状態"),nameof(DownloadEntryRow.State),125)}};AutomationProperties.SetName(downloadEntries,UiText.T("取得する記事の一覧"));downloadPanel.Children.Add(downloadEntries);downloadEntries.SelectionChanged+=(_,_)=>{if(refreshingDownloads)return;++downloadRefreshSequence;downloadEntryId=(downloadEntries.SelectedItem as DownloadEntryRow)?.Id;ShowDownloadEntry();};
        var pager=new WrapPanel();pager.Children.Add(AsyncButton(UiText.T("前の100項目"),async()=>{downloadEntryOffset=Math.Max(0,downloadEntryOffset-100);await RefreshDownloads();}));pager.Children.Add(AsyncButton(UiText.T("次の100項目"),async()=>{if(downloadBatchId!=null&&downloadEntryOffset+100<new DownloadPipeline(store).EntryCount(downloadBatchId)){downloadEntryOffset+=100;await RefreshDownloads();}}));pager.Children.Add(downloadPageCount);downloadPanel.Children.Add(pager);downloadPanel.Children.Add(downloadEntryDetails);
        downloadPanel.Children.Add(Heading(UiText.T("公開ファイルURLから取得")));var direct=new TextBox();var expand=new CheckBox{Content=UiText.T("取得完了後に登録・展開する"),IsChecked=false};Label(downloadPanel,UiText.T("公開HTTPSまたはGoogle DriveのファイルURL"),direct);downloadPanel.Children.Add(expand);downloadPanel.Children.Add(AsyncButton(UiText.T("ファイルを取得キューへ追加"),async()=>
        {
            string url=direct.Text;bool reserve=expand.IsChecked==true;string? id=null;if(await RunDownload(async ct=>{id=await new Downloads(store).Create(url,ct);if(reserve)await new DownloadPipeline(store).Reserve(id,true,ct);},UiText.T("取得キューに保存しました。選択して取得を開始できます。"))){await RefreshDownloads();downloadTransfers.SelectedItem=downloadTransfers.Items.Cast<TransferRow>().FirstOrDefault(x=>x.Id==id);}
        }));
        downloadPanel.Children.Add(Heading(UiText.T("ファイル取得キュー")));downloadTransfers.View=new GridView{Columns={Column(UiText.T("ファイル"),nameof(TransferRow.FileName),200),Column(UiText.T("状態"),nameof(TransferRow.State),105),Column(UiText.T("工程"),nameof(TransferRow.Phase),125),Column(UiText.T("受信済みbytes"),nameof(TransferRow.ReceivedBytes),115),Column(UiText.T("総容量bytes"),nameof(TransferRow.TotalBytes),115)}};AutomationProperties.SetName(downloadTransfers,UiText.T("ファイルの取得キュー"));downloadPanel.Children.Add(downloadTransfers);
        downloadTransfers.SelectionChanged+=(_,_)=>{if(refreshingDownloads)return;++downloadRefreshSequence;if(downloadTransfers.SelectedItem is TransferRow row)status.Text=$"{row.RequestUrl}\n{row.OutputPath??row.StagePath}\n{UiText.Diagnostic(row.Error)}";};
        var secret=new PasswordBox();Label(downloadPanel,UiText.T("登録・展開のパスワード（必要な場合、保存しません）"),secret);
        var transferActions=new WrapPanel();transferActions.Children.Add(AsyncButton(UiText.T("選択ファイルを登録・展開"),async()=>
        {
            if(downloadTransfers.SelectedItem is not TransferRow row){status.Text=UiText.T("登録・展開する取得済みファイルを選択してください。");return;}
            await ExecuteDownloadReservation(row.Id,secret.Password,true);
        }));transferActions.Children.Add(AsyncButton(UiText.T("選択ファイルを取得・再開"),async()=>
        {
            if(downloadTransfers.SelectedItem is not TransferRow row){status.Text=UiText.T("取得するファイルを選択してください。");return;}string id=row.Id;using var progress=DownloadProgress<TransferProgress>(p=>downloadActivity.Text=UiText.F($"取得：{p.Phase} · {p.Received:N0} bytes\n{UiText.Diagnostic(p.Reason)}"));await RunDownload(async ct=>{await ReceiveDownload(id,progress,ct);},UiText.T("ファイルの保存・検証が完了しました。登録はバックグラウンドで反映します。"));await RefreshDownloads();
        }));
        transferActions.Children.Add(AsyncButton(UiText.T("選択ファイルの登録・展開を予約"),async()=>
        {
            if(downloadTransfers.SelectedItem is not TransferRow row){status.Text=UiText.T("予約する取得ファイルを選択してください。");return;}if(!DownloadReservationAllowed())return;string id=row.Id;try{await new DownloadPipeline(store).Reserve(id,true,lifetime.Token);status.Text=UiText.T("予約を保存しました。取得済みファイルは「選択ファイルを登録・展開」からすぐに実行できます。");await RefreshDownloads();downloadReservations.SelectedItem=downloadReservations.Items.Cast<DownloadReservationRow>().FirstOrDefault(r=>r.TransferId==id);ShowDownloadReservation();}catch(Exception e){Failure(e);}
        }));transferActions.Children.Add(AsyncButton(UiText.T("途中ファイルを保持して新しく取得"),async()=>{if(downloadTransfers.SelectedItem is not TransferRow row)return;string id=row.Id;await RunDownload(ct=>new Downloads(store).Restart(id,ct),UiText.T("以前の途中ファイルと保存先を保持し、新しい取得の準備をしました。"));await RefreshDownloads();}));downloadPanel.Children.Add(transferActions);
        downloadPanel.Children.Add(Heading(UiText.T("登録・展開予約")));downloadReservations.View=new GridView{Columns={Column(UiText.T("ファイル"),nameof(DownloadReservationRow.FileName),300),Column(UiText.T("取得状態"),nameof(DownloadReservationRow.TransferState),110),Column(UiText.T("状態"),nameof(DownloadReservationRow.DisplayState),115),Column(UiText.T("確認事項"),nameof(DownloadReservationRow.Error),310),Column(UiText.T("取得ID"),nameof(DownloadReservationRow.TransferId),285)}};AutomationProperties.SetName(downloadReservations,UiText.T("登録・展開の予約一覧"));downloadPanel.Children.Add(downloadReservations);downloadReservations.SelectionChanged+=(_,_)=>{if(!refreshingDownloads){++downloadRefreshSequence;ShowDownloadReservation();}};AutomationProperties.SetName(downloadReservationDetails,UiText.T("選択した登録・展開予約の詳細"));downloadPanel.Children.Add(downloadReservationDetails);downloadPanel.Children.Add(AsyncButton(UiText.T("選択した予約を実行・再試行"),async()=>{if(downloadReservations.SelectedItem is not DownloadReservationRow row){status.Text=UiText.T("登録・展開予約を選択してください。");return;}await ExecuteDownloadReservation(row.TransferId,secret.Password,false);}));
        downloadPanel.Children.Add(Heading(UiText.T("進捗・ログ")));AutomationProperties.SetName(downloadLog,UiText.T("取得工程のログ"));downloadPanel.Children.Add(downloadLog);downloadPanel.Children.Add(Button(UiText.T("保存した工程ログを表示"),()=>{string? target=downloadEntryId??downloadBatchId;if(target==null)return;using var c=store.Open();var lines=Store.Read(c,"SELECT createdUtc,kind,detail FROM AuditEvent WHERE targetId=$id AND kind LIKE 'download-%' ORDER BY rowid DESC LIMIT 100",r=>$"{r.GetString(0)} {r.GetString(1)} {r.GetString(2)}",null,("$id",target));downloadLog.Text=string.Join(Environment.NewLine,lines.AsEnumerable().Reverse());}));_ = RefreshDownloads();
    }
    void SetDownloadBatch(string? id)
    {
        ++downloadRefreshSequence;
        downloadBatchId=id;
        downloadEntryOffset=0;
        downloadEntryId=null;
        downloadEntryDetails.Children.Clear();
    }
    async Task MergeDownloadBatches()
    {
        var ids=downloadBatches.SelectedItems.Cast<DownloadBatchRow>().Select(row=>row.Id).ToArray();
        int navigation=navigationSequence;
        string? merged=null;
        if(await RunDownload(async ct=>merged=await new DownloadPipeline(store).MergeBatches(ids,ct),
            UiText.T("統合した取得期間を保存しました。"))&&screen=="downloads"&&navigationSequence==navigation)
        {
            SetDownloadBatch(merged);
            await RefreshDownloads();
        }
    }
    bool DownloadReservationAllowed()
    {
        if(closingRequested){status.Text=UiText.T("終了処理中です。");return false;}if(startupRecovery is{IsCompleted:false}||startupRecoveryError!=null){status.Text=UiText.T("起動時の復旧を完了してから予約してください。");return false;}return true;
    }
    void ShowDownloadReservation()
    {
        if(downloadReservations.SelectedItem is not DownloadReservationRow row){downloadReservationDetails.Text="";return;}
        var transfer=new Downloads(store).Get(row.TransferId);
        downloadReservationDetails.Text=UiText.F($"ファイル：{row.FileName}\n取得：{row.TransferState} · 登録・展開：{row.DisplayState}\n{UiText.Diagnostic(row.Error??transfer.Error)}");
    }
    async Task ExecuteDownloadReservation(string id,string password,bool create)
    {
        int navigation=navigationSequence;DownloadReservationRow? result=null;
        bool success=await RunExpansion(async()=>
        {
            var pipeline=new DownloadPipeline(store);
            if(create)
            {
                if(new Downloads(store).Get(id).State!="complete")throw new InvalidOperationException(UiText.T("ダウンロード完了済みのファイルを選択してください。"));
                await pipeline.Reserve(id,true,operation!.Token);
            }
            result=await pipeline.ProcessReservation(id,password,operation!.Token);
            await Dispatcher.InvokeAsync(()=>status.Text=UiText.F($"登録・展開予約：{result.State}\n{UiText.Diagnostic(result.Error)}"));
        });
        await RefreshDownloads();
        if(screen=="downloads"&&navigation==navigationSequence)
        {
            downloadReservations.SelectedItem=downloadReservations.Items.Cast<DownloadReservationRow>().FirstOrDefault(r=>r.TransferId==id);ShowDownloadReservation();
            if(success&&result is{State:"complete",WorkId:not null}){Navigate("library");await Refresh();await Open(result.WorkId);}
        }
    }
    void AppendDownloadLog(string message){var lines=(downloadLog.Text+Environment.NewLine+message).Split(Environment.NewLine);downloadLog.Text=string.Join(Environment.NewLine,lines.TakeLast(300));downloadLog.ScrollToEnd();}
    async Task RefreshDownloads()
    {
        if(screen!="downloads"||refreshingDownloads)return;int sequence=++downloadRefreshSequence;string? batch=downloadBatchId,entry=downloadEntryId,transfer=(downloadTransfers.SelectedItem as TransferRow)?.Id,reservation=(downloadReservations.SelectedItem as DownloadReservationRow)?.TransferId;int offset=downloadEntryOffset,navigation=navigationSequence;
        var selectedBatches=downloadBatches.SelectedItems.Cast<DownloadBatchRow>().Select(row=>row.Id).ToHashSet(StringComparer.Ordinal);
        try
        {
            if(downloadRefreshBarrier!=null)await downloadRefreshBarrier();
            var result=await Task.Run(()=>{var pipeline=new DownloadPipeline(store);return(batches:pipeline.Batches(),entries:batch==null?Array.Empty<DownloadEntryRow>():pipeline.Entries(batch,offset),count:batch==null?0:pipeline.EntryCount(batch),saved:batch==null?0:pipeline.SavedEntryCount(batch),unknown:batch==null?0:pipeline.UnknownDates(batch),transfers:new Downloads(store).List(),reservations:pipeline.Reservations(),stages:entry==null?Array.Empty<DownloadStageRow>():pipeline.Stages(entry));});if(screen!="downloads"||sequence!=downloadRefreshSequence||navigation!=navigationSequence||batch!=downloadBatchId||entry!=downloadEntryId||offset!=downloadEntryOffset||transfer!=(downloadTransfers.SelectedItem as TransferRow)?.Id||reservation!=(downloadReservations.SelectedItem as DownloadReservationRow)?.TransferId)return;
            refreshingDownloads=true;
            try
            {
                downloadBatches.ItemsSource=result.batches;
                if(batch!=null)downloadBatches.SelectedItem=result.batches.FirstOrDefault(r=>r.Id==batch);
                else foreach(var row in result.batches.Where(row=>selectedBatches.Contains(row.Id)))downloadBatches.SelectedItems.Add(row);
                downloadEntries.ItemsSource=result.entries;downloadEntries.SelectedItem=result.entries.FirstOrDefault(r=>r.Id==entry);downloadTransfers.ItemsSource=result.transfers;downloadTransfers.SelectedItem=result.transfers.FirstOrDefault(r=>r.Id==transfer);downloadReservations.ItemsSource=result.reservations;downloadReservations.SelectedItem=result.reservations.FirstOrDefault(r=>r.TransferId==reservation);downloadStageDetails.ItemsSource=result.stages;downloadPageCount.Text=batch==null?"":UiText.F($"ファイル保存済み {result.saved:N0} / {result.count:N0}件 · {offset/100+1}ページ · 日付不明の保留 {result.unknown}記事");ShowDownloadReservation();
            }
            finally{refreshingDownloads=false;}
        }
        catch(Exception e){if(sequence==downloadRefreshSequence&&navigation==navigationSequence)Failure(e);}
    }
    void ShowDownloadEntry()
    {
        // All article links remain available for manual selection; automatic retries use one edition.
        downloadEntryDetails.Children.Clear();if(downloadEntryId==null)return;var pipeline=new DownloadPipeline(store);var entry=pipeline.GetEntry(downloadEntryId);downloadEntryDetails.Children.Add(Heading(entry.Title));downloadEntryDetails.Children.Add(new TextBlock{Text=$"{entry.ArticleUrl}\n{UiText.Diagnostic(entry.Error)}",TextWrapping=TextWrapping.Wrap});var links=new ComboBox{ItemsSource=pipeline.Links(entry.Id),DisplayMemberPath=nameof(DownloadLinkRow.Label)};Label(downloadEntryDetails,UiText.T("記事内のリンク候補"),links);var channel=new ComboBox{ItemsSource=new[]{new Choice("primary",UiText.T("主系統")),new Choice("mirror",UiText.T("ミラー"))},SelectedIndex=0};var url=new TextBox{Text=entry.PrimaryUrl??""};Label(downloadEntryDetails,UiText.T("指定する取得系統"),channel);Label(downloadEntryDetails,UiText.T("選択した公開ファイル・中間リンクURL"),url);channel.SelectionChanged+=(_,_)=>url.Text=(channel.SelectedItem as Choice)?.Id=="primary"?pipeline.GetEntry(entry.Id).PrimaryUrl??"":pipeline.GetEntry(entry.Id).MirrorUrl??"";links.SelectionChanged+=(_,_)=>{if(links.SelectedItem is not DownloadLinkRow link)return;channel.SelectedItem=channel.Items.Cast<Choice>().Single(c=>c.Id==link.Channel);url.Text=link.Url;status.Text=$"{link.Platform} · {link.Channel} · {link.Url}";};
        var resume=AsyncButton(UiText.T("このリンクで取得を再開"),async()=>
        {
            string value=url.Text.Trim(),kind=((Choice)channel.SelectedItem).Id;
            using var progress=ResumeDownloadProgress();
            await RunDownload(async ct=>
            {
                var single=InteractivePipeline();
                var saved=single.GetEntry(entry.Id);
                if(value!=(kind=="primary"?saved.PrimaryUrl:saved.MirrorUrl))
                    await single.SelectLink(entry.Id,kind,value,ct);
                await single.ContinueEntry(entry.Id,kind,(gateway,label,host,token)=>ConfirmDownloadGateway(gateway,label,host,null,token),progress,ct);
            },UiText.T("選択した項目の保存・検証が完了しました。"));
            await RefreshDownloads();
            if(screen=="downloads"&&downloadEntryId==entry.Id)ShowDownloadEntry();
        });
        resume.IsEnabled=!string.IsNullOrWhiteSpace(url.Text);
        url.TextChanged+=(_,_)=>resume.IsEnabled=!string.IsNullOrWhiteSpace(url.Text);
        downloadEntryDetails.Children.Add(resume);
        var mirrors=pipeline.MirrorCandidates(entry.Id);downloadEntryDetails.Children.Add(new TextBlock{Text=UiText.T(entry.MirrorManual?"副配布先は手動指定したリンクを使います。":"副配布先は同じ言語・機種・版の候補を順に試します。")+"\n"+string.Join("\n",mirrors.Select((m,i)=>$"{i+1}. {m.Label}")),TextWrapping=TextWrapping.Wrap});
        downloadEntryDetails.Children.Add(AsyncButton(UiText.T("この項目の副配布先を確認・再開"),async()=>
        {
            using var progress=DownloadProgress<PipelineProgress>(p=>{downloadActivity.Text=UiText.Diagnostic(p.Transfer?.Reason??p.Message);AppendDownloadLog(UiText.Diagnostic(p.Message)??p.Message);});
            await RunDownload(ct=>InteractivePipeline().ContinueMirror(entry.Id,progress,ct),UiText.T("選択した項目の保存・検証が完了しました。"));await RefreshDownloads();ShowDownloadEntry();
        }));
        downloadEntryDetails.Children.Add(AsyncButton(UiText.T("取得リンクを手動確定"),async()=>{string value=url.Text,kind=(channel.SelectedItem as Choice)!.Id;if(await RunDownload(ct=>new DownloadPipeline(store).SelectLink(entry.Id,kind,value,ct),UiText.T("リンクを確定しました。以前の取得ファイルと履歴を保持しています。"))){await RefreshDownloads();ShowDownloadEntry();}}));downloadStageDetails.View=new GridView{Columns={Column(UiText.T("工程"),nameof(DownloadStageRow.Stage),65),Column(UiText.T("状態"),nameof(DownloadStageRow.State),115),Column(UiText.T("確認事項"),nameof(DownloadStageRow.Error),450)}};downloadStageDetails.ItemsSource=pipeline.Stages(entry.Id);AutomationProperties.SetName(downloadStageDetails,UiText.T("選択記事の工程別結果"));downloadEntryDetails.Children.Add(downloadStageDetails);
    }

    LatestProgress<PipelineProgress> ResumeDownloadProgress()=>DownloadProgress<PipelineProgress>(p=>
    {
        string message=UiText.Diagnostic(p.Transfer?.Reason??p.Message)??p.Message;
        downloadActivity.Text=p.Transfer==null?message:$"{message} · {p.Transfer.Received:N0} bytes";
        AppendDownloadLog(downloadActivity.Text);
    });

    async Task ResumePendingDownloads()
    {
        if(downloadBatchId is not string batch)
        {
            status.Text=UiText.T("取得工程を選択してください。");
            return;
        }
        using var progress=ResumeDownloadProgress();
        using var run=new GatewayRunConfirmation();
        var pipeline=InteractivePipeline();
        string summary="";
        if(await RunDownload(async ct=>
        {
            summary=await pipeline.ContinuePending(batch,(gateway,label,host,token)=>ConfirmDownloadGateway(gateway,label,host,run,token),progress,ct);
        }))
            downloadActivity.Text=UiText.Diagnostic(summary);
        await RefreshDownloads();
        if(screen=="downloads"&&downloadBatchId==batch)ShowDownloadEntry();
    }

    Task<string> ConfirmDownloadGateway(string gatewayUrl,string itemLabel,string? expectedProviderHost,GatewayRunConfirmation? run,CancellationToken ct)
    {
        string profile=Path.Combine(store.Root,"download-browser");
        Files.RejectLinkAncestors(profile);
        return DownloadGatewayWindow.Confirm(this,gatewayUrl,itemLabel,profile,ct,run,expectedProviderHost);
    }
}
