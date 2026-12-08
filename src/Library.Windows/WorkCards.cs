using System.IO;
using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Library.Core;
using Library.Host;
using Microsoft.Win32;

namespace Library.Windows;

// Load only verified local covers; rendering the library never starts an HTTP request.
public sealed class WorkCoverImage:Image
{
    public static readonly DependencyProperty WorkIdProperty=DependencyProperty.Register(nameof(WorkId),typeof(string),typeof(WorkCoverImage),new PropertyMetadata("",Changed));
    public string WorkId {get=>(string)GetValue(WorkIdProperty);set=>SetValue(WorkIdProperty,value);}
    int generation;
    public WorkCoverImage(){Stretch=Stretch.Uniform;Loaded+=(_,_)=>Reload();Unloaded+=(_,_)=>{generation++;Source=null;};}
    static void Changed(DependencyObject value,DependencyPropertyChangedEventArgs args){if(value is WorkCoverImage image&&image.IsLoaded)image.Reload();}
    async void Reload()
    {
        int current=++generation;string work=WorkId;Source=null;
        if(work.Length==0||TryFindResource("LibraryStore") is not Store store)return;
        try
        {
            var image=await Task.Run(()=>
            {
                var metadata=new WorkMetadata(store);if(metadata.Get(work).Thumbnail==null)return null;
                using var bytes=new MemoryStream(metadata.ReadThumbnail(work));var bitmap=new BitmapImage();bitmap.BeginInit();bitmap.CacheOption=BitmapCacheOption.OnLoad;bitmap.DecodePixelWidth=640;bitmap.StreamSource=bytes;bitmap.EndInit();bitmap.Freeze();return bitmap;
            });
            if(current==generation&&IsLoaded){Source=image;ToolTip=null;}
        }
        catch(Exception e)when(e is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException or ArgumentException or FormatException or InvalidOperationException or KeyNotFoundException or System.Runtime.InteropServices.COMException)
        {if(current==generation&&IsLoaded)ToolTip=UiText.T("保存画像を表示できません：")+UiText.Diagnostic(e.Message);}
    }
}

public sealed class WorkCard:Border
{
    static SolidColorBrush Color(string hex)=>new((Color)ColorConverter.ConvertFromString(hex));
    public WorkCard()
    {
        BorderBrush=Color("#D7D7D7");BorderThickness=new Thickness(1);CornerRadius=new CornerRadius(8);Padding=new Thickness(10);MinHeight=460;Background=Brushes.White;Cursor=Cursors.Hand;
        var body=new StackPanel();Child=body;
        var cover=new WorkCoverImage();cover.SetBinding(WorkCoverImage.WorkIdProperty,new Binding(nameof(WorkRow.Id)));
        body.Children.Add(new Border{Height=310,Background=Color("#F3F5F7"),BorderBrush=Color("#E4E7EB"),BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(6),Padding=new Thickness(4),Child=new Border{Background=Brushes.White,BorderBrush=Color("#EEF1F4"),BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(4),Child=cover}});
        var title=new TextBlock{FontSize=18,FontWeight=FontWeights.Bold,TextWrapping=TextWrapping.Wrap,MaxHeight=52,TextTrimming=TextTrimming.CharacterEllipsis,Margin=new Thickness(0,10,0,4)};title.SetBinding(TextBlock.TextProperty,new Binding(nameof(WorkRow.Title)));title.SetBinding(ToolTipProperty,new Binding(nameof(WorkRow.Title)));body.Children.Add(title);
        var badges=new WrapPanel();var state=new TextBlock{FontSize=12,Margin=new Thickness(0)};badges.Children.Add(new Border{Background=Color("#EAF0F7"),CornerRadius=new CornerRadius(10),Padding=new Thickness(8,3,8,3),Margin=new Thickness(0,0,8,4),Child=state});
        var kind=new TextBlock{FontSize=12};badges.Children.Add(kind);body.Children.Add(badges);DataContextChanged+=(_,_)=>{if(DataContext is WorkRow row){state.Text=StatesLabel(row.State);kind.Text=UiText.T(row.Kind switch{"game"=>"ゲーム","video"=>"動画集","mixed"=>"混在",_=>"未分類"});}};
        var media=new TextBlock{Foreground=Color("#64758D"),FontSize=12};DataContextChanged+=(_,_)=>{if(DataContext is WorkRow row){media.Text=row.MatchCount>0?UiText.MediaSummary(row.MediaSummary):UiText.F($"動画 {row.MediaCount}本");media.Visibility=row.MediaCount>0?Visibility.Visible:Visibility.Collapsed;}};body.Children.Add(media);
        var description=new TextBlock{TextWrapping=TextWrapping.Wrap,MaxHeight=56,TextTrimming=TextTrimming.CharacterEllipsis};description.SetBinding(TextBlock.TextProperty,new Binding(nameof(WorkRow.Description)));body.Children.Add(description);
        var tags=new TextBlock{TextWrapping=TextWrapping.Wrap,MaxHeight=48,FontSize=12,Margin=new Thickness(0)};DataContextChanged+=(_,_)=>tags.Text=DataContext is WorkRow row?string.Join("  ·  ",row.Tags):"";
        body.Children.Add(new Border{Background=Color("#FAFAFA"),BorderBrush=Color("#DCDCDC"),BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(6),Padding=new Thickness(8,5,8,5),Margin=new Thickness(0,8,0,0),Child=tags});
    }
    static string StatesLabel(string state)=>UiText.T(state switch{"available"=>"利用可能","partial"=>"一部利用可能","stored"=>"保管のみ","missing"=>"ファイル不在","offline"=>"ドライブ不在","changed"=>"内容変更","unavailable"=>"アクセス不可","unverified"=>"内容未確認",_=>state});
}

