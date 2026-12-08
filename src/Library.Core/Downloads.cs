using Microsoft.Data.Sqlite;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Library.Core;

public record TransferRow(string Id,string RequestUrl,string? ResponseUrl,string? FileName,string State,string Phase,string? StagePath,string? OutputPath,string? ETag,long? TotalBytes,long ReceivedBytes,string? PrefixHash,string? Sha256,string? Error,string CreatedUtc,string UpdatedUtc,string OutputRoot);
public record TransferProgress(string Id,string Phase,long Received,long? Total,string? Reason=null);

public sealed partial class Downloads(Store store)
{
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string,SemaphoreSlim> Gates=new(StringComparer.OrdinalIgnoreCase);
    SemaphoreSlim Gate(string id)=>Gates.GetOrAdd(store.Root+"|"+id,_=>new(1,1));
    public Action<string>? Boundary {get;set;}
    public int BufferBytes {get;set;}=131072;
    public long MaximumBytes {get;set;}=107374182400;
    async Task Write(Action<SqliteConnection,SqliteTransaction> action,CancellationToken ct=default){await store.DownloadMutation.WaitAsync(ct);try{using var c=store.Open();using var t=c.BeginTransaction();action(c,t);t.Commit();}finally{store.DownloadMutation.Release();}}
    public TransferRow Get(string id)
    {
        using var c=store.Open();return Store.Read(c,"SELECT * FROM DownloadTransfer WHERE id=$id",Row,null,("$id",id)).SingleOrDefault()??throw new KeyNotFoundException("取得ジョブがありません。");
    }
    static TransferRow Row(SqliteDataReader r)=>new(r.GetString(0),r.GetString(1),r.IsDBNull(2)?null:r.GetString(2),r.IsDBNull(3)?null:r.GetString(3),r.GetString(4),r.GetString(5),r.IsDBNull(6)?null:r.GetString(6),r.IsDBNull(7)?null:r.GetString(7),r.IsDBNull(8)?null:r.GetString(8),r.IsDBNull(9)?null:r.GetInt64(9),r.GetInt64(10),r.IsDBNull(11)?null:r.GetString(11),r.IsDBNull(12)?null:r.GetString(12),r.IsDBNull(13)?null:r.GetString(13),r.GetString(14),r.GetString(15),r.GetString(16));
    public TransferRow[] List(){using var c=store.Open();return Store.Read(c,"SELECT * FROM DownloadTransfer ORDER BY createdUtc DESC LIMIT 500",Row).ToArray();}
    public async Task<string> Create(string url,CancellationToken ct=default)
    {
        url=DownloadHttp.PublicUrl(url).AbsoluteUri;_ = DownloadHttp.FileRequest(url);string outputRoot=Path.GetFullPath(store.GetSettings().ArchiveRoot);Files.RejectLinkAncestors(outputRoot);string id=Store.Id();await Write((c,t)=>{Store.Exec(c,"INSERT INTO DownloadTransfer(id,requestUrl,state,phase,createdUtc,updatedUtc,outputRoot) VALUES($id,$url,'queued','waiting',$now,$now,$root)",t,("$id",id),("$url",url),("$now",Store.Now()),("$root",outputRoot));Store.Exec(c,"INSERT INTO Job(id,kind,target,state,phase,manifest,updatedUtc) VALUES($job,'download',$id,'queued','waiting',$manifest,$now)",t,("$job",Store.Id()),("$id",id),("$manifest",JsonSerializer.Serialize(new{id,url,outputRoot})),("$now",Store.Now()));},ct);return id;
    }
    async Task State(string id,string state,string? phase=null,string? error=null,CancellationToken ct=default)=>await Write((c,t)=>{Store.Exec(c,"UPDATE DownloadTransfer SET state=$s,phase=COALESCE($phase,phase),error=$error,updatedUtc=$now WHERE id=$id;UPDATE Job SET state=$s,phase=COALESCE($phase,phase),error=$error,updatedUtc=$now WHERE kind='download' AND target=$id",t,("$id",id),("$s",state),("$phase",phase),("$error",error),("$now",Store.Now()));},ct);
    async Task RestartLocked(string id,CancellationToken ct)
    {
        var prior=Get(id);string outputRoot=Path.GetFullPath(store.GetSettings().ArchiveRoot);Files.RejectLinkAncestors(outputRoot);await Write((c,t)=>{Tags.Audit(c,t,"download-restart-preserved",id,prior);Store.Exec(c,"UPDATE DownloadTransfer SET state='queued',phase='waiting',stagePath=NULL,outputPath=NULL,etag=NULL,totalBytes=NULL,receivedBytes=0,prefixHash=NULL,sha256=NULL,outputRoot=$root,error=NULL,updatedUtc=$now WHERE id=$id;UPDATE Job SET state='queued',phase='waiting',stagePath=NULL,outputPath=NULL,error=NULL,updatedUtc=$now WHERE kind='download' AND target=$id",t,("$id",id),("$root",outputRoot),("$now",Store.Now()));},ct);
    }
    public async Task Restart(string id,CancellationToken ct=default)
    {
        var gate=Gate(id);await gate.WaitAsync(ct);try{await RestartLocked(id,ct);}finally{gate.Release();}
    }
    string OutputDirectory(TransferRow row)
    {
        string owner=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(store.Root.ToUpperInvariant())))[..16];
        return Path.Combine(row.OutputRoot,"GameLibraryNextDownloads",owner,row.Id);
    }
    string Stage(string id)=>Path.Combine(OutputDirectory(Get(id)),Store.Id()+".part");
    void CheckStage(string id,string path)
    {
        string parent=Path.GetDirectoryName(Path.GetFullPath(path))!;
        bool owned=parent.Equals(Path.Combine(store.Root,"downloads",id),StringComparison.OrdinalIgnoreCase)||parent.Equals(OutputDirectory(Get(id)),StringComparison.OrdinalIgnoreCase);
        if(!Guid.TryParse(id,out _)||!owned||!Guid.TryParse(Path.GetFileNameWithoutExtension(path),out _)||Path.GetExtension(path)!=".part")throw new InvalidDataException("取得ステージとジョブの対応が不正です。");Files.RejectLinkAncestors(path);
    }
    string Output(TransferRow row)
    {
        string name=Files.SafeRelative(row.FileName!);if(name.Contains('/'))throw new InvalidDataException("取得ファイル名が不正です。");return Path.Combine(OutputDirectory(row),Store.Id()+"-"+name);
    }
    void CheckOutput(TransferRow row)
    {
        if(row.OutputPath==null)throw new InvalidDataException("取得先がありません。");string expected=Path.GetDirectoryName(Output(row))!;string name=Path.GetFileName(row.OutputPath);if(!Path.GetDirectoryName(Path.GetFullPath(row.OutputPath))!.Equals(expected,StringComparison.OrdinalIgnoreCase)||name.Length<38||!Guid.TryParse(name[..36],out _)||name[36]!='-')throw new InvalidDataException("取得先とジョブの所有関係が不正です。");Files.RejectLinkAncestors(row.OutputPath);
    }
    static string FileName(HttpResponseMessage response)
    {
        string name=response.Content.Headers.ContentDisposition?.FileNameStar??response.Content.Headers.ContentDisposition?.FileName??Path.GetFileName(response.RequestMessage?.RequestUri?.AbsolutePath)??"download.bin";name=name.Trim('"').Replace('\\','/');name=name[(name.LastIndexOf('/')+1)..];foreach(char ch in Path.GetInvalidFileNameChars())name=name.Replace(ch,'_');name=name.Trim().TrimEnd('.');if(name.Length>120)name=name[..100]+Path.GetExtension(name)[..Math.Min(Path.GetExtension(name).Length,15)];if(string.IsNullOrEmpty(name)||name is "." or "..")name="download.bin";return name;
    }
    static string Hash(IncrementalHash hash)=>Convert.ToHexString(hash.GetCurrentHash());
    async Task Checkpoint(string id,FileStream file,IncrementalHash hash,long bytes,long? total,CancellationToken ct)
    {
        file.Flush(true);string prefix=Hash(hash);await Write((c,t)=>Store.Exec(c,"UPDATE DownloadTransfer SET receivedBytes=$bytes,prefixHash=$hash,totalBytes=$total,updatedUtc=$now WHERE id=$id",t,("$id",id),("$bytes",bytes),("$hash",prefix),("$total",total),("$now",Store.Now())),ct);
    }
    public async Task<TransferRow> Receive(string id,IProgress<TransferProgress>? progress=null,CancellationToken ct=default)
    {
        if(BufferBytes is <1 or >1048576||MaximumBytes<1)throw new ArgumentOutOfRangeException(nameof(BufferBytes));var gate=Gate(id);await gate.WaitAsync(ct);
        try
        {
            var prior=Get(id);await State(id,"running",error:null,ct:ct);
            try
            {
                if(prior.State=="complete")
                {
                    using var cached=await VerifyOutput(prior,ct);await State(id,"complete","committed",ct:ct);return Get(id);
                }
                if(prior.Phase=="committed"){await RestartLocked(id,ct);prior=Get(id);await State(id,"running",ct:ct);}
                if(prior.Phase is "body-verified" or "publishing" or "output-published")return await Publish(prior,progress,ct);
                string stage=prior.StagePath??Stage(id);CheckStage(id,stage);long offset=0;using var digest=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                if(prior.StagePath!=null&&File.Exists(stage))
                {
                    using var protection=new Files.ReadProtection([stage],ct);long length=new FileInfo(stage).Length;
                    if(length==prior.ReceivedBytes&&prior.PrefixHash!=null)
                    {
                        await using var saved=new FileStream(stage,FileMode.Open,FileAccess.Read,FileShare.Read,131072,true);byte[] existing=new byte[131072];int n;while((n=await saved.ReadAsync(existing,ct))>0)digest.AppendData(existing,0,n);
                        if(Hash(digest)!=prior.PrefixHash)throw new InvalidDataException("保存した受信途中の内容が変更されています。元の途中ファイルを保持して要確認にします。");offset=length;
                    }
                    else{await Log(id,"uncommitted-part-preserved",new{stage,length,prior.ReceivedBytes});stage=Stage(id);}
                }
                string? etag=prior.ETag;if(offset>0&&(etag==null||etag.StartsWith("W/",StringComparison.Ordinal))){await Log(id,"restart-without-strong-validator",new{stage,offset});stage=Stage(id);offset=0;digest.GetHashAndReset();progress?.Report(new(id,"requesting",0,null,"取得元の強い検証子がないため、途中ファイルを保持して先頭から再取得します。"));}
                if(offset==0&&File.Exists(stage)){stage=Stage(id);digest.GetHashAndReset();}
                using var http=new DownloadHttp();using var response=await http.GetFile(prior.RequestUrl,offset,etag,ct);response.EnsureSuccessStatusCode();
                if(response.Content.Headers.ContentEncoding.Count>0)throw new InvalidDataException("HTTP圧縮された受信は、元のバイト列を確認できないため保留します。");
                string contentType=response.Content.Headers.ContentType?.MediaType??"";if(contentType.Contains("html",StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("ファイルの代わりにHTMLが返されました。公開設定、取得制限、確認ページを確認してください。");
                var range=response.Content.Headers.ContentRange;string? currentTag=response.Headers.ETag?.ToString();
                await Log(id,"response",new{requestedOffset=offset,status=(int)response.StatusCode,etag=currentTag,range=range?.ToString(),responseUrl=response.RequestMessage?.RequestUri?.AbsoluteUri});
                if(offset>0&&(response.StatusCode!=HttpStatusCode.PartialContent))
                {
                    if(response.StatusCode!=HttpStatusCode.OK)throw new InvalidDataException("再開の応答を確認できません。");await Log(id,"server-restarted-request",new{stage,offset});stage=Stage(id);offset=0;digest.GetHashAndReset();
                }
                if(response.StatusCode==HttpStatusCode.PartialContent&&(range?.Unit!="bytes"||range.From!=offset||range.To==null||range.Length==null||range.To!=range.Length-1||offset>0&&currentTag!=etag))throw new InvalidDataException("再開応答の範囲・検証子が保存記録と一致しません。");
                long? total=response.StatusCode==HttpStatusCode.PartialContent?range!.Length:response.Content.Headers.ContentLength;
                if(total>MaximumBytes||total<0||offset>MaximumBytes||offset>0&&prior.TotalBytes!=null&&total!=prior.TotalBytes)throw new InvalidDataException("取得容量・途中記録の総容量が一致しないか上限を超えています。");
                using var publication=await store.ProtectDownloadPublication(ct);CheckStage(id,stage);using var stageParents=new WindowsDirectoryProtection(stage,ct);string name=FileName(response),responseUrl=response.RequestMessage!.RequestUri!.AbsoluteUri;
                await Write((c,t)=>{Store.Exec(c,"UPDATE DownloadTransfer SET phase='receiving',stagePath=$stage,responseUrl=$response,fileName=$name,etag=$etag,totalBytes=$total,receivedBytes=$offset,prefixHash=$prefix,updatedUtc=$now WHERE id=$id;UPDATE Job SET phase='receiving',stagePath=$stage,updatedUtc=$now WHERE kind='download' AND target=$id",t,("$id",id),("$stage",stage),("$response",responseUrl),("$name",name),("$etag",currentTag),("$total",total),("$offset",offset),("$prefix",Hash(digest)),("$now",Store.Now()));},ct);
                await using(var file=new FileStream(stage,offset>0?FileMode.Open:FileMode.CreateNew,FileAccess.Write,FileShare.Read,131072,true))
                await using(var input=await response.Content.ReadAsStreamAsync(ct))
                {
                    if(file.Length!=offset)throw new InvalidDataException("再開直前に受信途中ファイルが変更されました。");file.Position=offset;
                    // Once opened without delete/write sharing, the part itself protects its parent chain.
                    // Release the directory handles so unrelated moves do not remain blocked during HTTP IO.
                    stageParents.Dispose();publication.Dispose();long received=offset;byte[] buffer=new byte[BufferBytes];var checkpoint=System.Diagnostics.Stopwatch.StartNew();
                    try
                    {
                        while(true)
                        {
                            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);deadline.CancelAfter(TimeSpan.FromSeconds(30));int read=await input.ReadAsync(buffer,deadline.Token);if(read==0)break;
                            if(received==0){string beginning=Encoding.UTF8.GetString(buffer,0,Math.Min(read,256)).TrimStart('\uFEFF',' ','\t','\r','\n');if(beginning.StartsWith("<!doctype html",StringComparison.OrdinalIgnoreCase)||beginning.StartsWith("<html",StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("ファイルの代わりにHTMLが返されました。");}
                            if(received+read>MaximumBytes||total!=null&&received+read>total)throw new InvalidDataException("受信容量が取得元の宣言・上限を超えています。");await file.WriteAsync(buffer.AsMemory(0,read),ct);digest.AppendData(buffer,0,read);received+=read;
                            if(checkpoint.ElapsedMilliseconds>=1000||BufferBytes<131072){await Checkpoint(id,file,digest,received,total,CancellationToken.None);checkpoint.Restart();}
                            progress?.Report(new(id,"receiving",received,total));Boundary?.Invoke("download-chunk");ct.ThrowIfCancellationRequested();
                        }
                        if(total!=null&&received!=total)throw new InvalidDataException("受信が宣言容量より前に終了しました。");if(received==0)throw new InvalidDataException("空の取得結果は確定しません。");await Checkpoint(id,file,digest,received,total,ct);string hash=Hash(digest);
                        await Write((c,t)=>{Store.Exec(c,"UPDATE DownloadTransfer SET sha256=$hash,phase='body-verified',updatedUtc=$now WHERE id=$id;UPDATE Job SET phase='body-verified',updatedUtc=$now WHERE kind='download' AND target=$id",t,("$id",id),("$hash",hash),("$now",Store.Now()));},ct);
                    }
                    catch{await Checkpoint(id,file,digest,received,total,CancellationToken.None);throw;}
                }
                Boundary?.Invoke("body-verified");ct.ThrowIfCancellationRequested();return await Publish(Get(id),progress,ct);
            }
            catch(Exception e){await State(id,e is OperationCanceledException?"cancelled":e is InvalidDataException?"needs-review":"failed",error:e.Message);throw;}
        }
        finally{gate.Release();}
    }
    async Task Log(string id,string kind,object data)=>await Write((c,t)=>Tags.Audit(c,t,"download-"+kind,id,data));
    internal sealed class CompletedReceipt(TransferRow row,Files.ReadProtection protection):IDisposable
    {
        internal TransferRow Row=>row;
        internal async Task Reverify(CancellationToken ct)
        {
            Files.RejectLinkAncestors(row.OutputPath!);
            if(new FileInfo(row.OutputPath!).Length!=row.ReceivedBytes||await Files.Hash(row.OutputPath!,ct)!=row.Sha256)throw new InvalidDataException("保存済み取得ファイルの内容が変更されています。記録を保持して要確認にします。");
        }
        internal bool MatchesDatabase(SqliteConnection c,SqliteTransaction t)=>Convert.ToInt32(Store.Scalar(c,"SELECT COUNT(*) FROM DownloadTransfer WHERE id=$id AND state='complete' AND phase='committed' AND outputPath=$path AND sha256=$hash AND prefixHash=$hash AND receivedBytes=$bytes AND totalBytes IS $total",t,("$id",row.Id),("$path",row.OutputPath),("$hash",row.Sha256),("$bytes",row.ReceivedBytes),("$total",row.TotalBytes)))==1;
        public void Dispose()=>protection.Dispose();
    }
    internal async Task<CompletedReceipt> ProtectCompletedOutput(string id,CancellationToken ct)
    {
        var gate=Gate(id);await gate.WaitAsync(ct);
        try{var row=Get(id);if(row.State!="complete"||row.Phase!="committed")throw new InvalidDataException("保存結果の容量・ハッシュ記録が一致しません。");return new(row,await VerifyOutput(row,ct));}
        finally{gate.Release();}
    }
    async Task<Files.ReadProtection> VerifyOutput(TransferRow row,CancellationToken ct)
    {
        // Restored completed receipts can retain a verified, read-only source-root reference.
        // Publication checks ownership separately before writing a new output.
        if(row.OutputPath==null||row.Sha256==null)throw new InvalidDataException("保存結果の検証情報がありません。");
        if(row.ReceivedBytes<=0||row.TotalBytes!=null&&row.ReceivedBytes!=row.TotalBytes||row.PrefixHash!=row.Sha256)throw new InvalidDataException("保存結果の容量・ハッシュ記録が一致しません。");
        var protection=new Files.ReadProtection([row.OutputPath],ct);
        try{if(new FileInfo(row.OutputPath).Length!=row.ReceivedBytes||await Files.Hash(row.OutputPath,ct)!=row.Sha256)throw new InvalidDataException("保存済み取得ファイルの内容が変更されています。記録を保持して要確認にします。");return protection;}catch{protection.Dispose();throw;}
    }
    async Task<TransferRow> Publish(TransferRow row,IProgress<TransferProgress>? progress,CancellationToken ct)
    {
        using var publication=await store.ProtectDownloadPublication(ct);
        // A rename may have completed immediately before process termination.
        // Verify that published file before requiring the now-absent .part.
        if(row.OutputPath!=null&&!File.Exists(row.StagePath))
        {
            CheckOutput(row);using var recovered=await VerifyOutput(row,ct);
            await State(row.Id,"complete","committed",ct:ct);return Get(row.Id);
        }
        if(row.StagePath==null||row.Sha256==null||row.FileName==null)throw new InvalidDataException("取得確定の記録が不足しています。");CheckStage(row.Id,row.StagePath);using var stageParents=new WindowsDirectoryProtection(row.StagePath,ct);using var protection=new Files.ReadProtection([row.StagePath],ct);if(new FileInfo(row.StagePath).Length!=row.ReceivedBytes||await Files.Hash(row.StagePath,ct)!=row.Sha256)throw new InvalidDataException("取得ステージの内容が保存記録と一致しません。");
        if(row.ReceivedBytes<=0||row.TotalBytes!=null&&row.ReceivedBytes!=row.TotalBytes||row.PrefixHash!=row.Sha256)throw new InvalidDataException("取得確定の容量・ハッシュ記録が一致しません。途中ファイルを完了として公開しません。");
        await using(var sniff=new FileStream(row.StagePath,FileMode.Open,FileAccess.Read,FileShare.Read)){byte[] head=new byte[512];int count=await sniff.ReadAsync(head,ct);string text=Encoding.UTF8.GetString(head,0,count).TrimStart('\uFEFF',' ','\t','\r','\n');if(text.StartsWith("<!doctype html",StringComparison.OrdinalIgnoreCase)||text.StartsWith("<html",StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("受信内容はHTMLです。ファイルとして公開しません。");}
        if(row.OutputPath!=null){CheckOutput(row);if(File.Exists(row.OutputPath)){try{using var cached=await VerifyOutput(row,ct);await State(row.Id,"complete","committed",ct:ct);return Get(row.Id);}catch(InvalidDataException){await Log(row.Id,"incomplete-publication-preserved",new{row.OutputPath});}}}
        string output=Output(row);Files.RejectLinkAncestors(output);using var outputParents=new WindowsDirectoryProtection(output,ct);
        await Write((c,t)=>{Store.Exec(c,"UPDATE DownloadTransfer SET outputPath=$output,phase='publishing',updatedUtc=$now WHERE id=$id;UPDATE Job SET outputPath=$output,phase='publishing',updatedUtc=$now WHERE kind='download' AND target=$id",t,("$id",row.Id),("$output",output),("$now",Store.Now()));},ct);progress?.Report(new(row.Id,"publishing",row.ReceivedBytes,row.TotalBytes));
        Files.RejectLinkAncestors(output);
        if(Path.GetDirectoryName(row.StagePath)!.Equals(Path.GetDirectoryName(output),StringComparison.OrdinalIgnoreCase))
        {
            protection.Dispose();ct.ThrowIfCancellationRequested();
            WindowsFileRename.Move(row.StagePath,output,()=>{stageParents.Dispose();outputParents.Dispose();});
        }
        else
        {
            // Retain compatibility with interrupted downloads created by older versions.
            await using var input=new FileStream(row.StagePath,FileMode.Open,FileAccess.Read,FileShare.Read,131072,true);
            await using var file=new FileStream(output,FileMode.CreateNew,FileAccess.Write,FileShare.None,131072,true);
            await input.CopyToAsync(file,ct);file.Flush(true);
        }
        Boundary?.Invoke("output-published");ct.ThrowIfCancellationRequested();using var published=await VerifyOutput(row with{OutputPath=output},ct);await State(row.Id,"complete","committed",ct:ct);return Get(row.Id);
    }
    public async Task Recover(CancellationToken ct=default)=>await Write((c,t)=>{Store.Exec(c,"UPDATE DownloadTransfer SET state='interrupted',error='取得が中断しました。途中ファイルと保存済み検証記録を保持し、再試行できます。',updatedUtc=$now WHERE state='running';UPDATE Job SET state='interrupted',error='取得が中断しました。ジョブから再開できます。',updatedUtc=$now WHERE kind='download' AND state='running'",t,("$now",Store.Now()));},ct);
}
