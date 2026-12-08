using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using Library.Core;

namespace Library.Windows;

public sealed partial class MainWindow
{
    CancellationTokenSource? downloadCancellation,launchCancellation;
    TaskCompletionSource? downloadFinished,launchFinished;
    Task? registrationTask;
    int downloadSequence;
    int waitingExpansion;
    readonly TextBlock downloadActivity=new(){TextWrapping=TextWrapping.Wrap};
    readonly TextBlock launchActivity=new(){TextWrapping=TextWrapping.Wrap};
    readonly Button stopDownload=new(){Content=UiText.T("ダウンロードを停止"),Visibility=Visibility.Collapsed};
    readonly Button stopLaunch=new(){Content=UiText.T("起動準備を停止"),Visibility=Visibility.Collapsed};
    void ConcurrentControls(Panel panel)
    {
        AutomationProperties.SetName(downloadActivity,UiText.T("ダウンロードの処理状況"));AutomationProperties.SetName(launchActivity,UiText.T("ゲーム起動の処理状況"));
        panel.Children.Add(downloadActivity);panel.Children.Add(stopDownload);panel.Children.Add(launchActivity);panel.Children.Add(stopLaunch);
        stopDownload.Click+=(_,_)=>downloadCancellation?.Cancel();stopLaunch.Click+=(_,_)=>launchCancellation?.Cancel();
        stop.ToolTip=UiText.T("展開・登録の処理を停止します。ダウンロードは続行します。");
    }
    FrameworkElement ConcurrentPopupControls()
    {
        var panel=new StackPanel();
        foreach(var source in new[]{downloadActivity,launchActivity}){var text=new TextBlock{TextWrapping=TextWrapping.Wrap,MaxHeight=40,TextTrimming=TextTrimming.CharacterEllipsis,FontSize=12};text.SetBinding(TextBlock.TextProperty,new Binding(nameof(TextBlock.Text)){Source=source,Mode=BindingMode.OneWay});panel.Children.Add(text);}
        var buttons=new WrapPanel();foreach(var source in new[]{stopDownload,stopLaunch}){var button=Button((string)source.Content,()=>source.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent)));button.SetBinding(VisibilityProperty,new Binding(nameof(Visibility)){Source=source,Mode=BindingMode.OneWay});buttons.Children.Add(button);}panel.Children.Add(buttons);return panel;
    }
    async Task RetryJob(JobRow job,string password,string? parent,string? release)
    {
        if(job.Kind is "download" or "download-pipeline")
        {
            using var progress=DownloadProgress<TransferProgress>(p=>downloadActivity.Text=UiText.F($"取得：{p.Phase} · {p.Received:N0} bytes\n{UiText.Diagnostic(p.Reason)}"));
            using var updates=DownloadProgress<PipelineProgress>(p=>{downloadActivity.Text=UiText.Diagnostic(p.Transfer?.Reason??p.Message);AppendDownloadLog(p.Message);});
            await RunDownload(async ct=>{if(job.Kind=="download")await ReceiveDownload(job.Target,progress,ct);else{var pipeline=InteractivePipeline();var request=pipeline.LastRun(job.Target);await pipeline.Run(job.Target,request.StartStage,request.EndStage,request.FailedOnly,request.Pages,updates,ct);}},UiText.T("再試行が完了しました。"));return;
        }
        await Run(async()=>
        {
            if(job.Kind=="download-reservation")await new DownloadPipeline(store).ProcessReservation(job.Target,password,operation!.Token);
            else if(job.Kind is "app-backup" or "app-restore")await new AppBackup(store).Retry(job.Id,operation!.Token);
            else if(job.Kind=="release-update")await new ReleaseManagement(store).Retry(job.Id,password,operation!.Token);
            else if(job.Kind=="metadata")await new WorkMetadata(store).Retry(job.Id,operation!.Token);
            else if(job.Kind=="media-probe")await new MediaAnalysis(store).Analyze(job.Target,password,ct:operation!.Token);
            else if(job.Kind is "save-backup" or "save-restore")await new Saves(store).Retry(job.Id,operation!.Token);
            else if(job.Kind.StartsWith("storage-"))await new Storage(store).Retry(job.Id,operation!.Token);
            else{await importer.Recover();if(job.Kind=="import")await importer.Import(job.Target,password,operation!.Token,parent,release);else if(job.Kind=="expand")await importer.Expand(job.Target,password,operation!.Token);else throw new InvalidOperationException(UiText.T("このジョブの再試行方法を確認してください。"));}
        },UiText.T("再試行が完了しました。"));
    }
    bool ConcurrentAllowed()
    {
        if(closingRequested){status.Text=UiText.T("終了のため処理の停止を待っています。");return false;}
        if(startupRecovery is{IsCompleted:false}||startupRecoveryError!=null){status.Text=UiText.T("起動時の復旧を完了してから実行してください。");return false;}return true;
    }
    LatestProgress<T> DownloadProgress<T>(Action<T> apply)
    {
        int sequence=downloadSequence+1;return new(value=>{if(downloadCancellation!=null&&downloadSequence==sequence)apply(value);});
    }
    async Task<bool> RunDownload(Func<CancellationToken,Task> action,string? success=null)
    {
        if(!ConcurrentAllowed())return false;
        if(downloadCancellation!=null){downloadActivity.Text=UiText.T("ダウンロードは実行中です。追加の開始は完了または停止後に行ってください。");return false;}
        ++downloadSequence;using var cancel=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);downloadCancellation=cancel;var finished=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);downloadFinished=finished;stopDownload.Visibility=Visibility.Visible;downloadActivity.Text=UiText.T("ダウンロード中です。展開とゲーム起動も利用できます。");
        try{await Task.Run(()=>action(cancel.Token),cancel.Token);downloadActivity.Text=success??UiText.T("ダウンロード処理が完了しました。");return true;}
        catch(Exception e){downloadActivity.Text=e is OperationCanceledException?UiText.T("ダウンロードを停止しました。保存済みファイルと再開情報を保持しています。"):UiText.T("ダウンロード失敗：")+UiText.Diagnostic(e.Message);return false;}
        finally{downloadCancellation=null;downloadFinished=null;stopDownload.Visibility=Visibility.Collapsed;finished.TrySetResult();StartAutomaticRegistrations();}
    }
    async Task<bool> RunLaunch(string artifact,Func<CancellationToken,Task> action)
    {
        if(!ConcurrentAllowed())return false;
        if(launchCancellation!=null){launchActivity.Text=UiText.T("ゲームの起動準備は実行中です。");return false;}
        using var cancel=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);launchCancellation=cancel;var finished=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);launchFinished=finished;stopLaunch.Visibility=Visibility.Visible;launchActivity.Text=UiText.T("ゲームの起動準備中です。同じゲームの展開中は完了を待ちます。");
        try{await Task.Run(async()=>{using var use=await store.ProtectArtifact(artifact,cancel.Token);cancel.Token.ThrowIfCancellationRequested();await action(cancel.Token);},cancel.Token);return true;}
        catch(Exception e){launchActivity.Text=e is OperationCanceledException?UiText.T("ゲームの起動準備を停止しました。"):UiText.T("ゲーム起動失敗：")+UiText.Diagnostic(e.Message);return false;}
        finally{launchCancellation=null;launchFinished=null;stopLaunch.Visibility=Visibility.Collapsed;finished.TrySetResult();}
    }
    async Task QueueDownloadedRegistration(string id,CancellationToken ct)
    {
        await new DownloadPipeline(store).QueueRegistration(id,ct);
        await Dispatcher.InvokeAsync(StartAutomaticRegistrations);
    }
    async Task<bool> RunExpansion(Func<Task> action,string? success=null)
    {
        var requestedDetail=CurrentDetail();waitingExpansion++;
        try
        {
            if(operation!=null&&registrationTask is{IsCompleted:false})await registrationTask.WaitAsync(lifetime.Token);
            if(!ConcurrentAllowed())return false;
            bool result=await Run(action,success);operationDetail=requestedDetail;return result;
        }
        catch(OperationCanceledException e){Failure(e);return false;}
        finally{waitingExpansion--;}
    }
    void StartAutomaticRegistrations()
    {
        if(closingRequested||lifetime.IsCancellationRequested||waitingExpansion>0||startupRecovery is not{IsCompleted:true}||startupRecoveryError!=null||operation!=null||registrationTask is{IsCompleted:false})return;
        string? id=new DownloadPipeline(store).NextQueuedRegistration();if(id!=null)registrationTask=RegisterQueuedDownload(id);
    }
    async Task RegisterQueuedDownload(string id)
    {
        await Run(async()=>{await InteractivePipeline().ProcessReservation(id,ct:operation!.Token);},UiText.T("取得済みファイルをライブラリに反映しました。"));
        await Refresh();if(screen=="downloads")await RefreshDownloads();
    }
}
