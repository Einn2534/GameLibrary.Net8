using System.Windows;
using System.IO;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Microsoft.Win32;
using Library.Core;

namespace Library.Host;
public sealed class MainWindow : Window
{
 readonly WebView2 web=new();readonly Store store;readonly Catalog catalog;readonly Importer importer;readonly CancellationTokenSource lifetime=new();CancellationTokenSource? operation;readonly Stopwatch startup=Stopwatch.StartNew();bool ready;
 static readonly JsonSerializerOptions Json=new(){PropertyNamingPolicy=JsonNamingPolicy.CamelCase,PropertyNameCaseInsensitive=true};
 public MainWindow(string root)
 {
  Title="GameLibrary — 新しいライブラリ";Width=1320;Height=900;MinWidth=850;MinHeight=620;Content=web;
  store=new(root);catalog=new(store);importer=new(store);var s=store.GetSettings();
  if(s.SevenZip.Length==0){s.SevenZip=Locate("7z.exe",@"C:\Program Files\7-Zip\7z.exe");s.Ffmpeg=Locate("ffmpeg.exe","");s.Ffprobe=Locate("ffprobe.exe",Path.Combine(Path.GetDirectoryName(s.Ffmpeg)??"","ffprobe.exe"));store.SaveSettings(s);}
  Loaded+=async(_,_)=>{try{await Initialize();}catch(Exception e){MessageBox.Show(e.Message,"ホスト初期化に失敗しました");Close();}};
  Closing+=(_,_)=>{operation?.Cancel();lifetime.Cancel();};Closed+=(_,_)=>web.Dispose();
 }
 static string Locate(string name,string fallback){var bundled=Path.Combine(AppContext.BaseDirectory,"tools",name);if(File.Exists(bundled))return bundled;foreach(var p in (Environment.GetEnvironmentVariable("PATH")??"").Split(';')){try{var f=Path.Combine(p,name);if(File.Exists(f))return f;}catch(ArgumentException){}}return File.Exists(fallback)?fallback:"";}
 async Task Initialize()
 {
  var env=await CoreWebView2Environment.CreateAsync(null,Path.Combine(store.Root,"webview"));await web.EnsureCoreWebView2Async(env);
  var core=web.CoreWebView2;core.SetVirtualHostNameToFolderMapping("library.local",Path.Combine(AppContext.BaseDirectory,"ui"),CoreWebView2HostResourceAccessKind.DenyCors);
  core.Settings.AreDefaultContextMenusEnabled=false;core.Settings.AreDevToolsEnabled=false;core.Settings.IsStatusBarEnabled=false;
  core.NavigationCompleted+=(_,_)=>web.Focus();
  core.NavigationStarting+=(_,e)=>{if(!IsLocal(e.Uri))e.Cancel=true;};core.NewWindowRequested+=(_,e)=>{e.Handled=true;};core.PermissionRequested+=(_,e)=>e.State=CoreWebView2PermissionState.Deny;
  core.WebMessageReceived+=HandleMessage;core.Navigate("https://library.local/index.html");
  _=Task.Run(()=>importer.Recover(lifetime.Token),lifetime.Token);
 }
 static bool IsLocal(string value)=>Uri.TryCreate(value,UriKind.Absolute,out var u)&&u.Scheme=="https"&&u.Host=="library.local"&&u.Port==443;
 async void HandleMessage(object? sender,CoreWebView2WebMessageReceivedEventArgs e)
 {
  if(!IsLocal(e.Source)||e.WebMessageAsJson.Length>65536)return;string? id=null;
  try
  {
   using var d=JsonDocument.Parse(e.WebMessageAsJson);var m=d.RootElement;id=m.GetProperty("id").GetString();if(!Guid.TryParse(id,out _))return;string cmd=m.GetProperty("command").GetString()!;var a=m.GetProperty("args").Clone();object? result;
   // Native dialogs remain on the STA dispatcher; data and file operations run in the background.
   if(cmd=="pickFile"){var dialog=new OpenFileDialog{Filter="ライブラリ入力|*.zip;*.rar;*.7z;*.mp4;*.mkv;*.webm;*.mov;*.avi;*.wmv|すべてのファイル|*.*"};result=dialog.ShowDialog(this)==true?dialog.FileName:null;}
   else if(cmd=="pickFolder"){var dialog=new OpenFolderDialog();result=dialog.ShowDialog(this)==true?dialog.FolderName:null;}
   else if(cmd=="chooseExecutable")result=await ChooseExecutable(a.GetProperty("id").GetString()!);
   else if(cmd=="cancel"){operation?.Cancel();result=true;}
   else if(cmd=="ready"){if(!ready){ready=true;File.AppendAllText(Path.Combine(store.Root,"host-metrics.jsonl"),JsonSerializer.Serialize(new {at=Store.Now(),startupMilliseconds=(DateTime.UtcNow-Process.GetCurrentProcess().StartTime.ToUniversalTime()).TotalMilliseconds,windowMilliseconds=startup.Elapsed.TotalMilliseconds,webview=web.CoreWebView2.Environment.BrowserVersionString},Json)+Environment.NewLine);}result=true;}
   else result=await Task.Run(()=>Dispatch(cmd,a),lifetime.Token);
   if(!lifetime.IsCancellationRequested)web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new{id,result,error=(string?)null},Json));
  }
  catch(Exception ex){if(!lifetime.IsCancellationRequested&&id!=null)web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new{id,result=(object?)null,error=ex.Message},Json));}
 }
 async Task<object?> Dispatch(string command,JsonElement a)
 {
  string Id()=>a.GetProperty("id").GetString()!;string Password()=>a.TryGetProperty("password",out var p)?p.GetString()??"":"";
  switch(command)
  {
   case "search":return catalog.Search(a.Deserialize<SearchRequest>(Json)!);
   case "detail":return catalog.Detail(Id());
   case "settings":return store.GetSettings();
   case "saveSettings":store.SaveSettings(a.Deserialize<LibrarySettings>(Json)!);return true;
   case "jobs":return catalog.Jobs();
   case "tag":catalog.SetTag(a.GetProperty("type").GetString()!,a.GetProperty("ids").Deserialize<string[]>(Json)!,a.GetProperty("name").GetString()!,a.GetProperty("action").GetString()!);return true;
   case "classify":await importer.Classify(Id(),a.GetProperty("kind").GetString()!);return true;
   case "import":return await Operation(ct=>importer.Import(a.GetProperty("path").GetString()!,Password(),ct));
   case "expand":return await Operation(ct=>importer.Expand(Id(),Password(),ct));
   case "play":{string p=await Operation(ct=>importer.MediaPath(Id(),Password(),ct));var player=store.GetSettings().Player;if(player.Length>0){if(!File.Exists(player))throw new FileNotFoundException("プレイヤーの設定を確認してください。");var psi=new ProcessStartInfo(player){UseShellExecute=false};psi.ArgumentList.Add(p);Process.Start(psi);}else Process.Start(new ProcessStartInfo(p){UseShellExecute=true});return new{path=p};}
   case "retryJob":{using var c=store.Open();var job=Store.Read(c,"SELECT kind,target FROM Job WHERE id=$id",r=>(Kind:r.GetString(0),Target:r.GetString(1)),null,("$id",Id())).Single();await importer.Recover();return job.Kind=="import"?(object)await Operation(ct=>importer.Import(job.Target,Password(),ct)):await Operation(ct=>importer.Expand(job.Target,Password(),ct));}
   case "openInstallation":{var install=Installation(Id());if(!Directory.Exists(install.Root))throw new DirectoryNotFoundException("配置先が不在です。");Process.Start(new ProcessStartInfo("explorer.exe"){Arguments="\""+install.Root+"\"",UseShellExecute=true});return true;}
   case "launch":{string exe=await Operation(ct=>new InstallationSafety(store).Verify(Id(),ct:ct));var p=Process.Start(new ProcessStartInfo(exe){WorkingDirectory=Path.GetDirectoryName(exe)!,UseShellExecute=true})??throw new IOException("ゲームを起動できません。");bool adjusted=await new AudioSessionVolumeService().SetLaunchVolumeAsync(p.Id,null,null,null,store.GetSettings().VolumePercent,lifetime.Token);return new{processId=p.Id,volumeAdjusted=adjusted};}
   default:throw new ArgumentException("許可されていない操作です。");
  }
 }
 async Task<T> Operation<T>(Func<CancellationToken,Task<T>> action)
 {
  var ct=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);if(Interlocked.CompareExchange(ref operation,ct,null)!=null){ct.Dispose();throw new InvalidOperationException("ファイル処理が実行中です。完了または停止を待ってください。");}
  try{return await action(ct.Token);}finally{Interlocked.Exchange(ref operation,null);ct.Dispose();}
 }
 (string Root,string? Exe) Installation(string id){using var c=store.Open();return Store.Read(c,"SELECT root,executable FROM Installation WHERE id=$id",r=>(r.GetString(0),r.IsDBNull(1)?null:r.GetString(1)),null,("$id",id)).Single();}
 async Task<object> ChooseExecutable(string id)
 {
  var install=Installation(id);var dialog=new OpenFileDialog{Filter="ゲーム実行ファイル|*.exe",InitialDirectory=install.Root};if(dialog.ShowDialog(this)!=true)return false;
  var exe=Path.GetFullPath(dialog.FileName);if(!exe.StartsWith(Path.GetFullPath(install.Root).TrimEnd(Path.DirectorySeparatorChar)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("登録した配置の中の実行ファイルを選択してください。");
  await new InstallationSafety(store).ChooseExecutable(id,exe,lifetime.Token);return true;
 }
}
