using System.Globalization;

namespace Library.Core;

public record ArchiveInspection(ArchiveEntry[] Entries,bool Known,string? Error);

public sealed class ArchiveTool(LibrarySettings settings)
{
 public async Task<ArchiveInspection> Inspect(string path,string password,CancellationToken ct)
 {
  try{return new(await List(path,password,ct),true,null);}
  catch(InvalidDataException e) when(e.Message.StartsWith("ツール終了コード 2:",StringComparison.Ordinal)&&(e.Message.Contains("Wrong password",StringComparison.OrdinalIgnoreCase)||e.Message.Contains("encrypted archive",StringComparison.OrdinalIgnoreCase)))
  {return new([],false,"内容未確認：アーカイブの一覧を復号できません。パスワードを入力して再取り込みしてください。\n"+e.Message[..Math.Min(e.Message.Length,2000)]);}
 }
 static string PasswordArgument(string password)=>"-p"+(password.Length==0?"GameLibrary-no-password":password);
 public async Task<ArchiveEntry[]> List(string path,string password,CancellationToken ct)
 {
  var text=await Files.Run(settings.SevenZip,["l","-slt","-sccUTF-8",PasswordArgument(password),"--",path],ct,timeoutSeconds:120);
  int separator=text.IndexOf("----------",StringComparison.Ordinal);if(separator<0)throw new InvalidDataException("アーカイブの内部構成を読めません。");
  var entries=new List<ArchiveEntry>();var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
  foreach(var block in text[(separator+10)..].Replace("\r","").Split("\n\n",StringSplitOptions.RemoveEmptyEntries))
  {
   var values=block.Split('\n').Where(x=>x.Contains(" = ")).Select(x=>x.Split(" = ",2)).ToDictionary(x=>x[0],x=>x[1]);
   if(!values.TryGetValue("Path",out var raw))continue;
   var relative=Files.SafeRelative(raw.TrimEnd('/','\\'));if(!seen.Add(relative))throw new InvalidDataException("重複パスまたは大小文字の衝突: "+relative);
   if(new[]{"Symbolic Link","Hard Link","Copy Link"}.Any(key=>!string.IsNullOrWhiteSpace(values.GetValueOrDefault(key)))||values.GetValueOrDefault("Attributes","").Contains('l')||values.GetValueOrDefault("Alternate Stream")=="+")throw new InvalidDataException("リンクを含むアーカイブは展開しません。");
   bool directory=values.GetValueOrDefault("Folder")=="+"||values.GetValueOrDefault("Attributes","").StartsWith('D');
   long bytes=long.TryParse(values.GetValueOrDefault("Size"),NumberStyles.Integer,CultureInfo.InvariantCulture,out var size)?size:0;
   if(bytes<0||bytes>settings.MaxEntryBytes)throw new InvalidDataException("内部ファイルの容量上限を超えています。");entries.Add(new(relative,bytes,directory,Files.Kind(relative)));
  }
  var paths=entries.ToDictionary(e=>e.Path,e=>e,StringComparer.OrdinalIgnoreCase);
  foreach(var e in entries){var parts=e.Path.Split('/');for(int i=1;i<parts.Length;i++){var prefix=string.Join('/',parts.Take(i));if(paths.TryGetValue(prefix,out var p)&&!p.Directory)throw new InvalidDataException("内部のファイル/フォルダー名が衝突しています。");}}
  if(entries.Count>settings.MaxFiles||entries.Sum(e=>e.Bytes)>settings.MaxExpandedBytes)throw new InvalidDataException("アーカイブの展開上限を超えています。");return entries.ToArray();
 }
 public async Task Extract(string path,string destination,string password,CancellationToken ct,Action<ArchiveExtractionProgress>? progress=null,ArchiveEntry[]? entries=null)
 {
  var tracker=progress==null?null:new ArchiveExtractionTracker(entries??[],progress);
  var args=new List<string>{"x","-y","-aoa","-sccUTF-8",PasswordArgument(password),"-o"+destination};if(tracker!=null)args.AddRange(["-bb1","-bsp1","-bso1","-bse2"]);args.AddRange(["--",path]);
  await Files.Run(settings.SevenZip,args,ct,stdoutChunk:tracker==null?null:tracker.Append);Files.RejectLinks(destination);tracker?.Complete();
 }
}
