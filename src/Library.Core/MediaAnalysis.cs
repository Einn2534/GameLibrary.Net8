using System.Globalization;
using System.Text.Json;

namespace Library.Core;

public record MediaInformation(string Id,double? Duration,int? Width,int? Height,string? Thumbnail,string? FetchedUtc,string? SourceHash,string? Error,bool ManualThumbnail);

public sealed partial class MediaAnalysis(Store store)
{
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string,SemaphoreSlim> Gates=new(StringComparer.OrdinalIgnoreCase);
    SemaphoreSlim Gate(string id)=>Gates.GetOrAdd(store.Root+"|"+id,_=>new SemaphoreSlim(1,1));
    public Action<string>? Boundary {get;set;}
    public MediaInformation Get(string id)
    {
        using var c=store.Open();return Store.Read(c,"SELECT m.id,m.duration,m.width,m.height,a.thumbnailPath,a.fetchedUtc,a.sourceHash,COALESCE(m.probeError,a.error),COALESCE(a.thumbnailManual,0) FROM MediaItem m LEFT JOIN MediaAsset a ON a.mediaId=m.id WHERE m.id=$id",r=>new MediaInformation(r.GetString(0),r.IsDBNull(1)?null:r.GetDouble(1),r.IsDBNull(2)?null:r.GetInt32(2),r.IsDBNull(3)?null:r.GetInt32(3),r.IsDBNull(4)?null:Path.Combine(store.Root,Files.SafeRelative(r.GetString(4))),r.IsDBNull(5)?null:r.GetString(5),r.IsDBNull(6)?null:r.GetString(6),r.IsDBNull(7)?null:r.GetString(7),r.GetBoolean(8)),null,("$id",id)).Single();
    }
    async Task Write(Action<Microsoft.Data.Sqlite.SqliteConnection> action,CancellationToken ct=default)
    {
        await store.Mutation.WaitAsync(ct);try{using var c=store.Open();action(c);}finally{store.Mutation.Release();}
    }
    async Task Phase(string id,string state,string phase,string? error=null)
    {
        await Write(c=>Store.Exec(c,"UPDATE Job SET state=$state,phase=$phase,error=$e,updatedUtc=$now WHERE kind='media-probe' AND target=$id",null,("$state",state),("$phase",phase),("$e",error),("$now",Store.Now()),("$id",id)));
    }
    public async Task<MediaInformation> Analyze(string id,string password="",bool force=false,CancellationToken ct=default)
    {
        var gate=Gate(id);await gate.WaitAsync(ct);try{return await AnalyzeLocked(id,password,force,ct);}finally{gate.Release();}
    }
    async Task<MediaInformation> AnalyzeLocked(string id,string password,bool force,CancellationToken ct,bool availableOnly=false)
    {
        await Write(c=>
        {
            if(Store.Scalar(c,"SELECT id FROM MediaItem WHERE id=$id",null,("$id",id))==null)throw new KeyNotFoundException("動画がありません。");
            Store.Exec(c,"INSERT INTO Job(id,kind,target,state,phase,updatedUtc) VALUES($job,'media-probe',$id,'running','resolving',$now) ON CONFLICT(kind,target) DO UPDATE SET state='running',phase='resolving',error=NULL,updatedUtc=excluded.updatedUtc",null,("$job",Store.Id()),("$id",id),("$now",Store.Now()));
        },ct);
        try
        {
            string input=availableOnly?await AvailablePath(id,ct):await new Importer(store).MediaPath(id,password,ct);using var protection=new Files.ReadProtection([input],ct);string hash=await Files.Hash(input,ct);
            using(var c=store.Open())if(Convert.ToInt32(Store.Scalar(c,"SELECT COUNT(*) FROM MediaSource ms JOIN ArchiveMember am ON am.id=ms.memberId JOIN Artifact a ON a.id=ms.artifactId WHERE ms.mediaId=$id AND COALESCE(am.sha256,CASE WHEN a.format!='folder' THEN a.sha256 END)=$hash",null,("$id",id),("$hash",hash)))==0)throw new InvalidDataException("解析対象の内容が登録した動画と一致しません。");
            var prior=Get(id);
            if(!force&&prior.SourceHash==hash&&prior.Error==null&&prior.Duration!=null&&prior.Thumbnail!=null&&File.Exists(prior.Thumbnail))
            {
                using var cachedProtection=new Files.ReadProtection([prior.Thumbnail],ct);using var c=store.Open();string? expected=Store.Scalar(c,"SELECT thumbnailHash FROM MediaAsset WHERE mediaId=$id",null,("$id",id)) as string;
                if(expected!=null&&await Files.Hash(prior.Thumbnail,ct)==expected){await Phase(id,"complete","cached");return prior;}
            }
            await Phase(id,"running","probing");var settings=store.GetSettings();
            string raw=await Files.Run(settings.Ffprobe,["-v","error","-protocol_whitelist","file,pipe","-show_entries","format=duration:stream=index,codec_type,width,height,duration:stream_disposition=attached_pic","-of","json",input],ct,60);
            using var json=JsonDocument.Parse(raw);var stream=json.RootElement.GetProperty("streams").EnumerateArray().FirstOrDefault(s=>s.TryGetProperty("codec_type",out var type)&&type.GetString()=="video"&&(!s.TryGetProperty("disposition",out var disp)||!disp.TryGetProperty("attached_pic",out var attached)||attached.GetInt32()==0));
            if(stream.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("動画ストリームを取得できませんでした。");
            int width=stream.GetProperty("width").GetInt32(),height=stream.GetProperty("height").GetInt32();if(width<=0||height<=0||width>32768||height>32768)throw new InvalidDataException("解像度の値が不正です。");
            double? duration=null;
            foreach(var candidate in new[]{json.RootElement.TryGetProperty("format",out var format)&&format.TryGetProperty("duration",out var fd)?fd.ToString():null,stream.TryGetProperty("duration",out var sd)?sd.ToString():null})if(double.TryParse(candidate,NumberStyles.Float,CultureInfo.InvariantCulture,out var parsed)&&double.IsFinite(parsed)&&parsed>=0){duration=parsed;break;}
            await Write(c=>
            {
                using var t=c.BeginTransaction();Store.Exec(c,"UPDATE MediaItem SET duration=$duration,width=$width,height=$height,probeError=NULL WHERE id=$id; INSERT INTO MediaAsset(mediaId,sourceHash,rawJson,fetchedUtc) VALUES($id,$hash,$raw,$now) ON CONFLICT(mediaId) DO UPDATE SET sourceHash=excluded.sourceHash,rawJson=excluded.rawJson,fetchedUtc=excluded.fetchedUtc,error=NULL",t,("$id",id),("$duration",duration),("$width",width),("$height",height),("$hash",hash),("$raw",raw),("$now",Store.Now()));t.Commit();
            },ct);Boundary?.Invoke("probe-committed");ct.ThrowIfCancellationRequested();
            if(Get(id).ManualThumbnail){using var manualProtection=ProtectThumbnail(id,ct,out _);await Phase(id,"complete","manual-thumbnail-kept");return Get(id);}
            await Phase(id,"running","thumbnail");string relative="cache/media/"+Store.Id()+".jpg";string output=Path.Combine(store.Root,Files.SafeRelative(relative));Files.RejectLinkAncestors(output);Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            string scratch=output+".pending.jpg";
            await Files.Run(settings.Ffmpeg,["-nostdin","-v","error","-n","-protocol_whitelist","file,pipe","-i",input,"-map","0:"+stream.GetProperty("index").GetInt32(),"-frames:v","1","-vf","scale=320:180:force_original_aspect_ratio=decrease","-threads","2","-q:v","3",scratch],ct,60);
            Files.RejectLinkAncestors(scratch);if(!File.Exists(scratch)||new FileInfo(scratch).Length==0||new FileInfo(scratch).Length>5*1024*1024)throw new InvalidDataException("サムネイルの生成結果が不正です。");string imageHash=await Files.Hash(scratch,ct);Boundary?.Invoke("thumbnail-verified");ct.ThrowIfCancellationRequested();Files.RejectLinkAncestors(output);File.Move(scratch,output);
            Boundary?.Invoke("thumbnail-published");using var outputProtection=new Files.ReadProtection([output],ct);
            if(await Files.Hash(output,ct)!=imageHash)throw new InvalidDataException("公開したサムネイルの内容が一致しません。");
            await Write(c=>Store.Exec(c,"UPDATE MediaAsset SET thumbnailPath=$p,thumbnailHash=$hash,error=NULL WHERE mediaId=$id AND thumbnailManual=0",null,("$p",relative),("$hash",imageHash),("$id",id)),ct);
            await Phase(id,"complete","committed");return Get(id);
        }
        catch(Exception e)
        {
            await Write(c=>Store.Exec(c,"UPDATE MediaItem SET probeError=$e WHERE id=$id; UPDATE MediaAsset SET error=$e WHERE mediaId=$id",null,("$id",id),("$e",e.Message)));
            await Phase(id,e is OperationCanceledException?"cancelled":"failed","retry-required",e.Message);throw;
        }
    }
    public async Task<string> SetThumbnail(string id,string input,CancellationToken ct=default)
    {
        var gate=Gate(id);await gate.WaitAsync(ct);try{return await SetThumbnailLocked(id,input,ct);}finally{gate.Release();}
    }
    async Task<string> SetThumbnailLocked(string id,string input,CancellationToken ct)
    {
        Files.RejectLinkAncestors(input);using var protection=new Files.ReadProtection([input],ct);if(new FileInfo(input).Length>5*1024*1024)throw new InvalidDataException("画像は5MiB以内で指定してください。");
        byte[] bytes=await File.ReadAllBytesAsync(input,ct);bool png=bytes.Length>24&&bytes.AsSpan(0,8).SequenceEqual(new byte[]{137,80,78,71,13,10,26,10});bool jpg=bytes.Length>4&&bytes[0]==255&&bytes[1]==216&&bytes[2]==255;
        if(!png&&!jpg)throw new InvalidDataException("PNGまたはJPEG画像を選択してください。");
        string raw=await Files.Run(store.GetSettings().Ffprobe,["-v","error","-protocol_whitelist","file,pipe","-select_streams","v:0","-show_entries","stream=codec_name,width,height","-of","json",input],ct,30);
        using var image=JsonDocument.Parse(raw);var stream=image.RootElement.GetProperty("streams").EnumerateArray().FirstOrDefault();
        if(stream.ValueKind!=JsonValueKind.Object||!stream.TryGetProperty("codec_name",out var codec)||codec.GetString() is not ("png" or "mjpeg")||!stream.TryGetProperty("width",out var width)||!stream.TryGetProperty("height",out var height)||width.GetInt32()<=0||height.GetInt32()<=0||(long)width.GetInt32()*height.GetInt32()>40000000)throw new InvalidDataException("画像の構成や解像度を確認できません。");
        string relative="cache/media/"+Store.Id()+(png?".png":".jpg"),output=Path.Combine(store.Root,relative);Files.RejectLinkAncestors(output);Directory.CreateDirectory(Path.GetDirectoryName(output)!);await using(var f=new FileStream(output,FileMode.CreateNew,FileAccess.Write,FileShare.None)){await f.WriteAsync(bytes,ct);f.Flush(true);}string hash=await Files.Hash(output,ct);
        using var outputProtection=new Files.ReadProtection([output],ct);if(await Files.Hash(output,ct)!=hash)throw new InvalidDataException("手動画像の保存内容が一致しません。");
        await Write(c=>Store.Exec(c,"INSERT INTO MediaAsset(mediaId,fetchedUtc,thumbnailPath,thumbnailHash,thumbnailManual) VALUES($id,$now,$p,$hash,1) ON CONFLICT(mediaId) DO UPDATE SET thumbnailPath=excluded.thumbnailPath,thumbnailHash=excluded.thumbnailHash,thumbnailManual=1",null,("$id",id),("$now",Store.Now()),("$p",relative),("$hash",hash)),ct);return output;
    }
    public byte[] ReadThumbnail(string id)
    {
        using var protection=ProtectThumbnail(id,default,out var bytes);return bytes;
    }
    // Keep this lease through the completion write when the saved image is reused.
    Files.ReadProtection ProtectThumbnail(string id,CancellationToken ct,out byte[] bytes)
    {
        using var c=store.Open();var reference=Store.Read(c,"SELECT thumbnailPath,thumbnailHash FROM MediaAsset WHERE mediaId=$id AND thumbnailPath IS NOT NULL",r=>(Path:r.GetString(0),Hash:r.IsDBNull(1)?null:r.GetString(1)),null,("$id",id)).SingleOrDefault();
        if(reference.Path==null||!Files.SafeRelative(reference.Path).StartsWith("cache/media/",StringComparison.Ordinal)||reference.Hash==null||reference.Hash.Length!=64||!reference.Hash.All(Uri.IsHexDigit))throw new InvalidDataException("サムネイルの検証情報がありません。");
        string path=Path.Combine(store.Root,reference.Path);var protection=new Files.ReadProtection([path],ct);
        try
        {
            if(new FileInfo(path).Length>5*1024*1024)throw new InvalidDataException("サムネイルが上限を超えています。");bytes=File.ReadAllBytes(path);
            if(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))!=reference.Hash)throw new InvalidDataException("保存済みサムネイルの内容が変更されています。");return protection;
        }
        catch{protection.Dispose();throw;}
    }
    public async Task Recover(CancellationToken ct=default)
    {
        await Write(c=>Store.Exec(c,"UPDATE Job SET state='interrupted',error='動画解析が中断しました。保存済みの情報を保持し、未完の画像を再取得できます。',updatedUtc=$now WHERE kind='media-probe' AND state='running'",null,("$now",Store.Now())),ct);
    }
}
