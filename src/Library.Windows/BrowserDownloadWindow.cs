using Library.Core;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace Library.Windows;

internal sealed class BrowserDownloadWindow:Window
{
    readonly WebView2 web=new();
    readonly TaskCompletionSource<BrowserDownloadResult> completion=new(TaskCreationOptions.RunContinuationsAsynchronously);
    CoreWebView2DownloadOperation? download;
    internal Func<CoreWebView2,Task>? BeforeNavigate {get;set;}
    internal TimeSpan StartTimeout {get;set;}=TimeSpan.FromSeconds(90);

    internal BrowserDownloadWindow()
    {
        // WebView2 needs a native parent window, but acquisition never needs foreground UI.
        Title="Workupload";Width=1;Height=1;ShowActivated=false;ShowInTaskbar=false;Opacity=0;WindowState=WindowState.Minimized;Content=web;
        Closing+=(_,_)=>{if(!completion.Task.IsCompleted){completion.TrySetCanceled();download?.Cancel();}};
    }

    internal async Task<BrowserDownloadResult> Receive(BrowserDownloadRequest request,string profile,IProgress<TransferProgress>? progress,CancellationToken ct)
    {
        if(!BrowserDownloadRules.IsWorkuploadPage(request.PageUrl))throw new ArgumentException("Workuploadのファイルページを指定してください。");
        ct.ThrowIfCancellationRequested();string startUrl=BrowserDownloadRules.WorkuploadStartUrl(request.PageUrl);
        var startTimer=new DispatcherTimer{Interval=StartTimeout};
        startTimer.Tick+=(_,_)=>{startTimer.Stop();if(download==null)completion.TrySetException(new InvalidDataException(UiText.T("Workuploadの自動ダウンロードを開始できませんでした。配布先の削除・取得制限・追加確認を確認してください。")));};
        using var registration=ct.Register(()=>Dispatcher.BeginInvoke(new Action(()=>{completion.TrySetCanceled(ct);download?.Cancel();Close();})));
        try
        {
            Show();var environment=await CoreWebView2Environment.CreateAsync(null,profile);ct.ThrowIfCancellationRequested();await web.EnsureCoreWebView2Async(environment);Hide();
            var core=web.CoreWebView2;core.Settings.IsWebMessageEnabled=false;
            core.NavigationStarting+=(_,e)=>{if(!BrowserDownloadRules.IsWorkuploadUrl(e.Uri))e.Cancel=true;};
            core.NewWindowRequested+=(_,e)=>{e.Handled=true;if(BrowserDownloadRules.IsWorkuploadUrl(e.Uri)&&download==null)core.Navigate(e.Uri);};
            bool restartedFromFilePage=false;
            core.NavigationCompleted+=async(_,e)=>
            {
                // A fresh session can return to /file after the automatic check.
                // Continue only once the same file's ordinary download page has loaded.
                if(!e.IsSuccess||download!=null||completion.Task.IsCompleted||restartedFromFilePage)return;
                string source=core.Source;
                if(!BrowserDownloadRules.IsWorkuploadPage(source)||new Uri(source).AbsolutePath.TrimEnd('/')!=new Uri(request.PageUrl).AbsolutePath.TrimEnd('/'))return;
                try
                {
                    string ready=await core.ExecuteScriptAsync("Boolean(document.querySelector('h1') && document.querySelector('a.nu-reward'))");
                    if(ready=="true"&&core.Source==source&&download==null&&!completion.Task.IsCompleted&&!restartedFromFilePage)
                    {
                        restartedFromFilePage=true;core.Navigate(BrowserDownloadRules.WorkuploadStartUrl(source));
                    }
                }
                catch(Exception error){if(!completion.Task.IsCompleted)completion.TrySetException(error);}
            };
            core.DownloadStarting+=(_,e)=>
            {
                if(completion.Task.IsCompleted||download!=null||!BrowserDownloadRules.IsDownloadUrl(e.DownloadOperation.Uri)){e.Cancel=true;return;}
                try
                {
                    string name=BrowserDownloadRules.ArchiveName(Path.GetFileName(e.ResultFilePath));Files.RejectLinkAncestors(request.StagePath);
                    if(File.Exists(request.StagePath))throw new IOException("取得先の途中ファイルが既に存在します。");
                    if(e.DownloadOperation.MimeType.Contains("html",StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("ファイルの代わりにHTMLが返されました。");
                    if(e.DownloadOperation.TotalBytesToReceive>(ulong)request.MaximumBytes)throw new InvalidDataException("取得容量が上限を超えています。");
                    e.ResultFilePath=request.StagePath;e.Handled=true;download=e.DownloadOperation;startTimer.Stop();int resumeAttempts=0;
                    void Update()
                    {
                        if(completion.Task.IsCompleted)return;
                        ulong? declared=download.TotalBytesToReceive;
                        if(declared>(ulong)request.MaximumBytes){completion.TrySetException(new InvalidDataException("取得容量が上限を超えています。"));return;}
                        long? total=declared==null?null:checked((long)declared.Value);
                        if(download.BytesReceived>request.MaximumBytes||total>request.MaximumBytes){completion.TrySetException(new InvalidDataException("取得容量が上限を超えています。"));return;}
                        progress?.Report(new(request.TransferId,"browser-receiving",download.BytesReceived,total));
                        if(download.State==CoreWebView2DownloadState.Completed)completion.TrySetResult(new(download.Uri,name,download.BytesReceived,total));
                        else if(download.State==CoreWebView2DownloadState.Interrupted)
                        {
                            if(download.CanResume&&resumeAttempts++<2)
                            {
                                try{download.Resume();}catch(Exception error){completion.TrySetException(new IOException(UiText.T("ダウンロードが中断しました：")+download.InterruptReason,error));}
                            }
                            else completion.TrySetException(new IOException(UiText.T("ダウンロードが中断しました：")+download.InterruptReason));
                        }
                    }
                    download.BytesReceivedChanged+=(_,_)=>Update();download.StateChanged+=(_,_)=>Update();Update();
                }
                catch(Exception error){e.Cancel=true;completion.TrySetException(error);}
            };
            core.ProcessFailed+=(_,e)=>completion.TrySetException(new IOException("Workupload browser process failed: "+e.ProcessFailedKind));
            if(BeforeNavigate!=null)await BeforeNavigate(core);
            // /start is the normal download endpoint. Its scripts run the automatic check
            // and start the file in this same session, without a Download click or cookie export.
            if(!completion.Task.IsCompleted){startTimer.Start();core.Navigate(startUrl);}
            return await completion.Task;
        }
        // Leave WebView2's event callback before cancelling an in-progress operation.
        finally{startTimer.Stop();if(download?.State==CoreWebView2DownloadState.InProgress)download.Cancel();web.Dispose();Close();}
    }
}

public sealed partial class MainWindow
{
    DownloadPipeline InteractivePipeline()=>new(store){BrowserDownload=DownloadInApp,WorkRegistered=_=>Dispatcher.InvokeAsync(async()=>await Refresh()),CompletedDownload=QueueDownloadedRegistration};
    async Task<BrowserDownloadResult> DownloadInApp(BrowserDownloadRequest request,IProgress<TransferProgress>? progress,CancellationToken ct)
    {
        string profile=Path.Combine(store.Root,"download-browser");Files.RejectLinkAncestors(profile);
        Task<BrowserDownloadResult> pending=await Dispatcher.InvokeAsync(()=>new BrowserDownloadWindow{Owner=this}.Receive(request,profile,progress,ct));
        return await pending;
    }
    async Task<TransferRow> ReceiveDownload(string id,IProgress<TransferProgress>? progress,CancellationToken ct)
    {
        var receiver=new Downloads(store);var transfer=BrowserDownloadRules.IsWorkuploadPage(receiver.Get(id).RequestUrl)?await receiver.ReceiveInBrowser(id,DownloadInApp,progress,ct):await receiver.Receive(id,progress,ct);
        await QueueDownloadedRegistration(id,ct);
        return transfer;
    }
}
