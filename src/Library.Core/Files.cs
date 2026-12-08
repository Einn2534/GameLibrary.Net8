using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace Library.Core;

public record FileProof(string Path,long Bytes,string Sha256,string? NativeId=null);
public static class Files
{
 public static readonly HashSet<string> MediaExtensions=new(StringComparer.OrdinalIgnoreCase){".mp4",".webm",".mov",".mkv",".avi",".wmv",".m4v"};
 public static string NativePath(string path){string full=Path.GetFullPath(path);return !OperatingSystem.IsWindows()||full.StartsWith(@"\\?\",StringComparison.Ordinal)?full:full.StartsWith(@"\\",StringComparison.Ordinal)?@"\\?\UNC\"+full[2..]:@"\\?\"+full;}
 public static string Kind(string path)=>MediaExtensions.Contains(System.IO.Path.GetExtension(path))?"video":System.IO.Path.GetExtension(path).Equals(".exe",StringComparison.OrdinalIgnoreCase)?"exe":"attachment";
 public static async Task<string> Hash(string path,CancellationToken ct=default,Action<long>? progress=null)
 {
  await using var s=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,131072,true);
  if(progress==null)return Convert.ToHexString(await SHA256.HashDataAsync(s,ct));
  using var digest=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);byte[] buffer=new byte[131072];long done=0;int read;progress(0);
  while((read=await s.ReadAsync(buffer,ct))>0){digest.AppendData(buffer,0,read);done+=read;progress(done);}
  return Convert.ToHexString(digest.GetHashAndReset());
 }
 public static string SafeRelative(string name)
 {
  name=name.Replace('\\','/');if(string.IsNullOrWhiteSpace(name)||name.StartsWith('/')||name.Contains(':')||name.Length>220||name.Split('/').Length>32)throw new InvalidDataException("危険な内部パス: "+name);
  foreach(var part in name.Split('/'))
  {
   if(part.Length==0||part is "." or ".."||part.EndsWith('.')||part.EndsWith(' ')||part.IndexOfAny(['<','>','"','|','?','*','\0'])>=0||part.Any(char.IsControl))throw new InvalidDataException("危険な内部パス: "+name);
   var stem=part.Split('.')[0].ToUpperInvariant();if(stem is "CON" or "PRN" or "AUX" or "NUL"||System.Text.RegularExpressions.Regex.IsMatch(stem,@"^(COM|LPT)[1-9]$"))throw new InvalidDataException("予約名の内部パス: "+name);
  }return name;
 }
 public static void RejectLinks(string root)
 {
  RejectLinkAncestors(root);
  if(Directory.Exists(root))
  {
   var pending=new Stack<string>();pending.Push(root);
   while(pending.Count>0)foreach(var p in Directory.EnumerateFileSystemEntries(pending.Pop()))
   {var attr=File.GetAttributes(p);if((attr&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("リンクを含む構成は保留します: "+p);if((attr&FileAttributes.Directory)!=0)pending.Push(p);}
  }
 }
 public static void RejectLinkAncestors(string path)
 {for(string? p=Path.GetFullPath(path);p!=null;p=Path.GetDirectoryName(p))if((File.Exists(p)||Directory.Exists(p))&&(File.GetAttributes(p)&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("祖先パスにリンクが存在します: "+p);}
 public static async Task<FileProof[]> Inventory(string root,CancellationToken ct=default,Action<FileScanProgress>? progress=null)
 {
  RejectLinks(root);var list=new List<FileProof>();var paths=Directory.EnumerateFiles(root,"*",SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToArray();long done=0;
  progress?.Invoke(new(0,0,paths.Length,null));
  foreach(var p in paths)
  {
   ct.ThrowIfCancellationRequested();string? native=OperatingSystem.IsWindows()?FolderIdentity.Key(p):null;string relative=SafeRelative(Path.GetRelativePath(root,p));long bytes=new FileInfo(p).Length;
   string hash=await Hash(p,ct,progress==null?null:part=>progress(new(done+part,list.Count,paths.Length,relative)));
   var proof=new FileProof(relative,bytes,hash,native);if(native!=null&&FolderIdentity.Key(p)!=native)throw new IOException("検査中にファイルが置き換わりました: "+p);list.Add(proof);done+=bytes;progress?.Invoke(new(done,list.Count,paths.Length,relative));
  }
  return list.ToArray();
 }
 public static string InventoryHash(FileProof[] files)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n',files.OrderBy(x=>x.Path,StringComparer.Ordinal).Select(x=>$"{x.Path}\t{x.Bytes}\t{x.Sha256}")))));
 internal sealed class ReadProtection:IDisposable
 {
  readonly List<FileStream> handles=[];
  internal ReadProtection(IEnumerable<string> paths,CancellationToken ct)
  {
   try{foreach(string path in paths){ct.ThrowIfCancellationRequested();RejectLinkAncestors(path);handles.Add(new(path,FileMode.Open,FileAccess.Read,FileShare.Read));}}catch{Dispose();throw;}
  }
  public void Dispose(){foreach(var handle in handles)handle.Dispose();}
 }
 internal static ReadProtection ProtectManifest(string root,IEnumerable<FileProof> manifest,CancellationToken ct)=>new(manifest.Select(f=>Path.Combine(root,SafeRelative(f.Path))),ct);
 public static async Task Verify(string root,FileProof[] manifest,CancellationToken ct=default,Action<FileScanProgress>? progress=null)
 {
  RejectLinks(root);long done=0;int count=0;progress?.Invoke(new(0,0,manifest.Length,null));
  foreach(var f in manifest){var p=Path.Combine(root,SafeRelative(f.Path));if(!File.Exists(p)||new FileInfo(p).Length!=f.Bytes||await Hash(p,ct,progress==null?null:part=>progress(new(done+part,count,manifest.Length,f.Path)))!=f.Sha256)throw new InvalidDataException("内容の検証に失敗しました: "+f.Path);done+=f.Bytes;count++;progress?.Invoke(new(done,count,manifest.Length,f.Path));}
 }
 public static async Task<string> Run(string exe,IEnumerable<string> args,CancellationToken ct=default,int timeoutSeconds=900,Action<string>? stdoutChunk=null)
 {
  if(!File.Exists(exe))throw new FileNotFoundException("外部ツールを設定してください。",exe);
  using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
  var psi=new ProcessStartInfo(exe){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true,StandardOutputEncoding=Encoding.UTF8,StandardErrorEncoding=Encoding.UTF8};foreach(var a in args)psi.ArgumentList.Add(a);
  using var p=Process.Start(psi)??throw new IOException("外部ツールを起動できません。");
  using var processGroup=WindowsToolJob.Attach(p);
  // Drain both streams concurrently; a bounded reader rejects oversized diagnostic output.
  async Task<string> Read(StreamReader reader,bool observe){try{var b=new StringBuilder();var chunk=new char[4096];int read;while((read=await reader.ReadAsync(chunk,timeout.Token))>0){if(b.Length+read>16*1024*1024)throw new InvalidDataException("外部ツールの出力が上限を超えました。");b.Append(chunk,0,read);if(observe)stdoutChunk?.Invoke(new string(chunk,0,read));}return b.ToString();}catch{try{p.Kill(true);}catch(InvalidOperationException){}throw;}}
  try{var stdout=Read(p.StandardOutput,true);var stderr=Read(p.StandardError,false);await Task.WhenAll(p.WaitForExitAsync(timeout.Token),stdout,stderr);var output=await stdout;var error=await stderr;if(p.ExitCode!=0)throw new InvalidDataException($"ツール終了コード {p.ExitCode}: "+error+output[..Math.Min(output.Length,1200)]);return output;}
  catch{try{p.Kill(true);}catch(InvalidOperationException){}throw;}
 }
}
