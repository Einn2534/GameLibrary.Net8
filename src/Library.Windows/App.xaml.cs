using System.IO;
using System.Windows;
using Library.Core;
namespace Library.Windows;
public partial class App:Application
{
 FileStream? lease;
 protected override void OnStartup(StartupEventArgs e)
 {
  bool withoutActivation=e.Args.Contains("--verify-without-activation");
  try
  {
   base.OnStartup(e);var root=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"GameLibraryNext");
   for(int i=0;i<e.Args.Length;i++)if(e.Args[i]=="--data-root")
   {
    if(i+1==e.Args.Length||e.Args[i+1].StartsWith("--",StringComparison.Ordinal))throw new ArgumentException("The data root option requires a path.");
    root=Path.GetFullPath(e.Args[++i]);
   }
   string owned=Path.GetFullPath("artifacts")+Path.DirectorySeparatorChar;
   bool controls=e.Args.Contains("--verify-drafts")||e.Args.Contains("--verify-localization")||e.Args.Contains("--verify-workflows");
   if(controls&&!root.StartsWith(owned,StringComparison.OrdinalIgnoreCase))throw new ArgumentException("Controls verification requires an owned artifacts root.");
   if(withoutActivation&&(!root.StartsWith(owned,StringComparison.OrdinalIgnoreCase)||!controls||!e.Args.Contains("--exit-after-benchmark")||e.Args.Contains("--always-on-top")||e.Args.Contains("--benchmark-ui")||e.Args.Contains("--benchmark-background")))throw new ArgumentException("Nonactivating verification requires an owned artifacts root, a controls verification mode, automatic exit and no topmost or benchmark flag.");
   Files.RejectLinkAncestors(root);Directory.CreateDirectory(root);Files.RejectLinkAncestors(Path.Combine(root,"app.lock"));lease=new(Path.Combine(root,"app.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);UiText.UseLanguage(new Store(root).GetSettings().Language);
   var window=new MainWindow(root,e.Args.Contains("--benchmark-ui"),e.Args.Contains("--exit-after-benchmark"),e.Args.Contains("--benchmark-background"),e.Args.Contains("--verify-drafts"),e.Args.Contains("--verify-localization"),e.Args.Contains("--verify-workflows")){Topmost=e.Args.Contains("--always-on-top"),ShowActivated=!withoutActivation,ShowInTaskbar=!withoutActivation,WindowState=withoutActivation?WindowState.Minimized:WindowState.Normal};
   if(withoutActivation)File.WriteAllText(Path.Combine(root,"nonactivating-verification.json"),System.Text.Json.JsonSerializer.Serialize(new{showActivated=window.ShowActivated,showInTaskbar=window.ShowInTaskbar,windowState=window.WindowState.ToString(),scope="Real WPF controls verification in a minimized nonactivating window. Physical input, foreground focus, visual layout, performance and deployment environment are separate."}));
   MainWindow=window;window.Show();
  }
  catch(Exception ex){if(withoutActivation)System.Diagnostics.Trace.WriteLine(ex);else MessageBox.Show(UiText.Diagnostic(ex.Message),UiText.T("GameLibrary 起動エラー"));Shutdown(1);}
 }
 protected override void OnExit(ExitEventArgs e){lease?.Dispose();base.OnExit(e);}
}
