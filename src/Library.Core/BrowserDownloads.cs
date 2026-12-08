namespace Library.Core;

public record BrowserDownloadRequest(string TransferId,string PageUrl,string StagePath,long MaximumBytes);
public record BrowserDownloadResult(string ResponseUrl,string FileName,long ReceivedBytes,long? TotalBytes);
public delegate Task<BrowserDownloadResult> BrowserDownloadHandler(BrowserDownloadRequest request,IProgress<TransferProgress>? progress,CancellationToken ct);

public static class BrowserDownloadRules
{
    public static bool IsWorkuploadPage(string url)
    {
        try{var uri=DownloadHttp.PublicUrl(url);return uri.IsDefaultPort&&uri.Host is "workupload.com" or "www.workupload.com"&&System.Text.RegularExpressions.Regex.IsMatch(uri.AbsolutePath,@"^/file/[A-Za-z0-9]+/?$",System.Text.RegularExpressions.RegexOptions.None,TimeSpan.FromSeconds(1));}
        catch(ArgumentException){return false;}
    }
    public static bool IsWorkuploadUrl(string url)
    {
        try{var uri=DownloadHttp.PublicUrl(url);return uri.IsDefaultPort&&(uri.Host=="workupload.com"||uri.Host.EndsWith(".workupload.com",StringComparison.OrdinalIgnoreCase));}
        catch(ArgumentException){return false;}
    }
    public static string WorkuploadStartUrl(string pageUrl)
    {
        if(!IsWorkuploadPage(pageUrl))throw new ArgumentException("Workuploadのファイルページを指定してください。");
        var uri=new Uri(pageUrl);
        return new UriBuilder(uri){Path="/start/"+uri.AbsolutePath.TrimEnd('/').Split('/')[^1],Query="",Fragment=""}.Uri.AbsoluteUri;
    }
    public static bool IsDownloadUrl(string url)=>IsWorkuploadUrl(url)||url.StartsWith("blob:",StringComparison.Ordinal)&&IsWorkuploadUrl(url[5..]);
    public static string ArchiveName(string name)
    {
        name=Path.GetFileName(name.Replace('\\','/'));
        if(name.Length==0||name.Length>200||name.IndexOfAny(Path.GetInvalidFileNameChars())>=0||!new[]{".zip",".rar",".7z"}.Contains(Path.GetExtension(name),StringComparer.OrdinalIgnoreCase))throw new InvalidDataException("確認画面から取得できるのはZIP・RAR・7zのアーカイブです。");
        return name;
    }
}

public sealed partial class Downloads
{
    public async Task<TransferRow> ReceiveInBrowser(string id,BrowserDownloadHandler browser,IProgress<TransferProgress>? progress=null,CancellationToken ct=default)
    {
        if(MaximumBytes<1)throw new ArgumentOutOfRangeException(nameof(MaximumBytes));
        var gate=Gate(id);await gate.WaitAsync(ct);
        try
        {
            var prior=Get(id);await State(id,"running",error:null,ct:ct);
            try
            {
                if(prior.State=="complete"){using var cached=await VerifyOutput(prior,ct);await State(id,"complete","committed",ct:ct);return Get(id);}
                if(prior.Phase is "body-verified" or "publishing" or "output-published")return await Publish(prior,progress,ct);
                if(!BrowserDownloadRules.IsWorkuploadPage(prior.RequestUrl))throw new ArgumentException("アプリ内の人間確認にはWorkuploadのファイルページを指定してください。");
                string stage=Stage(id);CheckStage(id,stage);var directoryIds=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
                using(var publication=await store.ProtectDownloadPublication(ct))using(var parents=new WindowsDirectoryProtection(stage,ct))
                {
                    if(File.Exists(stage))throw new IOException("取得先の途中ファイルが既に存在します。");
                    for(string? directory=Path.GetDirectoryName(stage);directory!=null;directory=Path.GetDirectoryName(directory))directoryIds[directory]=FolderIdentity.Key(directory);
                    await Write((c,t)=>Store.Exec(c,"UPDATE DownloadTransfer SET phase='browser-wait',stagePath=$path,outputPath=NULL,responseUrl=NULL,fileName=NULL,etag=NULL,totalBytes=NULL,receivedBytes=0,prefixHash=NULL,sha256=NULL,updatedUtc=$now WHERE id=$id;UPDATE Job SET phase='browser-wait',stagePath=$path,outputPath=NULL,updatedUtc=$now WHERE kind='download' AND target=$id",t,("$id",id),("$path",stage),("$now",Store.Now())),ct);
                }
                progress?.Report(new(id,"browser-wait",0,null,"Workuploadの自動チェックとダウンロードを開始しています。"));
                // Chromium needs its own directory handles to create and rename the download.
                // Reacquire protection and check every parent identity before accepting its file.
                var result=await browser(new(id,prior.RequestUrl,stage,MaximumBytes),progress,ct);ct.ThrowIfCancellationRequested();
                if(!BrowserDownloadRules.IsDownloadUrl(result.ResponseUrl))throw new InvalidDataException("確認した配布先とダウンロード元が一致しません。");
                string name=BrowserDownloadRules.ArchiveName(result.FileName);CheckStage(id,stage);
                using(var publication=await store.ProtectDownloadPublication(ct))using(var parents=new WindowsDirectoryProtection(stage,ct))using(var protection=new Files.ReadProtection([stage],ct))
                {
                    if(directoryIds.Any(d=>FolderIdentity.Key(d.Key)!=d.Value))throw new InvalidDataException("確認画面の保存先フォルダーが変更されました。");
                    long bytes=new FileInfo(stage).Length;
                    if(bytes<=0||bytes>MaximumBytes||bytes!=result.ReceivedBytes||result.TotalBytes<0||result.TotalBytes!=null&&bytes!=result.TotalBytes)throw new InvalidDataException("確認画面の受信容量と保存ファイルの容量が一致しません。");
                    string hash=await Files.Hash(stage,ct);
                    await Write((c,t)=>{Store.Exec(c,"UPDATE DownloadTransfer SET phase='body-verified',fileName=$name,responseUrl=$url,receivedBytes=$bytes,totalBytes=$total,prefixHash=$hash,sha256=$hash,updatedUtc=$now WHERE id=$id;UPDATE Job SET phase='body-verified',updatedUtc=$now WHERE kind='download' AND target=$id",t,("$id",id),("$name",name),("$url",result.ResponseUrl),("$bytes",bytes),("$total",result.TotalBytes),("$hash",hash),("$now",Store.Now()));Tags.Audit(c,t,"download-browser-received",id,new{result.ResponseUrl,name,bytes,hash});},ct);
                }
                Boundary?.Invoke("body-verified");ct.ThrowIfCancellationRequested();return await Publish(Get(id),progress,ct);
            }
            catch(Exception error){await State(id,error is OperationCanceledException?"cancelled":error is InvalidDataException?"needs-review":"failed",error:error.Message);throw;}
        }
        finally{gate.Release();}
    }
}
