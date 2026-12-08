using System.Windows;
using System.Windows.Controls;
using Library.Core;

namespace Library.Windows;

public sealed partial class MainWindow
{
    readonly TextBlock automaticMediaStatus=new(){TextWrapping=TextWrapping.Wrap};
    readonly Button automaticMediaToggle=new(){Content=UiText.T("動画の自動解析を停止"),Visibility=Visibility.Collapsed};
    CancellationTokenSource? automaticMediaCancellation;
    Task? automaticMediaTask;
    bool automaticMediaPaused;

    void AutomaticMediaControls(Panel parent)
    {
        parent.Children.Add(automaticMediaStatus);parent.Children.Add(automaticMediaToggle);
        automaticMediaToggle.Click+=(_,_)=>
        {
            if(automaticMediaPaused){automaticMediaPaused=false;automaticMediaToggle.Content=UiText.T("動画の自動解析を停止");StartAutomaticMedia();}
            else PauseAutomaticMedia();
        };
    }
    void PauseAutomaticMedia()
    {
        automaticMediaPaused=true;automaticMediaCancellation?.Cancel();automaticMediaToggle.Content=UiText.T("動画の自動解析を再開");
        automaticMediaStatus.Text=UiText.T("動画の自動解析を停止しました。保存済み情報と待機ジョブを保持しています。");
    }
    void StartAutomaticMedia()
    {
        if(automaticMediaPaused||closingRequested||lifetime.IsCancellationRequested||startupRecovery is not {IsCompleted:true}||startupRecoveryError!=null||automaticMediaTask is {IsCompleted:false})return;
        var cancel=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);automaticMediaCancellation=cancel;automaticMediaTask=ProcessAutomaticMedia(cancel);
    }
    async Task ProcessAutomaticMedia(CancellationTokenSource cancel)
    {
        try
        {
            var analyzer=new MediaAnalysis(store);int waiting=await Task.Run(analyzer.WaitingAutomatic,cancel.Token);
            if(waiting==0){if(!automaticMediaPaused)automaticMediaToggle.Visibility=Visibility.Collapsed;return;}
            automaticMediaToggle.Visibility=Visibility.Visible;
            var settings=store.GetSettings();
            if(settings.Ffprobe.Length==0||settings.Ffmpeg.Length==0){automaticMediaStatus.Text=UiText.F($"動画の自動解析：{waiting}件が待機中です。設定でffprobeとFFmpegを指定してください。");return;}
            automaticMediaStatus.Text=UiText.F($"動画の自動解析：{waiting}件が待機中です。一覧・検索と他の操作を利用できます。");
            var progress=new Progress<MediaQueueProgress>(p=>
            {
                if(closingRequested)return;
                automaticMediaStatus.Text=p.Error==null?UiText.F($"動画の自動解析：この処理で{p.Finished}件完了 · 残り{p.Waiting}件"):UiText.F($"動画の自動解析：失敗した項目をジョブへ保存しました。残り{p.Waiting}件\n{UiText.Diagnostic(p.Error)}");
                if(screen=="library"&&media.SelectedItem is MediaRow m&&m.Id==p.Id)detailMediaInformation?.Invoke(m.Id);
                if(screen=="media"&&allMedia.SelectedItem is MediaBrowseRow row&&row.Id==p.Id)globalMediaInformation?.Invoke(row.Id);
            });
            await Task.Run(()=>analyzer.DrainAvailable(20,progress,cancel.Token),cancel.Token);
        }
        catch(OperationCanceledException) when(cancel.IsCancellationRequested){ }
        catch(Exception e){automaticMediaStatus.Text=UiText.T("動画の自動解析を保留しました。ジョブから再試行できます。\n")+UiText.Diagnostic(e.Message);}
        finally{cancel.Dispose();if(ReferenceEquals(automaticMediaCancellation,cancel))automaticMediaCancellation=null;}
    }
}
