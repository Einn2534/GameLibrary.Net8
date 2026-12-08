using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Windows;
using Library.Core;

namespace Library.Windows;

public sealed partial class MainWindow
{
    async Task VerifyConcurrentOperations(List<object> results)
    {
        bool timerWasRunning=jobTimer.IsEnabled;jobTimer.Stop();
        string archive=Path.Combine(store.Root,"parallel-extract.zip");using(var zip=ZipFile.Open(archive,ZipArchiveMode.Create)){using var writer=new StreamWriter(zip.CreateEntry("game.exe").Open());writer.Write("Owned inert extraction fixture; never executed.");}
        var imported=await importer.Import(archive);string input=Path.Combine(store.Root,"parallel-launch");Directory.CreateDirectory(input);
        string probe=Path.GetFullPath("artifacts/fixtures/OwnedLaunchProbe.exe"),exe=Path.Combine(input,"OwnedLaunchProbe.exe");bool realLaunch=File.Exists(probe);
        if(realLaunch)File.Copy(probe,exe);else await File.WriteAllTextAsync(exe,"Owned inert launch-preparation fixture; never executed.");
        await File.WriteAllTextAsync(Path.Combine(input,"UnityCrashHandler64.exe"),"Owned inert Unity helper fixture; never executed.");
        var game=await importer.Import(input);var install=catalog.Detail(game.WorkId).Installations.Single();
        if(install.Executable!=null||new InstallationSafety(store).GetExecutableOptions(install.Id).Suggested!=exe)throw new InvalidDataException("First launch did not suggest the main exe beside Unity's helper");
        await Open(game.WorkId);if(!WorkflowTree(detail.Children[0]).OfType<System.Windows.Controls.Button>().Any(b=>b.Content as string==UiText.T("起動対象を変更")))throw new InvalidDataException("Summary does not expose executable selection");
        Navigate("library");await Refresh();await Open(imported.WorkId);
        var extracting=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var receiving=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);using var releaseExtraction=new ManualResetEventSlim();var releaseDownload=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool>? foreground=null,download=null;Task? launch=null;CancellationTokenSource? originalForeground=null;string? transfer=null;
        try
        {
            foreground=Run(async()=>{var ct=operation!.Token;var service=new Importer(store){Boundary=phase=>{if(phase=="extracting"){extracting.TrySetResult();releaseExtraction.Wait(ct);}}};await service.Expand(imported.ArtifactId,ct:ct);});
            await extracting.Task.WaitAsync(TimeSpan.FromSeconds(10));originalForeground=operation;
            download=RunDownload(async ct=>
            {
                var receiver=new Downloads(store);transfer=await receiver.Create("https://workupload.com/file/UiConcurrentFixture",ct);
                await receiver.ReceiveInBrowser(transfer,async(request,_,token)=>
                {
                    byte[] bytes=await File.ReadAllBytesAsync(archive,token);int half=bytes.Length/2;await File.WriteAllBytesAsync(request.StagePath,bytes[..half],token);receiving.TrySetResult();await releaseDownload.Task.WaitAsync(token);await File.WriteAllBytesAsync(request.StagePath,bytes,token);return new("https://download.workupload.com/download/owned.zip","owned.zip",bytes.Length,bytes.Length);
                },ct:ct);
            });
            await receiving.Task.WaitAsync(TimeSpan.FromSeconds(10));if(foreground.IsCompleted||operation!=originalForeground||downloadCancellation==null)throw new InvalidDataException("Download and expansion did not overlap");
            bool duplicateStarted=false;if(await RunDownload(_=>{duplicateStarted=true;return Task.CompletedTask;})||duplicateStarted)throw new InvalidDataException("A duplicate download replaced the active task");
            if(realLaunch)
            {
                launch=LaunchCardGame(install);await WorkflowWait(()=>File.Exists(Path.Combine(input,"owned-launch-proof.txt")),"owned real game process starts while download and expansion run");
                if(foreground.IsCompleted||download.IsCompleted||operation!=originalForeground)throw new InvalidDataException("Real game launch waited for other work or replaced its token");
                int pid=int.Parse(await File.ReadAllTextAsync(Path.Combine(input,"owned-launch-proof.txt")));try{using var child=Process.GetProcessById(pid);await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));}catch(ArgumentException){}
                // This windowless probe has no audio session. Stop only its volume-search/preparation task after it exits.
                stopLaunch.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));await launch.WaitAsync(TimeSpan.FromSeconds(10));
                if(originalForeground!.IsCancellationRequested||downloadCancellation!.IsCancellationRequested)throw new InvalidDataException("Stopping launch preparation cancelled another task");
            }
            else
            {
                if(!await RunLaunch(install.ArtifactId,async ct=>{if(await new InstallationSafety(store).Verify(install.Id,ct:ct)!=exe)throw new InvalidDataException("Launch preparation path changed");}))throw new InvalidDataException("Independent launch preparation was blocked");
            }
            stopDownload.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));if(await download)throw new InvalidDataException("Stopped download reported success");
            if(operation!=originalForeground||originalForeground!.IsCancellationRequested||foreground.IsCompleted||new Downloads(store).Get(transfer!).State!="cancelled")throw new InvalidDataException("Stopping download cancelled expansion or lost transfer state");
            releaseExtraction.Set();if(!await foreground)throw new InvalidDataException("Expansion did not continue after stopping download");
            results.Add(new{scenario="download-expansion-and-game-launch-overlap-with-independent-stop",passed=true,realOwnedExeLaunched=realLaunch,scope=realLaunch?"Actual Run/RunDownload/LaunchCardGame handlers, real SQLite/ZIP/7-Zip, streaming synthetic browser bytes and an owned windowless self-contained exe that writes a marker and exits. No user game is launched.":"Actual task handlers, real SQLite/ZIP/7-Zip and launch verification of an inert exe; the exe is not executed without the optional owned launch probe."});
            results.Add(new{scenario="first-launch-auto-selects-main-exe-beside-unity-helper-and-exposes-manual-choice",passed=true,realOwnedExeLaunched=realLaunch});
            var downloadStarted=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var workStarted=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            download=RunDownload(async ct=>{downloadStarted.TrySetResult();await Task.Delay(Timeout.Infinite,ct);});foreground=Run(async()=>{var ct=operation!.Token;workStarted.TrySetResult();await Task.Delay(Timeout.Infinite,ct);});
            await Task.WhenAll(downloadStarted.Task,workStarted.Task);stop.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));if(await foreground||downloadCancellation==null||downloadCancellation.IsCancellationRequested||download.IsCompleted)throw new InvalidDataException("Stopping foreground work cancelled the download");
            stopDownload.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));await download;
            results.Add(new{scenario="foreground-stop-leaves-download-running-and-both-can-stop-independently",passed=true});
            var registrationReleased=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var registrationStarted=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var previousRegistration=registrationTask;
            var registering=Run(async()=>{registrationStarted.TrySetResult();await registrationReleased.Task;});registrationTask=registering;
            try
            {
                await registrationStarted.Task;tagName.Text="queued-old-draft";bool manualStarted=false;var queued=RunExpansion(()=>{manualStarted=true;return Task.CompletedTask;});
                if(queued.IsCompleted||waitingExpansion!=1)throw new InvalidDataException("Manual expansion was rejected instead of waiting for registration");
                tagName.Text="queued-new-draft";registrationReleased.TrySetResult();if(!await queued||!manualStarted)throw new InvalidDataException("Manual expansion did not get priority after registration");
                await ReopenAfterOperation(selected!.Work.Id);if(tagName.Text!="queued-new-draft")throw new InvalidDataException("Queued expansion overwrote a newer detail draft");
            }
            finally{registrationReleased.TrySetResult();await registering;registrationTask=previousRegistration;}
            results.Add(new{scenario="manual-expansion-waits-for-registration-and-preserves-newer-detail-draft",passed=true});
        }
        finally
        {
            releaseExtraction.Set();releaseDownload.TrySetCanceled();downloadCancellation?.Cancel();launchCancellation?.Cancel();operation?.Cancel();if(download!=null)await download;if(foreground!=null)await foreground;if(launch!=null)await launch;if(timerWasRunning)jobTimer.Start();
        }
    }
}
