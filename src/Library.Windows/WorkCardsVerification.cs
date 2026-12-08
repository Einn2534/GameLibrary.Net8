using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Library.Core;

namespace Library.Windows;
public sealed partial class MainWindow
{
    static IEnumerable<DependencyObject> CardVisualTree(DependencyObject root)
    {
        yield return root;for(int i=0;i<VisualTreeHelper.GetChildrenCount(root);i++)foreach(var child in CardVisualTree(VisualTreeHelper.GetChild(root,i)))yield return child;
    }
    async Task VerifyEncryptedGameExpansion(List<object> results)
    {
        string input=Path.Combine(store.Root,"owned-encrypted-game"),archive=Path.Combine(store.Root,"owned-encrypted-game.7z");Directory.CreateDirectory(input);
        await File.WriteAllTextAsync(Path.Combine(input,"game.exe"),"Owned inert game extraction fixture; never executed.");
        await Files.Run(store.GetSettings().SevenZip,["a","-t7z","-mhe=on","-powned-fixture-password",archive,Path.Combine(input,"game.exe")]);
        var imported=await importer.Import(archive);await Refresh();await Open(imported.WorkId);
        if(selected!.Work.Kind!="unknown"||selected.Artifacts.Single().InspectionState!="unverified"||selected.Releases.Length!=0)throw new InvalidDataException("Expected header-encrypted archive with unknown content");
        Navigate("settings");var savedPassword=WorkflowField<PasswordBox>(content,"デフォルトの展開パスワード");savedPassword.Password="owned-fixture-password";
        await WorkflowClick("設定を保存",()=>ArchivePasswords.Resolve(store,"")=="owned-fixture-password");
        var restarted=new Store(store.Root);if(ArchivePasswords.Resolve(restarted,"")!="owned-fixture-password")throw new InvalidDataException("Default password was not persisted");
        using(var c=store.Open())if(((string)Store.Scalar(c,"SELECT value FROM Setting WHERE key='settings'")!).Contains("owned-fixture-password",StringComparison.Ordinal))throw new InvalidDataException("Default password was saved in plain text");
        Navigate("library");await Refresh();await Open(imported.WorkId);var summary=detail.Children[0];
        var secret=WorkflowField<PasswordBox>(summary,"展開パスワード（必要な場合、保存しません）");secret.Password="wrong-password";
        await WorkflowClick("ゲームを展開",()=>status.Text.StartsWith(UiText.T("失敗：")),summary,expectFailure:true);
        if(catalog.Detail(imported.WorkId).Installations.Length!=0||!WorkflowTree(detail.Children[0]).OfType<Button>().Any(b=>b.Content as string==UiText.T("ゲームを展開")))throw new InvalidDataException("Failed password switched the action to launch");
        secret.Clear();
        await WorkflowClick("ゲームを展開",()=>selected?.Work.Id==imported.WorkId&&selected.Installations.Length==1,summary);
        var current=catalog.Detail(imported.WorkId);
        if(current.Work.Kind!="game"||current.Releases.Length!=1||current.Artifacts.Single().Id!=imported.ArtifactId||!File.Exists(Path.Combine(current.Installations.Single().Root,"game.exe")))throw new InvalidDataException("Password retry did not classify and install the same game artifact");
        if(WorkflowTree(detail.Children[0]).OfType<Button>().Any(b=>b.Content as string==UiText.T("ゲームを展開"))||!WorkflowTree(detail.Children[0]).OfType<Button>().Any(b=>b.Content as string==UiText.T("ゲームを起動")))throw new InvalidDataException("Encrypted game extraction did not switch to launch");
        using(var c=store.Open())if(Store.Scalar(c,"SELECT workId FROM WorkFieldManual WHERE workId=$work AND field='kind'",null,("$work",imported.WorkId))!=null)throw new InvalidDataException("Automatic content discovery froze the manual kind");
        await importer.Import(archive,"owned-fixture-password");if(catalog.Detail(imported.WorkId).Releases.Length!=1)throw new InvalidDataException("Retry duplicated the game release");
        results.Add(new{scenario="encrypted-game-password-failure-retry-keeps-identity-and-switches-to-launch",passed=true,scope="Actual summary button, owned header-encrypted 7z, wrong/correct password, real extraction and same Work/Artifact IDs. Inert exe is never launched."});
        Navigate("settings");if(WorkflowField<PasswordBox>(content,"デフォルトの展開パスワード").Password!="owned-fixture-password")throw new InvalidDataException("Settings did not restore the masked default password");
        WorkflowTree(content).OfType<Button>().Single(b=>b.Content as string==UiText.T("デフォルトパスワードをクリア")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        await WorkflowClick("設定を保存",()=>ArchivePasswords.Resolve(store,"")=="");
        results.Add(new{scenario="default-archive-password-settings-encrypted-persistence-explicit-override-blank-fallback-and-clear",passed=true,scope="Actual Settings controls, per-user DPAPI persistence, new Store read, explicit wrong password takes priority, blank field extracts with the saved default, then settings clear. No real user password is logged."});
    }
    async Task VerifyWorkCards(string work,List<object> results)
    {
        var settings=store.GetSettings();
        var service=new WorkMetadata(store);var info=service.Get(work);byte[] cover=service.ReadThumbnail(work);var dimensions=WorkImageDecoder.Decode(cover);
        if(info.ManualThumbnail||info.Thumbnail==null||info.Error!=null||dimensions.Width<=0)throw new InvalidDataException("Registration did not automatically fetch and decode its cover without ffprobe.");
        string source=info.Sources.Single(s=>s.Provider=="kimochi").Id;int calls=0;var decode=store.WorkImageDecoder;store.WorkImageDecoder=bytes=>{calls++;return WorkImageDecoder.Decode(bytes);};
        try{await service.ApplyCachedSource(work,source);}finally{store.WorkImageDecoder=decode;}
        if(calls!=0||service.Get(work).Thumbnail!=info.Thumbnail)throw new InvalidDataException("Registration retry replaced a verified cached cover.");
        bool corruptRejected=false;try{WorkImageDecoder.Decode(cover[..Math.Min(24,cover.Length)]);}catch(InvalidDataException){corruptRejected=true;}
        if(!corruptRejected)throw new InvalidDataException("Truncated image was accepted.");
        string webp=Path.Combine(store.Root,"owned-color.webp");await File.WriteAllBytesAsync(webp,Convert.FromBase64String("UklGRjgAAABXRUJQVlA4ICwAAADQAQCdASoEAAQAAgA0JaACdLoB+AADsAD+5Qr/+IanHH1Xf/FnIxHZeAAAAA=="));
        await service.SetThumbnail(work,webp);var normalized=service.ReadThumbnail(work);var webpDimensions=WorkImageDecoder.Decode(normalized);
        if(webpDimensions.Format!="png"||webpDimensions.Width!=4||webpDimensions.Height!=4||!service.Get(work).Thumbnail!.EndsWith(".png",StringComparison.Ordinal))throw new InvalidDataException("WebP cover was not saved as a verified PNG.");
        results.Add(new{scenario="webp-cover-normalized-to-verified-png-without-video-tools",passed=true,webpDimensions,scope="Embedded owned four-pixel-square solid-color WebP; native decoder, PNG encoding, saved hash and full pixel decode."});
        await service.SetThumbnail(work,info.Thumbnail);await service.ApplyCachedSource(work,source);if(!service.Get(work).ManualThumbnail)throw new InvalidDataException("Automatic cover overwrote manual priority.");
        results.Add(new{scenario="registration-auto-cover-without-ffprobe-cache-retry-and-manual-priority",passed=true,dimensions,info.ThumbnailHash,scope="Owned inert archive and synthetic article association with real Steam cover HTTP bytes; native WPF decoding and full hash verification."});
        var beforeOfficial=service.Get(work);catalog.SetTag("work",[work],"Owned official attribute","exclude");catalog.SetTag("work",[work],"Owned manual attribute","add");await Open(work);
        await WorkflowClick("公式ストアのタグを再取得",()=>operation==null&&status.Text==UiText.T("公式ストアのタグを保存しました。手動設定を優先しています。"),detail);
        var refreshed=catalog.Detail(work);if(refreshed.Work.Tags.Contains("Owned official attribute")||!refreshed.Work.Tags.Contains("Owned manual attribute")||!refreshed.Work.Tags.Contains("Owned RPG")||service.Get(work).Thumbnail!=beforeOfficial.Thumbnail)throw new InvalidDataException("Official refresh changed manual choices, article tags or cover");
        results.Add(new{scenario="official-store-tag-refresh-button-preserves-manual-choices-article-and-cover",passed=true,scope="Actual WPF refresh button and SQLite with owned injected official-store tag response."});
        CloseWorkPopup();search.Text="";await Refresh();await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ContextIdle);works.UpdateLayout();
        var grid=CardVisualTree(works).OfType<UniformGrid>().Single();if(grid.Columns!=2||works.View!=null||workPopup.Visibility!=Visibility.Collapsed)throw new InvalidDataException("Library is not the two-column card view.");
        var image=CardVisualTree(works).OfType<WorkCoverImage>().Single(i=>i.WorkId==work);await WorkflowWait(()=>image.Source!=null,"verified card cover");
        var cards=CardVisualTree(works).OfType<WorkCard>().ToArray();if(cards.Length<2||Math.Abs(cards[0].TranslatePoint(new Point(),works).Y-cards[1].TranslatePoint(new Point(),works).Y)>1||cards[1].TranslatePoint(new Point(),works).X<=cards[0].TranslatePoint(new Point(),works).X)throw new InvalidDataException("First cards do not occupy two columns.");
        // Render benign verification fixtures only. No native app input or game execution.
        sorting.SelectedItem=sorting.Items.Cast<Choice>().Single(choice=>choice.Id=="updated");await Refresh();contentScroll.ScrollToTop();await WorkflowWait(()=>CardVisualTree(works).OfType<WorkCoverImage>().Any(image=>image.WorkId==work&&image.Source!=null),"refreshed card cover");await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Render);
        void Capture(string name,int width,int height)
        {
            Content=null;var canvas=new Border{Width=width,Height=height,Background=Background,Child=shell};
            try{canvas.Measure(new Size(width,height));canvas.Arrange(new Rect(0,0,width,height));canvas.UpdateLayout();var bitmap=new RenderTargetBitmap(width,height,96,96,PixelFormats.Pbgra32);bitmap.Render(canvas);var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(bitmap));using var file=File.Create(Path.Combine(store.Root,name));encoder.Save(file);}
            finally{canvas.Child=null;Content=shell;}
        }
        Capture("library-cards.png",1320,1600);works.SelectedItem=works.Items.Cast<WorkRow>().Single(row=>row.Id==work);works.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,PresentationSource.FromVisual(this),0,Key.Enter){RoutedEvent=Keyboard.PreviewKeyDownEvent});
        await WorkflowWait(()=>workPopup.Visibility==Visibility.Visible&&selected?.Work.Id==work,"card Enter opens popup");if(workPopupScroll.Content!=detail||shell.Children.OfType<UIElement>().Where(child=>child!=workPopup).Any(child=>child.IsEnabled))throw new InvalidDataException("Popup did not isolate its details.");
        await WorkflowWait(()=>CardVisualTree(detail).OfType<WorkCoverImage>().Any(image=>image.Source!=null),"popup cover");Capture("library-detail-popup.png",1320,900);RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,PresentationSource.FromVisual(this),0,Key.Escape){RoutedEvent=Keyboard.PreviewKeyDownEvent});if(workPopup.Visibility!=Visibility.Collapsed)throw new InvalidDataException("Escape did not close the popup.");
        await Open(work);WorkflowTree(workPopup).OfType<Button>().Single(button=>button.Content as string==UiText.T("閉じる")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));if(workPopup.Visibility!=Visibility.Collapsed)throw new InvalidDataException("Close did not dismiss popup.");
        await Open(work);Navigate("settings");if(workPopup.Visibility!=Visibility.Collapsed)throw new InvalidDataException("Navigation retained popup.");Navigate("library");await Refresh();
        results.Add(new{scenario="legacy-two-column-covers-and-centered-detail-popup",passed=true,cards=cards.Length,columns=grid.Columns,scope="Actual WPF visual tree, verified cached cover, Enter/Escape/Close/navigation, benign fixture screenshots. Programmatic rendering; no physical input claim."});
    }
}
