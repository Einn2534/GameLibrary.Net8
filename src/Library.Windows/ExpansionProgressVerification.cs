using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Library.Core;

namespace Library.Windows;

public sealed partial class MainWindow
{
    async Task VerifyExpansionProgressDisplay(List<object> results)
    {
        string work=selected!.Work.Id;Navigate("library");await Refresh();await Open(work);
        var started=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var resume=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> running=Run(async()=>{started.TrySetResult();await resume.Task;});
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));var sink=store.ExpansionProgress!;
        try
        {
            var sample=new ExpansionProgress(selected!.Artifacts.Single().Id,"進捗表示の試験","extracting",512,1024,5,10,50,"data/日本語.bin");sink.Report(sample);
            await WorkflowWait(()=>expansionProgressState.Last?.Phase=="extracting","streamed extraction progress");
            var bars=WorkflowTree(shell).OfType<ProgressBar>().Where(b=>AutomationProperties.GetName(b)==UiText.T("展開・検証の進捗")).ToArray();
            if(bars.Length!=2||bars.Any(b=>b.IsIndeterminate||b.Value!=50))throw new InvalidDataException("Global and popup progress bars did not show 50%");
            var labels=WorkflowTree(shell).OfType<TextBlock>().Where(t=>AutomationProperties.GetName(t)==UiText.T("展開・検証の処理件数")).ToArray();
            if(labels.Length!=2||labels.Any(t=>!t.Text.Contains("5 / 10",StringComparison.Ordinal)))throw new InvalidDataException("File counts were not visible in both progress views");
            sink.Report(sample with{Phase="verifying-content",Bytes=768,Files=7,Percent=null});
            await WorkflowWait(()=>expansionProgressState.Last?.Phase=="verifying-content","streamed verification progress");
            if(bars.Any(b=>b.IsIndeterminate||b.Value!=75)||!expansionProgressState.Heading.Contains(UiText.T("検証中（1/3）"),StringComparison.Ordinal))throw new InvalidDataException("Verification phase/byte percentage did not replace extraction");
            Content=null;var canvas=new Border{Width=1320,Height=900,Background=Background,Child=shell};
            try
            {
                canvas.Measure(new Size(1320,900));canvas.Arrange(new Rect(0,0,1320,900));canvas.UpdateLayout();var bitmap=new RenderTargetBitmap(1320,900,96,96,PixelFormats.Pbgra32);bitmap.Render(canvas);var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(bitmap));using var file=File.Create(Path.Combine(store.Root,"expansion-progress.png"));encoder.Save(file);
            }
            finally{canvas.Child=null;Content=shell;}
            results.Add(new{scenario="global-and-popup-live-progress-show-phase-percent-bytes-and-file-counts",passed=true,scope="Actual Run channel and shared WPF bindings during a controlled pending task. Display payloads are controlled; real 7-Zip/hash reporting is tested separately."});
            resume.TrySetCanceled();if(await running)throw new InvalidDataException("Controlled cancellation reported success");
            if(expansionProgressState.Last?.Phase!="cancelled")throw new InvalidDataException("Cancellation left a running progress label");
            sink.Report(sample with{Phase="complete",Percent=100});await Task.Delay(250);
            if(expansionProgressState.Last?.Phase!="cancelled")throw new InvalidDataException("Late disposed progress overwrote cancellation");
            await Run(()=>Task.CompletedTask);if(expansionProgressState.Visible)throw new InvalidDataException("Next operation retained stale expansion progress");
            results.Add(new{scenario="stopped-progress-ignores-late-callbacks-and-resets-for-next-operation",passed=true});
        }
        finally{resume.TrySetCanceled();await running;}
    }
}
