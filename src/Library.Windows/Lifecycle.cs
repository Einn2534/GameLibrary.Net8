using System.ComponentModel;

namespace Library.Windows;

public sealed partial class MainWindow
{
    TaskCompletionSource? operationFinished;
    Task? startupRecovery;
    Exception? startupRecoveryError;
    readonly System.Windows.Controls.Button retryStartupRecovery=new(){Content=UiText.T("起動時の復旧を再試行"),Visibility=System.Windows.Visibility.Collapsed};
    bool closingRequested,closeAllowed;
    async void OnClosingRequested(object? sender,CancelEventArgs e)
    {
        if(closeAllowed||(operation==null&&downloadCancellation==null&&launchCancellation==null&&(registrationTask==null||registrationTask.IsCompleted)&&(startupRecovery==null||startupRecovery.IsCompleted)&&(automaticMediaTask==null||automaticMediaTask.IsCompleted))){lifetime.Cancel();jobTimer.Stop();debounce.Stop();return;}
        e.Cancel=true;if(closingRequested)return;closingRequested=true;operation?.Cancel();lifetime.Cancel();status.Text=UiText.T("処理の停止と復旧記録の保存を待っています。完了すると終了します。");
        try
        {
            var pending=new List<Task>();if(operation!=null&&operationFinished!=null)pending.Add(operationFinished.Task);if(downloadFinished!=null)pending.Add(downloadFinished.Task);if(launchFinished!=null)pending.Add(launchFinished.Task);if(registrationTask!=null)pending.Add(registrationTask);if(startupRecovery!=null)pending.Add(startupRecovery);if(automaticMediaTask!=null)pending.Add(automaticMediaTask);await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(30));
            closeAllowed=true;Close();
        }
        catch(TimeoutException){status.Text=UiText.T("停止処理がまだ終了していません。ファイルと復旧記録を保持して待機しています。少し待ってから終了を再試行してください。");}
    }
}
