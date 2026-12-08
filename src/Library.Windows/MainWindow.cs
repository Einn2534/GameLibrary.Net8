using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Automation;
using System.Windows.Data;
using System.Windows.Threading;
using System.IO;
using System.Diagnostics;
using System.Text.Json;
using Library.Core;
using Library.Host;
using Microsoft.Win32;

namespace Library.Windows;
public sealed partial class MainWindow:Window
{
 readonly Store store;readonly Catalog catalog;readonly Importer importer;readonly Grid shell=new();readonly StackPanel content=new();readonly StackPanel libraryPanel=new();readonly TextBlock status=new(){TextWrapping=TextWrapping.Wrap};readonly Button stop=new(){Content=UiText.T("処理を停止"),Visibility=Visibility.Collapsed};readonly TextBox search=new();readonly ComboBox kinds=new();readonly ComboBox sorting=new();readonly TextBox tagFilter=new();readonly ListView works=new();readonly StackPanel detail=new();readonly TextBlock count=new();readonly TextBox importPath=new();readonly PasswordBox password=new();readonly ListView media=new();readonly ComboBox tagName=new(){IsEditable=true};readonly ComboBox tagTarget=new();readonly ListBox jobs=new();readonly CancellationTokenSource lifetime=new();readonly DispatcherTimer debounce=new(){Interval=TimeSpan.FromMilliseconds(60)};readonly DispatcherTimer jobTimer=new(){Interval=TimeSpan.FromSeconds(1)};CancellationTokenSource? operation;WorkDetail? selected;int page;string screen="library";bool rendering;
 record Choice(string Id,string Name){public override string ToString()=>Name;}
 record Target(string Id,string Name){public override string ToString()=>Name;}
 readonly ScrollViewer contentScroll=new(){VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled};
 public MainWindow(string root,bool benchmark=false,bool benchmarkExit=false,bool benchmarkBackground=false,bool verifyDrafts=false,bool verifyLocalization=false,bool verifyWorkflows=false)
 {
  Title=UiText.T("GameLibrary — ネイティブ");Width=1320;Height=900;MinWidth=950;MinHeight=650;FontFamily=new FontFamily("Yu Gothic UI");FontSize=14;Background=Brush("#F4F5F7");
  store=new(root){WorkImageDecoder=WorkImageDecoder.Decode,WorkImageNormalizer=WorkImageDecoder.Normalize};catalog=new(store);importer=new(store);var settings=store.GetSettings();bool toolsChanged=false;
  if(settings.SevenZip.Length==0){settings.SevenZip=Locate("7z.exe",@"C:\Program Files\7-Zip\7z.exe");toolsChanged=true;}
  toolsChanged|=InitializeVideoTools(settings);
  if(toolsChanged)store.SaveSettings(settings);
  shell.ColumnDefinitions.Add(new(){Width=new GridLength(220)});shell.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});Content=shell;
  var sidebar=new StackPanel{Background=Brush("#172237")};sidebar.Children.Add(new TextBlock{Text="▦  GameLibrary",Foreground=Brushes.White,FontSize=23,FontWeight=FontWeights.SemiBold,Margin=new Thickness(22,32,10,15)});sidebar.Children.Add(new TextBlock{Text=UiText.T("あなたの作品ライブラリ"),Foreground=Brush("#A8B9D2"),Margin=new Thickness(22,0,0,25)});
  foreach(var (id,label) in new[]{("library",UiText.T("ライブラリ")),("media",UiText.T("個別動画")),("import",UiText.T("取り込み・ジョブ")),("downloads",UiText.T("ダウンロード")),("storage",UiText.T("ストレージ")),("review",UiText.T("要確認")),("tags",UiText.T("タグ辞書")),("settings",UiText.T("設定"))}){var button=Button(label,()=>Navigate(id));button.Margin=new Thickness(15,5,15,5);sidebar.Children.Add(button);}sidebar.Children.Add(new TextBlock{Text=UiText.T("ローカル保存 · SQLite\n自動整理 / 自動削除：無効"),Foreground=Brush("#A8B9D2"),Margin=new Thickness(22,35,10,10),FontSize=11,TextWrapping=TextWrapping.Wrap});shell.Children.Add(sidebar);
  var main=new DockPanel{Margin=new Thickness(30)};Grid.SetColumn(main,1);shell.Children.Add(main);
  var banner=new StackPanel();DockPanel.SetDock(banner,Dock.Top);main.Children.Add(banner);banner.Children.Add(new TextBlock{Text="PERSONAL LIBRARY",Foreground=Brush("#8293AB"),FontSize=10});banner.Children.Add(new TextBlock{Text=UiText.T("作品を整理する"),FontSize=25,FontWeight=FontWeights.SemiBold,Margin=new Thickness(0,4,0,18)});
  AutomationProperties.SetName(status,UiText.T("処理結果"));status.Foreground=Brush("#395F84");banner.Children.Add(status);stop.Click+=(_,_)=>{operation?.Cancel();if(automaticMediaTask is {IsCompleted:false})PauseAutomaticMedia();};banner.Children.Add(stop);banner.Children.Add(retryStartupRecovery);retryStartupRecovery.Click+=async(_,_)=>{if(closingRequested||startupRecovery is {IsCompleted:false})return;startupRecovery=RecoverStartup();await startupRecovery;};AutomaticMediaControls(banner);contentScroll.Content=content;main.Children.Add(contentScroll);
  ConcurrentControls(banner);banner.Children.Add(ExpansionProgressView());InitializeWorkPopup();debounce.Tick+=async(_,_)=>{debounce.Stop();await Refresh();};jobTimer.Tick+=(_,_)=>{if(screen=="import")RefreshJobs();else if(screen=="downloads")_=RefreshDownloads();StartAutomaticMedia();StartAutomaticRegistrations();};jobTimer.Start();
  search.TextChanged+=(_,_)=>Schedule();tagFilter.TextChanged+=(_,_)=>Schedule();kinds.SelectionChanged+=(_,_)=>Schedule();sorting.SelectionChanged+=(_,_)=>Schedule();media.SelectionChanged+=(_,_)=>{if(media.SelectedItem is MediaRow m){tagTarget.SelectedItem=tagTarget.Items.Cast<Target>().FirstOrDefault(t=>t.Id==m.Id);detailMediaInformation?.Invoke(m.Id);}};
  jobs.SelectionChanged+=(_,_)=>{if(!refreshingJobs&&jobs.SelectedItem is JobRow j)status.Text=$"{j.Kind} · {j.State} · {j.Phase}\n{UiText.Diagnostic(j.Error)}";};
  Loaded+=async(_,_)=>{startupRecovery=RecoverStartup();Navigate("library",false);await Refresh();search.Focus();await Dispatcher.InvokeAsync(()=>{},DispatcherPriority.ContextIdle);File.AppendAllText(Path.Combine(store.Root,"native-metrics.jsonl"),JsonSerializer.Serialize(new{at=Store.Now(),startupMilliseconds=(DateTime.UtcNow-Process.GetCurrentProcess().StartTime.ToUniversalTime()).TotalMilliseconds,keyboardFocus=search.IsKeyboardFocused,recoveryCompleted=startupRecovery.IsCompleted&&startupRecoveryError==null})+Environment.NewLine);if(benchmark||verifyDrafts||verifyLocalization||verifyWorkflows){await startupRecovery;bool success=startupRecoveryError==null&&(verifyWorkflows?await VerifyWorkflows():verifyLocalization?await VerifyLocalization():verifyDrafts?await VerifyDrafts():await BenchmarkUi(benchmarkBackground));if(benchmarkExit)Application.Current.Shutdown(success?0:1);}};
  importPath.TextChanged+=(_,_)=>{importDraftRevision++;InvalidateFolderPreview();};password.PasswordChanged+=(_,_)=>{importDraftRevision++;InvalidateFolderPreview();};importParent.SelectionChanged+=(_,_)=>{importDraftRevision++;InvalidateFolderPreview();};importRelease.SelectionChanged+=(_,_)=>{importDraftRevision++;InvalidateFolderPreview();};TrackDetailChanges();Closing+=OnClosingRequested;
 }
 static SolidColorBrush Brush(string hex)=>new((Color)ColorConverter.ConvertFromString(hex));
 static string Locate(string name,string fallback)
 {
  // Video autodetection uses only the completed, pinned producer setup. Existing tools can be selected explicitly in settings.
  if(name is "ffmpeg.exe" or "ffprobe.exe"){string directory=Path.Combine(AppContext.BaseDirectory,"tools/ffmpeg");return BundledVideoToolsReady(directory)?Path.Combine(directory,name):"";}
  foreach(string directory in new[]{"tools","tools/7zip"}){var bundled=Path.Combine(AppContext.BaseDirectory,directory,name);if(UsableLocatedTool(bundled))return bundled;}
  foreach(var p in (Environment.GetEnvironmentVariable("PATH")??"").Split(';')){try{var f=Path.Combine(p,name);if(UsableLocatedTool(f))return f;}catch(ArgumentException){}}
  return UsableLocatedTool(fallback)?fallback:"";
 }
 static bool UsableLocatedTool(string path)
 {
  try{if(!File.Exists(path))return false;Files.RejectLinkAncestors(path);return true;}
  catch(Exception e) when(e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException){return false;}
 }
 static bool InitializeVideoTools(LibrarySettings settings)
 {
  string directory=Path.Combine(AppContext.BaseDirectory,"tools/ffmpeg");
  bool managedFfmpeg=IsManagedVideoTool(settings.Ffmpeg,directory),managedFfprobe=IsManagedVideoTool(settings.Ffprobe,directory);
  if(settings.Ffmpeg.Length!=0&&settings.Ffprobe.Length!=0&&!managedFfmpeg&&!managedFfprobe)return false;
  bool ready=BundledVideoToolsReady(directory),changed=false;
  if(settings.Ffmpeg.Length==0||managedFfmpeg){string path=ready?Path.Combine(directory,"ffmpeg.exe"):"";if(settings.Ffmpeg!=path){settings.Ffmpeg=path;changed=true;}}
  if(settings.Ffprobe.Length==0||managedFfprobe){string path=ready?Path.Combine(directory,"ffprobe.exe"):"";if(settings.Ffprobe!=path){settings.Ffprobe=path;changed=true;}}
  return changed;
 }
 static bool IsManagedVideoTool(string path,string directory)
 {
  if(path.Length==0)return false;
  try{return Path.GetFullPath(path).StartsWith(Path.GetFullPath(directory)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase);}
  catch(Exception e) when(e is ArgumentException or NotSupportedException or PathTooLongException){return false;}
 }
 static bool BundledVideoToolsReady(string directory)
 {
  try
  {
   string marker=Path.Combine(directory,"provenance.json");Files.RejectLinkAncestors(directory);if(!File.Exists(marker)||new FileInfo(marker).Length>65536)return false;
   var expected=new Dictionary<string,string>{{"ffmpeg.exe","3256173F3F8BFFD7DF12227C68ADF68025EDB1832273A9530688A7BB1ED8EDEC"},{"ffprobe.exe","F0D36ECBBDD3BCFAC3EFA078C96C7271C2E68B3810595552AC3B7F17E9A65C52"},{"LICENSE","8CEB4B9EE5ADEDDE47B31E975C1D90C73AD27B6B165A1DCD80C7C545EB65B903"},{"README.txt","0342DE6BB39DD421CBEC2C00D89AD274B640D75AD3F2CAB09FFD647CE2D8F949"}};
   var leases=new List<FileStream>();try
   {
   foreach(string name in expected.Keys.Prepend("provenance.json")){string file=Path.Combine(directory,name);Files.RejectLinkAncestors(file);leases.Add(new(file,FileMode.Open,FileAccess.Read,FileShare.Read));}
   using var json=System.Text.Json.JsonDocument.Parse(File.ReadAllText(marker));var root=json.RootElement;
   if(root.GetProperty("packageSha256").GetString()!="60F467265B1E312373DBCD92200C2618A74850F98D3D078E94296BB3FA2047BA")return false;
   var tools=root.GetProperty("toolSha256");if(tools.GetProperty("ffmpeg.exe").GetString()!="3256173F3F8BFFD7DF12227C68ADF68025EDB1832273A9530688A7BB1ED8EDEC"||tools.GetProperty("ffprobe.exe").GetString()!="F0D36ECBBDD3BCFAC3EFA078C96C7271C2E68B3810595552AC3B7F17E9A65C52")return false;
   var assets=root.GetProperty("assetSha256");foreach(var asset in expected)
   {
    if(!string.Equals(assets.GetProperty(asset.Key).GetString(),asset.Value,StringComparison.OrdinalIgnoreCase))return false;
    using var file=new FileStream(Path.Combine(directory,asset.Key),FileMode.Open,FileAccess.Read,FileShare.Read,131072);
    if(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(file))!=asset.Value)return false;
   }
   Files.RejectLinkAncestors(directory);return true;
   }finally{foreach(var lease in leases)lease.Dispose();}
  }
  catch(Exception e) when(e is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException){return false;}
 }
 static Button Button(string text,Action action){var b=new Button{Content=text};b.Click+=(_,_)=>action();return b;}
 static Button AsyncButton(string text,Func<Task> action){var b=new Button{Content=text};b.Click+=async(_,_)=>{await action();};return b;}
 static TextBlock Heading(string text)=>new(){Text=text,FontSize=17,FontWeight=FontWeights.SemiBold,Margin=new Thickness(0,18,0,8)};
 static void Label(Panel panel,string label,UIElement input)
 {
  var caption=new TextBlock{Text=label,Foreground=Brush("#64758D"),TextWrapping=TextWrapping.Wrap};
  AutomationProperties.SetName(input,label);
  if(panel is WrapPanel)
  {
   var group=new StackPanel{VerticalAlignment=VerticalAlignment.Top,Margin=new Thickness(0,0,12,4)};
   if(input is FrameworkElement element){element.VerticalAlignment=VerticalAlignment.Top;if(!double.IsNaN(element.Width))group.Width=element.Width+8;}
   if(input is TagSelection)group.Width=330;
   group.Children.Add(caption);group.Children.Add(input);panel.Children.Add(group);
  }
  else {panel.Children.Add(caption);panel.Children.Add(input);}
 }
 void Schedule(){if(rendering)return;page=0;mediaPage=0;debounce.Stop();debounce.Start();}
 void Navigate(string id,bool refresh=true)
 {
  CloseWorkPopup();bool changed=screen!=id;navigationSequence++;screen=id;content.Children.Clear();if(id=="library"){LibraryScreen();if(refresh)_=Refresh();}else if(id=="media"){MediaScreen();if(refresh)_=RefreshMedia();}else if(id=="import")ImportScreen();else if(id=="downloads")DownloadsScreen();else if(id=="storage")StorageScreen();else if(id=="review")ReviewScreen();else if(id=="tags")TagsScreen();else SettingsScreen();if(changed)contentScroll.ScrollToTop();
 }
 void LibraryScreen()
 {
  if(libraryPanel.Children.Count>0){content.Children.Add(libraryPanel);return;}content.Children.Add(libraryPanel);rendering=true;var toolbar=new Grid();toolbar.ColumnDefinitions.Add(new(){Width=new GridLength(3,GridUnitType.Star)});toolbar.ColumnDefinitions.Add(new(){Width=new GridLength(140)});toolbar.ColumnDefinitions.Add(new(){Width=new GridLength(160)});toolbar.ColumnDefinitions.Add(new(){Width=new GridLength(130)});
  AutomationProperties.SetName(search,UiText.T("作品・説明・動画を検索"));AutomationProperties.SetName(tagFilter,UiText.T("タグで絞り込み"));
  if(kinds.Items.Count==0){kinds.ItemsSource=new[]{new Choice("",UiText.T("すべての種類")),new Choice("video",UiText.T("動画集")),new Choice("game",UiText.T("ゲーム")),new Choice("mixed",UiText.T("混在")),new Choice("unknown",UiText.T("未分類"))};kinds.SelectedIndex=0;sorting.ItemsSource=new[]{new Choice("title",UiText.T("名前順")),new Choice("added",UiText.T("追加日順")),new Choice("updated",UiText.T("更新日順"))};sorting.SelectedIndex=0;}
  foreach(var (element,column) in new(UIElement,int)[]{(search,0),(kinds,1),(sorting,3)}){Grid.SetColumn(element,column);toolbar.Children.Add(element);}libraryPanel.Children.Add(toolbar);
  var actions=new StackPanel{Orientation=Orientation.Horizontal};actions.Children.Add(Button(UiText.T("作品を登録"),()=>Navigate("import")));actions.Children.Add(AsyncButton(UiText.T("一覧を更新"),Refresh));actions.Children.Add(count);libraryPanel.Children.Add(actions);var advanced=new StackPanel();BulkWorkActions(advanced);WorkFilters(advanced);libraryPanel.Children.Add(new Expander{Header=UiText.T("絞り込み・一括編集"),Content=advanced,Margin=new Thickness(0,4,0,10)});
  ConfigureWorkCards();libraryPanel.Children.Add(works);
  var pager=new StackPanel{Orientation=Orientation.Horizontal};pager.Children.Add(AsyncButton(UiText.T("前のページ"),async()=>{page=Math.Max(0,page-1);await Refresh();}));pager.Children.Add(AsyncButton(UiText.T("次のページ"),async()=>{if((page+1)*60<Convert.ToInt32(count.Tag)){page++;await Refresh();}}));libraryPanel.Children.Add(pager);rendering=false;
 }
 static GridViewColumn Column(string title,string property,double width)=>new(){Header=title,DisplayMemberBinding=new Binding(property==nameof(WorkRow.PreferredReleaseLabel)?".":property){Converter=property==nameof(WorkRow.PreferredReleaseLabel)?new PreferredReleaseConverter():property==nameof(WorkRow.MediaSummary)?new MediaSummaryConverter():property.EndsWith("Error",StringComparison.Ordinal)||property==nameof(StorageCandidate.SaveStatus)?new DiagnosticConverter():null},Width=width};
 int refreshSequence;string displayedWorkSearchText="",detailMatchText="";HashSet<string> detailMatchIds=[];bool showMatchedMedia;
 async Task<bool> BenchmarkUi(bool background=false)
 {
  var results=new List<object>();Task<bool>? backgroundTask=null;int observed=0,passes=0;var backgroundWatch=Stopwatch.StartNew();
  try
  {
   foreach(var q in new[]{("","",10000),("作品 000","",100),("動画 03","",10000),("","お気に入り",1000),("シリーズ 20","お気に入り",100)})
   {
    var elapsed=new List<double>();int activeRuns=0;
    for(int i=0;i<31;i++){if(background&&(backgroundTask==null||backgroundTask.IsCompleted)){passes++;var progress=new Progress<PresenceResult>(p=>{observed++;status.Text=$"所在確認：{p.State} · {observed:N0}作品";});backgroundTask=Run(()=>new Presence(store).RefreshAll(progress,operation!.Token));}bool active=operation!=null;rendering=true;search.Text=q.Item1;tagFilter.Text=q.Item2;rendering=false;var watch=Stopwatch.StartNew();await Task.Delay(60);await Refresh();if(Convert.ToInt32(count.Tag)!=q.Item3)throw new InvalidDataException("検索の期待件数と実表示が一致しません。");if(i>0){elapsed.Add(watch.Elapsed.TotalMilliseconds);if(active)activeRuns++;}}
    elapsed.Sort();results.Add(new{text=q.Item1,tag=q.Item2,expected=q.Item3,runs=elapsed.Count,p95=elapsed[(int)Math.Ceiling(elapsed.Count*.95)-1],median=elapsed[elapsed.Count/2],maximum=elapsed[^1],backgroundActiveRuns=activeRuns});
   }
   File.WriteAllText(Path.Combine(store.Root,"native-ui-benchmark.json"),JsonSerializer.Serialize(results,new JsonSerializerOptions{WriteIndented=true}));if(backgroundTask!=null){operation?.Cancel();await backgroundTask;File.WriteAllText(Path.Combine(store.Root,"native-background-benchmark.json"),JsonSerializer.Serialize(new{kind="real filesystem presence + SQLite observation updates",passes,observed,milliseconds=backgroundWatch.Elapsed.TotalMilliseconds,cancellationCompleted=operation==null},new JsonSerializerOptions{WriteIndented=true}));}status.Text="実ホストの性能測定が完了しました。";return true;
  }catch(Exception e){operation?.Cancel();if(backgroundTask!=null)await backgroundTask;Failure(e);File.WriteAllText(Path.Combine(store.Root,"native-ui-benchmark-error.txt"),e.ToString());return false;}
 }
 async Task Refresh()
 {
  if(screen=="media"){await RefreshMedia();return;}if(screen!="library")return;
  int sequence=++refreshSequence;var watch=Stopwatch.StartNew();
  try{var q=new SearchRequest(search.Text,(kinds.SelectedItem as Choice)?.Id??"",State:(stateFilter.SelectedItem as Choice)?.Id??"",Sort:(sorting.SelectedItem as Choice)?.Id??"title",Page:page,Tags:SelectedTags(workPositiveTags,tagFilter),TagMode:(tagMode.SelectedItem as Choice)?.Id??"and",ExcludeTags:SelectedTags(workNegativeTags,excludedTags));var result=await Task.Run(()=>catalog.Search(q));if(sequence!=refreshSequence||screen!="library")return;var retained=works.SelectedItems.Cast<WorkRow>().Select(w=>w.Id).ToHashSet();displayedWorkSearchText=q.Text;rendering=true;works.ItemsSource=result.Items;foreach(var row in result.Items.Where(w=>retained.Contains(w.Id)))works.SelectedItems.Add(row);count.Text=UiText.F($"{result.Total:N0}作品 · {page+1}ページ");count.Tag=result.Total;rendering=false;await Dispatcher.InvokeAsync(()=>{},DispatcherPriority.ContextIdle);File.AppendAllText(Path.Combine(store.Root,"native-query-metrics.jsonl"),JsonSerializer.Serialize(new{q,result.Total,milliseconds=watch.Elapsed.TotalMilliseconds})+Environment.NewLine);}
  catch(Exception e){Failure(e);}
 }
 int detailSequence;
 async Task Open(string id,bool preserveDraft=false)
 {
  int sequence=++detailSequence,navigation=navigationSequence,revision=detailRevision;string query=preserveDraft?detailMatchText:displayedWorkSearchText;try{if(preserveDraft&&detailRefreshBarrier!=null)await detailRefreshBarrier();var result=await Task.Run(()=>(Detail:catalog.Detail(id),Matches:catalog.MatchingMediaIds(id,query)));if(sequence!=detailSequence||navigation!=navigationSequence||screen!="library"||(preserveDraft&&revision!=detailRevision))return;bool retainSelection=preserveDraft&&selected?.Work.Id==result.Detail.Work.Id;selected=result.Detail;detailMatchText=query;detailMatchIds=result.Matches.ToHashSet();if(!retainSelection)showMatchedMedia=detailMatchIds.Count>0;DetailScreen(retainSelection);ShowWorkPopup(retainSelection);}catch(Exception e){Failure(e);}
 }
 void DetailScreen(bool retainSelection=false)
 {
  if(selected==null)return;var d=selected;var retainedMedia=retainSelection?media.SelectedItems.Cast<MediaRow>().Select(m=>m.Id).ToHashSet():new HashSet<string>();string? retainedTarget=retainSelection?(tagTarget.SelectedItem as Target)?.Id:null;string retainedTag=retainSelection?tagName.Text:"";detailMediaInformation=null;bool expanded=detail.Children.OfType<Expander>().FirstOrDefault()?.IsExpanded??false;foreach(var group in detail.Children.OfType<Expander>())if(group.Content is Panel panel)panel.Children.Clear();detail.Children.Clear();detail.Children.Add(WorkSummary(d));var editors=new StackPanel();detail.Children.Add(new Expander{Header=UiText.T("作品情報・タグ・ファイルの管理"),Content=editors,IsExpanded=expanded,Margin=new Thickness(0,12,0,0)});editors.Children.Add(Heading(d.Work.Title));var editedTitle=new TextBox{Text=d.Work.Title};var editedDescription=new TextBox{Text=d.Work.Description,AcceptsReturn=true,TextWrapping=TextWrapping.Wrap,Height=70};Label(editors,UiText.T("表示名"),editedTitle);Label(editors,UiText.T("説明"),editedDescription);editors.Children.Add(AsyncButton(UiText.T("表示名・説明を保存"),async()=>{string title=editedTitle.Text,description=editedDescription.Text;if(await Run(()=>{catalog.EditWork(d.Work.Id,title,d.Work.Kind,description,confirmKind:false);return Task.CompletedTask;},UiText.T("手動の表示名と説明を保存しました。"))){await ReopenAfterOperation(d.Work.Id);await Refresh();}}));Chips(editors,d.Work.Tags);WorkMetadataControls(editors,d);
  var kind=new ComboBox{ItemsSource=new[]{new Choice("video",UiText.T("動画集")),new Choice("game",UiText.T("ゲーム")),new Choice("mixed",UiText.T("混在")),new Choice("unknown",UiText.T("未分類"))}};kind.SelectedItem=kind.Items.Cast<Choice>().Single(x=>x.Id==d.Work.Kind);Label(editors,UiText.T("種類を確定"),kind);editors.Children.Add(AsyncButton(UiText.T("種類を保存"),async()=>{if(kind.SelectedItem is Choice k&&await Run(()=>importer.Classify(d.Work.Id,k.Id),UiText.T("種類を保存しました。"))){await ReopenAfterOperation(d.Work.Id);await Refresh();}}));
  editors.Children.Add(Heading(UiText.T("タグ編集")));tagTarget.ItemsSource=new[]{new Target(d.Work.Id,UiText.T("作品全体（子動画へ継承）"))}.Concat(d.Media.Select(m=>new Target(m.Id,m.RelativePath))).Append(new Target("selected-media",UiText.T("選択した動画へ一括編集"))).ToArray();tagTarget.SelectedIndex=0;tagName.ItemsSource=catalog.TagDictionary().Select(t=>t.Name).ToArray();Label(editors,UiText.T("タグの対象"),tagTarget);Label(editors,UiText.T("タグ名"),tagName);
  DetailPresence(editors,d);editors.Children.Add(Button(UiText.T("対象のタグ由来を表示"),()=>{if(tagTarget.SelectedItem is Target t&&t.Id!="selected-media")status.Text=OriginText(t.Id==d.Work.Id?"work":"media",t.Id);}));
  var tags=new WrapPanel();tags.Children.Add(AsyncButton(UiText.T("タグを追加・保存"),()=>SaveTag("add")));tags.Children.Add(AsyncButton(UiText.T("この対象で非表示"),()=>SaveTag("exclude")));tags.Children.Add(AsyncButton(UiText.T("上書き設定を解除"),()=>SaveTag("clear")));editors.Children.Add(tags);
  editors.Children.Add(Heading(UiText.F($"動画 {d.Media.Length}本")));media.SelectionMode=SelectionMode.Extended;media.Height=220;media.ItemsSource=showMatchedMedia?d.Media.Where(m=>detailMatchIds.Contains(m.Id)).ToArray():d.Media;media.DisplayMemberPath="RelativePath";AutomationProperties.SetName(media,UiText.T("個別動画一覧"));
  if(detailMatchIds.Count>0){editors.Children.Add(new TextBlock{Text=UiText.F($"「{detailMatchText}」に一致する動画 {detailMatchIds.Count}本"),TextWrapping=TextWrapping.Wrap});var matchActions=new WrapPanel();matchActions.Children.Add(Button(UiText.T("一致する動画を表示"),()=>{showMatchedMedia=true;media.ItemsSource=d.Media.Where(m=>detailMatchIds.Contains(m.Id)).ToArray();if(media.Items.Count>0)media.SelectedIndex=0;}));matchActions.Children.Add(Button(UiText.T("すべての動画を表示"),()=>{showMatchedMedia=false;media.ItemsSource=d.Media;}));editors.Children.Add(matchActions);}editors.Children.Add(media);
  var playback=new WrapPanel();playback.Children.Add(AsyncButton(UiText.T("選択動画を再生"),async()=>{if(media.SelectedItem is not MediaRow m){status.Text=UiText.T("再生する動画を選択してください。");return;}string secret=password.Password;await Run(async()=>{string p=await importer.MediaPath(m.Id,secret,operation!.Token);var player=store.GetSettings().Player;if(player.Length==0)Process.Start(new ProcessStartInfo(p){UseShellExecute=true});else{var psi=new ProcessStartInfo(player){UseShellExecute=false};psi.ArgumentList.Add(p);Process.Start(psi);}},UiText.T("外部プレイヤーへ再生を依頼しました。"));}));playback.Children.Add(Button(UiText.T("選択動画のタグを表示"),()=>{if(media.SelectedItem is MediaRow m){status.Text=m.RelativePath+"："+string.Join(UiText.T("・"),m.Tags);}}));editors.Children.Add(playback);detailMediaInformation=MediaInformationControls(editors,()=>media.SelectedItem is MediaRow selectedMedia?selectedMedia.Id:null,()=>password.Password,async()=>{await ReopenAfterOperation(d.Work.Id);await Refresh();});foreach(var row in media.Items.Cast<MediaRow>().Where(m=>retainedMedia.Contains(m.Id)))media.SelectedItems.Add(row);if(!retainSelection&&showMatchedMedia&&media.Items.Count>0)media.SelectedIndex=0;if(retainedTarget!=null)tagTarget.SelectedItem=tagTarget.Items.Cast<Target>().FirstOrDefault(t=>t.Id==retainedTarget)??tagTarget.Items[0];tagName.Text=retainedTag;CollectionActions(editors,d);ReleaseEditors(editors,d);
  foreach(var install in d.Installations)
  {
   editors.Children.Add(Heading(UiText.T("インストール")));editors.Children.Add(new TextBlock{Text=install.Root+" · "+install.State,TextWrapping=TextWrapping.Wrap,FontSize=11});var row=new WrapPanel();
   row.Children.Add(AsyncButton(UiText.T("起動対象を選ぶ"),()=>ChooseCardExecutable(d.Work.Id,install)));
   if(d.Installations.Length!=1)row.Children.Add(AsyncButton(UiText.T("ゲームを起動"),()=>LaunchCardGame(install)));
   row.Children.Add(Button(UiText.T("所在を開く"),()=>{try{if(!Directory.Exists(install.Root))throw new DirectoryNotFoundException(UiText.T("所在が不在です。"));var psi=new ProcessStartInfo("explorer.exe"){UseShellExecute=true};psi.ArgumentList.Add(install.Root);Process.Start(psi);}catch(Exception e){Failure(e);}}));editors.Children.Add(row);SaveControls(editors,d,install);
  }
  editors.Children.Add(Heading(UiText.T("保管物")));foreach(var a in d.Artifacts)ArchiveControls(editors,d,a);
  var info=new TextBlock{Text=$"WorkId {d.Work.Id}\n"+string.Join('\n',d.Media.Select(m=>$"{m.RelativePath}: {m.Id}")),TextWrapping=TextWrapping.Wrap,FontSize=10};editors.Children.Add(new Expander{Header=UiText.T("固定ID・出自"),Content=info});
 }
 static void Chips(Panel parent,IEnumerable<string> tags){var p=new WrapPanel();foreach(var tag in tags)p.Children.Add(new Border{Background=Brush("#EAF0F7"),CornerRadius=new CornerRadius(12),Padding=new Thickness(9,3,9,3),Margin=new Thickness(0,3,5,3),Child=new TextBlock{Text=tag,FontSize=12}});parent.Children.Add(p);}
 async Task SaveTag(string action)
 {
  if(selected==null||tagTarget.SelectedItem is not Target t)return;string work=selected.Work.Id;string draft=tagName.Text;string[] ids=t.Id=="selected-media"?media.SelectedItems.Cast<MediaRow>().Select(m=>m.Id).ToArray():[t.Id];if(ids.Length==0){status.Text=UiText.T("タグを編集する動画を選択してください。");return;}string type=t.Id==work?"work":"media";if(await Run(()=>{catalog.SetTag(type,ids,draft,action);return Task.CompletedTask;},UiText.T("タグを保存しました。"))){await ReopenAfterOperation(work,()=>{if(tagName.Text==draft)tagName.Text="";});await Refresh();}
 }
 void ImportScreen()
 {
  content.Children.Add(Heading(UiText.T("手元の作品を登録")));content.Children.Add(new TextBlock{Text=UiText.T("入力元を保持して新管理DBへ登録します。展開は登録後にも行えます。"),TextWrapping=TextWrapping.Wrap});Label(content,UiText.T("登録するファイルまたはフォルダー"),importPath);
  ImportParentControl(content);
  var pick=new WrapPanel();pick.Children.Add(Button(UiText.T("ファイルを選択"),()=>{var dialog=new OpenFileDialog{Filter=UiText.T("ライブラリ入力|*.zip;*.rar;*.7z;*.mp4;*.mkv;*.webm;*.mov;*.avi;*.wmv|すべて|*.*")};if(dialog.ShowDialog(this)==true)importPath.Text=dialog.FileName;}));pick.Children.Add(Button(UiText.T("フォルダーを選択"),()=>{var dialog=new OpenFolderDialog();if(dialog.ShowDialog(this)==true)importPath.Text=dialog.FolderName;}));content.Children.Add(pick);Label(content,UiText.T("アーカイブのパスワード"),password);
  content.Children.Add(AsyncButton(UiText.T("フォルダーをプレビュー"),PreviewFolder));content.Children.Add(folderPreviewPanel);content.Children.Add(AsyncButton(UiText.T("登録する"),()=>RegisterInput()));
  content.Children.Add(Heading(UiText.T("永続ジョブ")));jobs.Height=300;jobs.ItemsSource=catalog.Jobs();jobs.DisplayMemberPath="Target";content.Children.Add(jobs);content.Children.Add(AsyncButton(UiText.T("選択ジョブを再試行"),async()=>{if(jobs.SelectedItem is JobRow j)await RetryJob(j,password.Password,ChosenImportParent(j.Target),ChosenImportRelease(j.Target));}));
 }
 void SettingsScreen()
 {
  var s=store.GetSettings();content.Children.Add(Heading(UiText.T("新アプリの管理領域")));content.Children.Add(new TextBlock{Text=store.Root,TextWrapping=TextWrapping.Wrap});var fields=new Dictionary<string,TextBox>();
  var displayLanguage=new ComboBox{ItemsSource=new[]{new Choice("ja",UiText.T("日本語")),new Choice("en","English")}};displayLanguage.SelectedItem=displayLanguage.Items.Cast<Choice>().Single(x=>x.Id==(s.Language=="en"?"en":"ja"));Label(content,UiText.T("表示言語（次回起動から適用）"),displayLanguage);
  foreach(var (key,label,value) in new[]{("expanded",UiText.T("展開先"),s.ExpandedRoot),("archives",UiText.T("新規ダウンロード保管先"),s.ArchiveRoot),("seven",UiText.T("7-Zip実行ファイル"),s.SevenZip),("probe",UiText.T("ffprobe実行ファイル"),s.Ffprobe),("ffmpeg",UiText.T("FFmpeg実行ファイル"),s.Ffmpeg),("player",UiText.T("外部プレイヤー（空欄で既定アプリ）"),s.Player),("volume",UiText.T("ゲーム起動時の音量 (%)"),s.VolumePercent.ToString())}){var input=new TextBox{Text=value};fields[key]=input;Label(content,label,input);}
  var defaultPassword=new PasswordBox();try{defaultPassword.Password=ArchivePasswords.GetDefault(s);}catch(InvalidOperationException e){Failure(e);}bool passwordChanged=false;defaultPassword.PasswordChanged+=(_,_)=>passwordChanged=true;
  Label(content,UiText.T("デフォルトの展開パスワード"),defaultPassword);content.Children.Add(new TextBlock{Text=UiText.T("個別のパスワード欄が空の場合に使用します。"),TextWrapping=TextWrapping.Wrap});content.Children.Add(Button(UiText.T("デフォルトパスワードをクリア"),()=>{defaultPassword.Clear();passwordChanged=true;}));
  content.Children.Add(AsyncButton(UiText.T("設定を保存"),async()=>{await Run(()=>{s.ExpandedRoot=fields["expanded"].Text;s.ArchiveRoot=fields["archives"].Text;s.SevenZip=fields["seven"].Text;s.Ffprobe=fields["probe"].Text;s.Ffmpeg=fields["ffmpeg"].Text;s.Player=fields["player"].Text;if(!int.TryParse(fields["volume"].Text,out var volume)||volume is <0 or >100)throw new ArgumentException(UiText.T("音量は0〜100です。"));s.VolumePercent=volume;s.Language=(displayLanguage.SelectedItem as Choice)?.Id??throw new ArgumentException(UiText.T("表示言語を選択してください。"));if(passwordChanged)ArchivePasswords.SetDefault(s,defaultPassword.Password);store.SaveSettings(s);passwordChanged=false;return Task.CompletedTask;},UiText.T("設定を保存しました。表示言語は次回起動から適用します。"),false);}));
  BackupControls(content);
 }
 async Task<bool> Run(Func<Task> action,string? success=null,bool background=true)
 {
  if(closingRequested){status.Text=UiText.T("終了のため処理の停止を待っています。");return false;}
  if(startupRecovery is {IsCompleted:false}){status.Text=UiText.T("起動時の復旧を確認しています。一覧・検索は利用できます。処理の開始は完了後に再試行してください。");return false;}
  if(startupRecoveryError!=null){status.Text=UiText.T("起動時の復旧に失敗しています。「起動時の復旧を再試行」で原因を確認してから処理を開始してください。");return false;}
  if(operation!=null){status.Text=UiText.T("背景処理が実行中です。完了または停止を待ってください。");return false;}operation=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);operationFinished=new(TaskCreationOptions.RunContinuationsAsynchronously);operationDetail=CurrentDetail();status.Foreground=Brush("#395F84");status.Text=UiText.T("処理中です。一覧・検索は利用できます。");stop.Visibility=Visibility.Visible;
  expansionProgressState.Reset();var previousProgress=store.ExpansionProgress;using var expansionUpdates=new LatestProgress<ExpansionProgress>(expansionProgressState.Apply);store.ExpansionProgress=expansionUpdates;
  try{if(background)await Task.Run(action,operation.Token);else await action();if(success!=null)status.Text=success;return true;}catch(Exception e){expansionUpdates.Flush();if(expansionProgressState.Last is {} latest)expansionProgressState.Apply(latest with{Phase=e is OperationCanceledException?"cancelled":"failed",File=null});Failure(e);return false;}finally{expansionUpdates.Flush();store.ExpansionProgress=previousProgress;operation.Dispose();operation=null;stop.Visibility=Visibility.Collapsed;operationFinished.TrySetResult();}
 }
 void Failure(Exception e){if(e is ImportAssociationRequiredException review)ShowImportParents(review);if(e is ReleaseAssociationRequiredException releaseReview)ShowImportReleases(releaseReview);status.Text=e is OperationCanceledException?UiText.T("処理を停止しました。ジョブから再試行できます。"):UiText.T("失敗：")+UiText.Diagnostic(e.Message);status.Foreground=Brush("#9C4435");}
}

