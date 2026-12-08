using System.Windows;
using System.IO;
using Library.Core;

namespace Library.Host;
public partial class App : Application
{
 FileStream? lease;
 protected override void OnStartup(StartupEventArgs e)
 {
  base.OnStartup(e);string root=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"GameLibraryNext");
  for(int i=0;i<e.Args.Length-1;i++)if(e.Args[i]=="--data-root")root=Path.GetFullPath(e.Args[i+1]);
  try{Files.RejectLinkAncestors(root);Directory.CreateDirectory(root);Files.RejectLinkAncestors(Path.Combine(root,"app.lock"));lease=new FileStream(Path.Combine(root,"app.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);var w=new MainWindow(root){Topmost=e.Args.Contains("--always-on-top")};MainWindow=w;w.Show();}
  catch(Exception ex){MessageBox.Show(ex.Message,"GameLibrary の起動エラー");Shutdown(1);}
 }
 protected override void OnExit(ExitEventArgs e){lease?.Dispose();base.OnExit(e);}
}