public sealed partial class MainWindow
{
    readonly Grid workPopup=new(){Visibility=Visibility.Collapsed,Background=Brush("#99000000"),Focusable=true};
    readonly ScrollViewer workPopupScroll=new(){VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled};
    IInputElement? popupPreviousFocus;
    UIElement WorkSummary(WorkDetail work)
    {
        var body=new StackPanel();body.Resources["LibraryStore"]=store;
        body.Children.Add(new Border{Height=156,Background=Brush("#F3F5F7"),BorderBrush=Brush("#E4E7EB"),BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(6),ClipToBounds=true,Child=new WorkCoverImage{WorkId=work.Work.Id,Stretch=Stretch.UniformToFill}});
        body.Children.Add(new TextBlock{Text=work.Work.Title,FontSize=17,FontWeight=FontWeights.Bold,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,10,0,4)});
        body.Children.Add(new TextBlock{Text=UiText.T(work.Work.Kind switch{"game"=>"ゲーム","video"=>"動画集","mixed"=>"混在",_=>"未分類"}),FontSize=12,Foreground=Brush("#6B7280")});
        body.Children.Add(new TextBlock{Text=work.Work.Description,TextWrapping=TextWrapping.Wrap,MaxHeight=56,TextTrimming=TextTrimming.CharacterEllipsis});
        if(work.Installations.Length==1)
        {
            var install=work.Installations[0];body.Children.Add(new TextBlock{Text=install.Root,FontSize=11,Foreground=Brush("#666666"),TextTrimming=TextTrimming.CharacterEllipsis,ToolTip=install.Root});body.Children.Add(AsyncButton(UiText.T("ゲームを起動"),()=>LaunchCardGame(install)));
            body.Children.Add(AsyncButton(UiText.T("起動対象を変更"),()=>ChooseCardExecutable(work.Work.Id,install)));
        }
        else if(work.Installations.Length==0&&(work.Work.Kind is "game" or "mixed" or "unknown"))
        {
            var archives=work.Artifacts.Where(a=>a.Format is ".zip" or ".rar" or ".7z").ToArray();
            if(archives.Length>0)
            {
                var choice=new ComboBox{ItemsSource=archives.Select(a=>new Choice(a.Id,$"{Path.GetFileName(a.Locations.FirstOrDefault()??a.Id)} · {a.Bytes:N0} bytes")).ToArray(),SelectedIndex=archives.Length==1?0:-1};
                if(archives.Length>1)Label(body,UiText.T("展開する保管物"),choice);
                var secret=new PasswordBox();Label(body,UiText.T("展開パスワード（必要な場合、保存しません）"),secret);
                body.Children.Add(AsyncButton(UiText.T("ゲームを展開"),async()=>
                {
                    if(choice.SelectedItem is not Choice picked){status.Text=UiText.T("展開する保管物を選択してください。");return;}
                    var artifact=archives.Single(a=>a.Id==picked.Id);string value=secret.Password;
                    if(await RunExpansion(()=>ExpandStoredArtifact(work,artifact,null,value,operation!.Token),UiText.T("展開と検証が完了しました。"))){await ReopenAfterOperation(work.Work.Id);await Refresh();}
                }));
            }
        }
        Chips(body,work.Work.Tags);
        return new Border{BorderBrush=Brush("#D7D7D7"),BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(8),Padding=new Thickness(12),Background=Brushes.White,Child=body};
    }
    async Task LaunchCardGame(InstallationRow install)
    {
        await RunLaunch(install.ArtifactId,async ct=>
        {
            var safety=new InstallationSafety(store);string exe;
            if(install.Executable==null&&safety.GetExecutableOptions(install.Id).Suggested==null)
            {
                string? chosen=await Dispatcher.InvokeAsync(()=>PickCardExecutable(install));
                if(chosen==null){await Dispatcher.InvokeAsync(()=>launchActivity.Text=UiText.T("起動対象の選択をキャンセルしました。"));return;}
                exe=await safety.ChooseExecutable(install.Id,chosen,ct);
            }
            else exe=await safety.Verify(install.Id,ct:ct);
            ct.ThrowIfCancellationRequested();var process=Process.Start(new ProcessStartInfo(exe){UseShellExecute=true,WorkingDirectory=Path.GetDirectoryName(exe)!})??throw new IOException(UiText.T("起動できません。"));bool adjusted=await new AudioSessionVolumeService().SetLaunchVolumeAsync(process.Id,null,null,null,store.GetSettings().VolumePercent,ct);await Dispatcher.InvokeAsync(()=>launchActivity.Text=adjusted?UiText.T("ゲームを起動し、音量を調整しました。"):UiText.T("ゲームを起動しました。音量セッションが見つかりませんでした。"));
        });
    }
    string? PickCardExecutable(InstallationRow install)
    {
        var options=new InstallationSafety(store).GetExecutableOptions(install.Id);string? initial=install.Executable??options.Suggested;
        var dialog=new OpenFileDialog{Filter=UiText.T("実行ファイル|*.exe"),InitialDirectory=initial==null?install.Root:Path.GetDirectoryName(initial),FileName=initial==null?"":Path.GetFileName(initial)};
        return dialog.ShowDialog(this)==true?Path.GetFullPath(dialog.FileName):null;
    }
    async Task ChooseCardExecutable(string work,InstallationRow install)
    {
        string? exe=PickCardExecutable(install);if(exe==null)return;
        if(await Run(async()=>{await new InstallationSafety(store).ChooseExecutable(install.Id,exe,operation!.Token);},UiText.T("検証した起動対象を保存しました。")))await ReopenAfterOperation(work);
    }
    void ConfigureWorkCards()
    {
        works.Resources["LibraryStore"]=store;works.View=null;works.SelectionMode=SelectionMode.Extended;works.Background=Brushes.Transparent;works.BorderThickness=new Thickness(0);works.Padding=new Thickness(0);works.HorizontalContentAlignment=HorizontalAlignment.Stretch;
        ScrollViewer.SetVerticalScrollBarVisibility(works,ScrollBarVisibility.Disabled);ScrollViewer.SetHorizontalScrollBarVisibility(works,ScrollBarVisibility.Disabled);
        works.ItemsPanel=(ItemsPanelTemplate)XamlReader.Parse("<ItemsPanelTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'><UniformGrid Columns='2'/></ItemsPanelTemplate>");
        works.ItemTemplate=(DataTemplate)XamlReader.Parse("<DataTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:local='clr-namespace:Library.Windows;assembly=GameLibrary.Windows'><local:WorkCard/></DataTemplate>");
        var style=new Style(typeof(ListViewItem));style.Setters.Add(new Setter(HorizontalContentAlignmentProperty,HorizontalAlignment.Stretch));style.Setters.Add(new Setter(VerticalContentAlignmentProperty,VerticalAlignment.Stretch));style.Setters.Add(new Setter(MarginProperty,new Thickness(0,0,12,12)));style.Setters.Add(new Setter(PaddingProperty,new Thickness(0)));
        style.Setters.Add(new Setter(Control.TemplateProperty,XamlReader.Parse("<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='ListViewItem'><Border x:Name='Selection' BorderThickness='2' BorderBrush='Transparent' CornerRadius='10' Padding='1'><ContentPresenter HorizontalAlignment='Stretch' VerticalAlignment='Stretch'/></Border><ControlTemplate.Triggers><Trigger Property='IsSelected' Value='True'><Setter TargetName='Selection' Property='BorderBrush' Value='#407DB9'/></Trigger><Trigger Property='IsMouseOver' Value='True'><Setter TargetName='Selection' Property='Background' Value='#EAF0F7'/></Trigger></ControlTemplate.Triggers></ControlTemplate>")));works.ItemContainerStyle=style;
        AutomationProperties.SetName(works,UiText.T("作品一覧"));
        works.MouseLeftButtonUp+=async(_,e)=>{if(Keyboard.Modifiers!=ModifierKeys.None)return;var item=ItemsControl.ContainerFromElement(works,e.OriginalSource as DependencyObject);if(item is ListViewItem {DataContext:WorkRow row})await Open(row.Id);};
        works.PreviewKeyDown+=async(_,e)=>{if(e.Key is Key.Enter or Key.Space&&Keyboard.Modifiers==ModifierKeys.None&&works.SelectedItem is WorkRow row){e.Handled=true;await Open(row.Id);}};
    }
    void InitializeWorkPopup()
    {
        Grid.SetColumnSpan(workPopup,2);Panel.SetZIndex(workPopup,100);shell.Children.Add(workPopup);KeyboardNavigation.SetTabNavigation(workPopup,KeyboardNavigationMode.Cycle);
        var frame=new Border{Width=460,MaxHeight=650,Margin=new Thickness(24),Padding=new Thickness(12),Background=Brush("#F5F5F5"),BorderBrush=Brush("#BDBDBD"),BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(8),VerticalAlignment=VerticalAlignment.Center,HorizontalAlignment=HorizontalAlignment.Center};workPopup.Children.Add(frame);
        var layout=new DockPanel{LastChildFill=true};frame.Child=layout;var close=Button(UiText.T("閉じる"),CloseWorkPopup);close.HorizontalAlignment=HorizontalAlignment.Right;DockPanel.SetDock(close,Dock.Top);layout.Children.Add(close);
        var feedback=new StackPanel();var message=new TextBlock{TextWrapping=TextWrapping.Wrap,MaxHeight=70};message.SetBinding(TextBlock.TextProperty,new Binding(nameof(TextBlock.Text)){Source=status});message.SetBinding(TextBlock.ForegroundProperty,new Binding(nameof(TextBlock.Foreground)){Source=status});feedback.Children.Add(message);feedback.Children.Add(ConcurrentPopupControls());feedback.Children.Add(ExpansionProgressView());var cancel=Button(UiText.T("処理を停止"),()=>stop.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent)));cancel.SetBinding(VisibilityProperty,new Binding(nameof(Visibility)){Source=stop});feedback.Children.Add(cancel);DockPanel.SetDock(feedback,Dock.Bottom);layout.Children.Add(feedback);
        workPopupScroll.Content=detail;layout.Children.Add(workPopupScroll);workPopup.MouseDown+=(_,e)=>{if(e.OriginalSource==workPopup)CloseWorkPopup();};PreviewKeyDown+=(_,e)=>{if(e.Key==Key.Escape&&workPopup.Visibility==Visibility.Visible){CloseWorkPopup();e.Handled=true;}};
    }
    void ShowWorkPopup(bool retainScroll)
    {
        bool opening=workPopup.Visibility!=Visibility.Visible;if(opening)popupPreviousFocus=Keyboard.FocusedElement;
        workPopup.Visibility=Visibility.Visible;foreach(var child in shell.Children.OfType<UIElement>().Where(child=>child!=workPopup))child.IsEnabled=false;
        if(!retainScroll)workPopupScroll.ScrollToTop();if(opening)workPopup.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
    }
    void CloseWorkPopup()
    {
        detailSequence++;workPopup.Visibility=Visibility.Collapsed;foreach(var child in shell.Children.OfType<UIElement>().Where(child=>child!=workPopup))child.IsEnabled=true;
        if(popupPreviousFocus is {} previous){Keyboard.Focus(previous);popupPreviousFocus=null;}
    }
}
