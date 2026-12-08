using System.Security.Cryptography;
using System.Text;

namespace Library.Core;

public record FolderPreview(string Path,string Title,string ProposedKind,string Reason,int FileCount,int VideoCount,int ExecutableCount,int AttachmentCount,long Bytes,string StructureStamp,ArchiveEntry[] Entries);

public sealed class ImportPreview(Store store)
{
    // This is a read-only proposal. Import rechecks full content and assigns durable IDs.
    public Task<FolderPreview> Folder(string path,CancellationToken ct=default)
    {
        path=System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(path));if(!Directory.Exists(path))throw new DirectoryNotFoundException("フォルダーが見つかりません。");
        Files.RejectLinks(path);string directory=FolderIdentity.Key(path);var entries=new List<ArchiveEntry>();var observations=new List<string>();
        foreach(string file in Directory.EnumerateFiles(path,"*",SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();if(entries.Count>=store.GetSettings().MaxFiles)throw new InvalidDataException("フォルダーのファイル数が登録上限を超えています。");
            var info=new FileInfo(file);string relative=Files.SafeRelative(System.IO.Path.GetRelativePath(path,file));entries.Add(new(relative,info.Length,false,Files.Kind(file)));
            observations.Add($"{relative}\t{info.Length}\t{info.LastWriteTimeUtc.Ticks}");
        }
        if(FolderIdentity.Key(path)!=directory||!entries.Select(e=>e.Path).SequenceEqual(Directory.EnumerateFiles(path,"*",SearchOption.AllDirectories).Order(StringComparer.Ordinal).Select(file=>Files.SafeRelative(System.IO.Path.GetRelativePath(path,file)))))throw new IOException("プレビュー中にフォルダー構成が変わりました。再確認してください。");
        var classification = ImportClassification.From(entries);
        string kind = classification.Kind;
        string reason=kind switch{"video"=>"このフォルダーを動画集1件として登録し、各動画を子にする既定案です。付属ファイルと相対パスを保持します。","mixed"=>"実行ファイルと動画がある混在候補です。登録後に種類を手動で確定できます。","game"=>"実行ファイルがあるゲーム候補です。登録後に起動対象と種類を確認できます。",_=>"内容だけでは種類を決められません。未分類で登録して手動確認します。"};
        string stamp=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(directory+"\n"+string.Join('\n',observations))));
        return Task.FromResult(new FolderPreview(path,new DirectoryInfo(path).Name,kind,reason,entries.Count,classification.VideoCount,classification.ExecutableCount,entries.Count-classification.VideoCount-classification.ExecutableCount,entries.Sum(e=>e.Bytes),stamp,entries.ToArray()));
    }
}
