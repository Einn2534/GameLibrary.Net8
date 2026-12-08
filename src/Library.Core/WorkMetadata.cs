using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Library.Core;

public record MetadataDocument(string Provider,string Url,string Title,string Description,string ArticleUrl,string StoreUrl,string? ImageUrl,string[] Tags,string? ExternalId,string? ProductType,string ResponseUrl,string Raw,string[]? StoreCandidates=null);
public record MetadataSource(string Id,string WorkId,string Provider,string Url,string FetchedUtc,string Summary,string? Error);
public record WorkInformation(string WorkId,string ArticleUrl,string StoreUrl,string? Thumbnail,string? ThumbnailHash,bool ManualThumbnail,string? FetchedUtc,string? Error,string[] ManualFields,MetadataSource[] Sources);
public readonly record struct WorkImageInfo(string Format,int Width,int Height);

public sealed partial class WorkMetadata(Store store)
{
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string,SemaphoreSlim> Gates=new(StringComparer.OrdinalIgnoreCase);
    public Action<string>? Boundary {get;set;}
    SemaphoreSlim Gate(string work)=>Gates.GetOrAdd(store.Root+"|"+work,_=>new SemaphoreSlim(1,1));
    static string AssociationStamp(Microsoft.Data.Sqlite.SqliteConnection c,string work,Microsoft.Data.Sqlite.SqliteTransaction? t=null)=>
        Store.Scalar(c,"SELECT group_concat(value,'|') FROM (SELECT id||':'||active value FROM IdentityDecision WHERE leftId=$w OR rightId=$w ORDER BY id)",t,("$w",work)) as string??"";
    static bool Owns(Microsoft.Data.Sqlite.SqliteConnection c,string work,string stamp,Microsoft.Data.Sqlite.SqliteTransaction? t=null)=>Store.WorkId(c,work,t)==work&&AssociationStamp(c,work,t)==stamp;
    static void RequireOwner(Microsoft.Data.Sqlite.SqliteConnection c,string work,string stamp,Microsoft.Data.Sqlite.SqliteTransaction? t=null)
    {
        if(!Owns(c,work,stamp,t))throw new InvalidOperationException("取得中に作品の対応が変更されました。結果を適用せず、現在の作品を確認して再取得してください。");
    }
    public WorkInformation Get(string work)
    {
        using var c=store.Open();work=Store.WorkId(c,work);
        var data=Store.Read(c,"SELECT articleUrl,storeUrl,thumbnailPath,thumbnailHash,thumbnailManual,fetchedUtc,error FROM WorkMetadata WHERE workId=$id",r=>new WorkInformation(work,r.GetString(0),r.GetString(1),r.IsDBNull(2)?null:Path.Combine(store.Root,Files.SafeRelative(r.GetString(2))),r.IsDBNull(3)?null:r.GetString(3),r.GetBoolean(4),r.IsDBNull(5)?null:r.GetString(5),r.IsDBNull(6)?null:r.GetString(6),[],[]),null,("$id",work)).SingleOrDefault()??new(work,"","",null,null,false,null,null,[],[]);
        return data with{ManualFields=Store.Read(c,"SELECT field FROM WorkFieldManual WHERE workId=$w ORDER BY field",r=>r.GetString(0),null,("$w",work)).ToArray(),Sources=Store.Read(c,"SELECT s.id,s.workId,s.provider,s.url,s.fetchedUtc,s.summary,s.error FROM SourceRecord s JOIN CanonicalWork cw ON cw.id=s.workId WHERE cw.canonicalId=$w ORDER BY s.fetchedUtc DESC,s.id LIMIT 100",r=>new MetadataSource(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetString(4),r.GetString(5),r.IsDBNull(6)?null:r.GetString(6)),null,("$w",work)).ToArray()};
    }
    public MetadataDocument SourceDocument(string source)
    {
        using var c=store.Open();string raw=Store.Scalar(c,"SELECT raw FROM SourceRecord WHERE id=$id",null,("$id",source)) as string??throw new KeyNotFoundException("出典がありません。");return JsonSerializer.Deserialize<MetadataDocument>(raw)??throw new InvalidDataException("出典の原データがありません。");
    }
    async Task Write(Action<Microsoft.Data.Sqlite.SqliteConnection> action,CancellationToken ct=default){await store.Mutation.WaitAsync(ct);try{using var c=store.Open();action(c);}finally{store.Mutation.Release();}}
    static Uri Https(string url){if(!Uri.TryCreate(url,UriKind.Absolute,out var uri)||uri.Scheme!="https"||uri.UserInfo.Length>0||uri.IsLoopback||Uri.CheckHostName(uri.Host)!=UriHostNameType.Dns)throw new ArgumentException("公開HTTPSのURLを指定してください。");return uri;}
    static bool SourceHost(string host)=>host is "store.steampowered.com" or "kimochi.info" or "www.kimochi.info";
    static bool ImageHost(string host)=>host.EndsWith(".steamstatic.com",StringComparison.OrdinalIgnoreCase)||host.EndsWith(".steampowered.com",StringComparison.OrdinalIgnoreCase)||host.EndsWith(".googleusercontent.com",StringComparison.OrdinalIgnoreCase)||host=="kimochi.info"||host.EndsWith(".kimochi.info",StringComparison.OrdinalIgnoreCase);
    static async Task<(byte[] Bytes,string ResponseUrl)> Fetch(Uri uri,int limit,bool image,CancellationToken ct)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);deadline.CancelAfter(TimeSpan.FromSeconds(30));using var handler=new HttpClientHandler{AllowAutoRedirect=false};using var client=new HttpClient(handler);client.DefaultRequestHeaders.UserAgent.ParseAdd("GameLibraryNext/0.1");
        for(int redirects=0;redirects<6;redirects++)
        {
            uri=Https(uri.AbsoluteUri);if(!(image?ImageHost(uri.Host):SourceHost(uri.Host)))throw new InvalidDataException("取得元の対応外ホストへの遷移は保留します："+uri.Host);
            using var response=await client.GetAsync(uri,HttpCompletionOption.ResponseHeadersRead,deadline.Token);
            if((int)response.StatusCode is >=300 and <400){var next=response.Headers.Location??throw new InvalidDataException("転送先がありません。");uri=next.IsAbsoluteUri?next:new Uri(uri,next);continue;}
            response.EnsureSuccessStatusCode();if(response.Content.Headers.ContentLength>limit)throw new InvalidDataException("取得データが上限を超えています。");await using var input=await response.Content.ReadAsStreamAsync(deadline.Token);using var output=new MemoryStream();byte[] buffer=new byte[65536];int read;
            while((read=await input.ReadAsync(buffer,deadline.Token))!=0){if(output.Length+read>limit)throw new InvalidDataException("取得データが上限を超えています。");output.Write(buffer,0,read);}return(output.ToArray(),uri.AbsoluteUri);
        }throw new InvalidDataException("転送回数が上限を超えています。");
    }
    static string Text(string html)=>WebUtility.HtmlDecode(Regex.Replace(Regex.Replace(html,@"<(script|style)\b[^>]*>.*?</\1>","",RegexOptions.IgnoreCase|RegexOptions.Singleline,TimeSpan.FromSeconds(1)),"<[^>]+>"," ",RegexOptions.Singleline,TimeSpan.FromSeconds(1))).Trim();
    static string ArticleTitle(string title)
    {
        string decoded=WebUtility.HtmlDecode(title).Trim();
        string clean=Regex.Replace(decoded,@"\s*[-–—|]\s*Kimochi Gaming\s*$","",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1)).TrimEnd();
        return clean.Length>0?clean:decoded;
    }
    static string? ArticleImage(string html,Uri article,string title)
    {
        string image=Meta(html,"og:image");if(image.Length==0)image=Meta(html,"twitter:image");
        if(image.Length>0&&Uri.TryCreate(article,image,out var meta)&&meta.Scheme=="https"&&ImageHost(meta.Host))return meta.AbsoluteUri;
        var product=Regex.Match(title,@"\bRJ\d+\b",RegexOptions.IgnoreCase,TimeSpan.FromSeconds(1));
        if(!product.Success)return null;
        foreach(Match tag in Regex.Matches(html,@"<img\b[^>]*>",RegexOptions.IgnoreCase,TimeSpan.FromSeconds(1)))
        {
            var src=Regex.Match(tag.Value,"\\bsrc\\s*=\\s*[\"']([^\"']+)[\"']",RegexOptions.IgnoreCase,TimeSpan.FromSeconds(1));
            if(!src.Success||!Uri.TryCreate(article,WebUtility.HtmlDecode(src.Groups[1].Value),out var candidate)||candidate.Scheme!="https"||!ImageHost(candidate.Host))continue;
            if(Path.GetFileName(candidate.AbsolutePath).StartsWith(product.Value+"_img_main.",StringComparison.OrdinalIgnoreCase))return candidate.AbsoluteUri;
        }
        return null;
    }
    static MetadataDocument NormalizeArticle(MetadataDocument document)=>document.Provider=="kimochi"?document with{Title=ArticleTitle(document.Title),ImageUrl=document.ImageUrl??ArticleImage(document.Raw,Https(document.Url),document.Title)}:document;
    static string Meta(string html,string key)
    {
        foreach(Match m in Regex.Matches(html,"<meta\\b[^>]*>",RegexOptions.IgnoreCase,TimeSpan.FromSeconds(1)))
        {
            var attributes=Regex.Matches(m.Value,"([a-zA-Z_:][-a-zA-Z0-9_:]*)\\s*=\\s*(?:\"([^\"]*)\"|'([^']*)')",RegexOptions.None,TimeSpan.FromSeconds(1)).ToDictionary(a=>a.Groups[1].Value,a=>WebUtility.HtmlDecode(a.Groups[2].Success?a.Groups[2].Value:a.Groups[3].Value),StringComparer.OrdinalIgnoreCase);
            if((attributes.GetValueOrDefault("property")??attributes.GetValueOrDefault("name"))?.Equals(key,StringComparison.OrdinalIgnoreCase)==true)return attributes.GetValueOrDefault("content")??"";
        }return "";
    }
    public async Task<MetadataDocument> ReadSource(string url,CancellationToken ct=default)
    {
        var uri=Https(url);
        if(uri.Host=="store.steampowered.com")
        {
            var match=Regex.Match(uri.AbsolutePath,@"^/app/([1-9][0-9]*)(?:/|$)",RegexOptions.None,TimeSpan.FromSeconds(1));if(!match.Success||!int.TryParse(match.Groups[1].Value,out int app))throw new ArgumentException("Steamの作品ページURL（/app/番号）を指定してください。");
            string language=store.GetSettings().Language=="en"?"english":"japanese";var fetched=await Fetch(new Uri($"https://store.steampowered.com/api/appdetails?appids={app}&l={language}&cc=jp"),2*1024*1024,false,ct);string raw=Encoding.UTF8.GetString(fetched.Bytes);using var json=JsonDocument.Parse(raw);
            if(!json.RootElement.TryGetProperty(app.ToString(CultureInfo.InvariantCulture),out var result)||!result.TryGetProperty("success",out var success)||!success.GetBoolean())throw new InvalidDataException("Steamでその作品の情報を取得できませんでした。");var d=result.GetProperty("data");if(d.GetProperty("steam_appid").GetInt32()!=app)throw new InvalidDataException("取得したSteam IDが要求したIDと一致しません。");string type=d.GetProperty("type").GetString()??"unknown";
            var genreTags=d.TryGetProperty("genres",out var genres)?genres.EnumerateArray().Select(g=>g.GetProperty("description").GetString()??"").Where(s=>s.Length is >0 and <=100).Distinct().Take(100).ToArray():[];
            return new("steam",$"https://store.steampowered.com/app/{app}/",d.GetProperty("name").GetString()??"",d.TryGetProperty("short_description",out var desc)?Text(desc.GetString()??""):"","",$"https://store.steampowered.com/app/{app}/",d.TryGetProperty("header_image",out var image)?image.GetString():null,genreTags,app.ToString(CultureInfo.InvariantCulture),type,fetched.ResponseUrl,raw);
        }
        if(uri.Host is not ("kimochi.info" or "www.kimochi.info"))throw new ArgumentException("メタデータ取得はkimochi.infoの記事、Steamの作品ページに対応しています。");
        var page=await Fetch(uri,8*1024*1024,false,ct);return ParseArticle(Encoding.UTF8.GetString(page.Bytes),uri.AbsoluteUri) with{ResponseUrl=page.ResponseUrl};
    }
    public static MetadataDocument ParseArticle(string html,string url)
    {
        var uri=KimochiDownloads.Source(url);string title=Meta(html,"og:title"),description=Meta(html,"description");if(title.Length==0){var heading=Regex.Match(html,@"<h1\b[^>]*>(.*?)</h1>",RegexOptions.IgnoreCase|RegexOptions.Singleline,TimeSpan.FromSeconds(1));if(heading.Success)title=Text(heading.Groups[1].Value);}if(title.Length==0)throw new InvalidDataException("記事タイトルを確認できませんでした。");
        var stores=new List<string>();var tags=new List<string>();
        foreach(Match link in Regex.Matches(html,@"<a\b(?<attributes>[^>]*)>(?<label>.*?)</a>",RegexOptions.IgnoreCase|RegexOptions.Singleline,TimeSpan.FromSeconds(1)))
        {
            var href=Regex.Match(link.Groups["attributes"].Value,"href\\s*=\\s*[\"']([^\"']+)[\"']",RegexOptions.IgnoreCase,TimeSpan.FromSeconds(1));if(!href.Success||!Uri.TryCreate(uri,WebUtility.HtmlDecode(href.Groups[1].Value),out var target)||target.Scheme!="https")continue;string label=Text(link.Groups["label"].Value);
            if((label.Contains("Official Store",StringComparison.OrdinalIgnoreCase)||label.Contains("公式ストア",StringComparison.Ordinal))&&(target.Host=="store.steampowered.com"||target.Host=="www.dlsite.com"||target.Host=="www.dmm.co.jp"||target.Host.EndsWith(".itch.io",StringComparison.OrdinalIgnoreCase)))stores.Add(target.AbsoluteUri);
            if(target.Host==uri.Host&&target.AbsolutePath.StartsWith("/tag/",StringComparison.Ordinal)&&label.Length is >0 and <=100)tags.Add(label);
        }
        string[] candidates=stores.Distinct(StringComparer.Ordinal).ToArray();return NormalizeArticle(new("kimochi",uri.AbsoluteUri,title,description,uri.AbsoluteUri,candidates.Length==1?candidates[0]:"",null,tags.Distinct().Take(100).ToArray(),null,null,uri.AbsoluteUri,html,candidates));
    }
    public Task<WorkInformation> Acquire(string work,string url,CancellationToken ct=default)=>Acquire(work,url,null,ct);
    public Task<WorkInformation> ApplyCachedSource(string work,string source,CancellationToken ct=default)
    {
        var document=SourceDocument(source);var uri=Https(document.Url);
        if(!(document.Provider=="kimochi"&&uri.Host is "kimochi.info" or "www.kimochi.info"||document.Provider=="steam"&&uri.Host=="store.steampowered.com"))throw new InvalidDataException("保存済み記事の取得元を確認できません。");
        return Acquire(work,document.Url,source,ct);
    }
    async Task<WorkInformation> Acquire(string work,string url,string? cachedSource,CancellationToken ct)
    {
        var requested=Https(url);if(!SourceHost(requested.Host))throw new ArgumentException("kimochi.infoの記事、Steamの作品ページを指定してください。");
        if(requested.Host=="store.steampowered.com"){var id=Regex.Match(requested.AbsolutePath,@"^/app/([1-9][0-9]*)(?:/|$)",RegexOptions.None,TimeSpan.FromSeconds(1));if(!id.Success||!int.TryParse(id.Groups[1].Value,out int app))throw new ArgumentException("Steamの作品ページURL（/app/番号）を指定してください。");url=$"https://store.steampowered.com/app/{app}/";}else url=requested.AbsoluteUri;
        string stamp;using(var c=store.Open()){using var t=c.BeginTransaction(deferred:true);work=Store.WorkId(c,work,t);stamp=AssociationStamp(c,work,t);t.Commit();}var gate=Gate(work);await gate.WaitAsync(ct);string target=work+"|"+url;try
        {
            await Write(c=>Store.Exec(c,"INSERT INTO Job(id,kind,target,state,phase,manifest,updatedUtc) VALUES($id,'metadata',$target,'running','fetching',$json,$now) ON CONFLICT(kind,target) DO UPDATE SET state='running',phase='fetching',manifest=excluded.manifest,error=NULL,updatedUtc=excluded.updatedUtc",null,("$id",Store.Id()),("$target",target),("$json",JsonSerializer.Serialize(new{work,url,cachedSource})),("$now",Store.Now())),ct);
            try
            {
                var document=NormalizeArticle(cachedSource==null?await ReadSource(url,ct):SourceDocument(cachedSource));if(string.IsNullOrWhiteSpace(document.Title)||document.Title.Length>500||document.Description==null||document.Description.Length>20000||document.Tags==null||document.Tags.Length>100||Https(document.Url).AbsoluteUri!=url)throw new InvalidDataException("取得したタイトル・説明が上限を超えるか空です。");string source="",now=Store.Now(),fetched=now;bool sameImageSource=false;
                if(cachedSource!=null){using var c=store.Open();string? raw=Store.Scalar(c,"SELECT s.raw FROM WorkMetadata m JOIN SourceRecord s ON s.id=m.sourceId WHERE m.workId=$w",null,("$w",work)) as string;if(!string.IsNullOrEmpty(raw)){try{var previous=JsonSerializer.Deserialize<MetadataDocument>(raw);sameImageSource=previous?.Url==document.Url&&previous.ImageUrl==document.ImageUrl;}catch(JsonException){}}}
                if(cachedSource!=null){using var c=store.Open();fetched=Store.Scalar(c,"SELECT fetchedUtc FROM SourceRecord WHERE id=$id",null,("$id",cachedSource)) as string??throw new KeyNotFoundException("出典がありません。");}
                await Write(c=>
                {
                    using var t=c.BeginTransaction();RequireOwner(c,work,stamp,t);Store.Exec(c,"INSERT INTO SourceRecord(id,workId,provider,url,fetchedUtc,raw) VALUES($id,$w,$p,$url,$fetched,$raw) ON CONFLICT(workId,provider,url) DO UPDATE SET fetchedUtc=excluded.fetchedUtc,raw=excluded.raw,error=NULL",t,("$id",Store.Id()),("$w",work),("$p",document.Provider),("$url",document.Url),("$fetched",fetched),("$raw",JsonSerializer.Serialize(document)));source=(string)Store.Scalar(c,"SELECT id FROM SourceRecord WHERE workId=$w AND provider=$p AND url=$url",t,("$w",work),("$p",document.Provider),("$url",document.Url))!;
                    Store.Exec(c,"UPDATE SourceRecord SET summary=$summary WHERE id=$id",t,("$id",source),("$summary",JsonSerializer.Serialize(document with{Raw=""})));
                    Store.Exec(c,"INSERT OR IGNORE INTO WorkAlias SELECT id,title FROM Work WHERE id=$w AND title<>$title AND NOT EXISTS(SELECT 1 FROM WorkFieldManual WHERE workId=$w AND field='title');UPDATE Work SET title=CASE WHEN EXISTS(SELECT 1 FROM WorkFieldManual WHERE workId=$w AND field='title') THEN title ELSE $title END,description=CASE WHEN EXISTS(SELECT 1 FROM WorkFieldManual WHERE workId=$w AND field='description') THEN description ELSE $desc END,updatedUtc=$now WHERE id=$w",t,("$w",work),("$title",document.Title),("$desc",document.Description),("$now",now));
                    Store.Exec(c,"INSERT OR IGNORE INTO WorkMetadata(workId) VALUES($w);UPDATE WorkMetadata SET articleUrl=CASE WHEN EXISTS(SELECT 1 FROM WorkFieldManual WHERE workId=$w AND field='articleUrl') THEN articleUrl ELSE CASE WHEN $article='' THEN articleUrl ELSE $article END END,storeUrl=CASE WHEN EXISTS(SELECT 1 FROM WorkFieldManual WHERE workId=$w AND field='storeUrl') THEN storeUrl ELSE CASE WHEN $store='' THEN storeUrl ELSE $store END END,sourceId=$source,fetchedUtc=$fetched,error=NULL WHERE workId=$w;UPDATE Job SET phase='metadata-committed',updatedUtc=$now WHERE kind='metadata' AND target=$target",t,("$w",work),("$article",document.ArticleUrl),("$store",document.StoreUrl),("$source",source),("$fetched",fetched),("$now",now),("$target",target));
                    if(document.ExternalId!=null&&document.ProductType!=null)Store.Exec(c,"INSERT INTO ExternalIdentity VALUES($id,$w,$provider,$external,$type,1) ON CONFLICT(workId,provider,externalId,productType) DO UPDATE SET verified=1",t,("$id",Store.Id()),("$w",work),("$provider",document.Provider),("$external",document.ExternalId),("$type",document.ProductType));Tags.SetAutomatic(c,t,"work",work,document.Provider+":"+document.Url,document.Tags);Tags.Audit(c,t,"metadata-fetched",work,new{source,document.ResponseUrl,rawHash=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(document.Raw))),document.ExternalId,document.ProductType});t.Commit();
                },ct);Boundary?.Invoke("metadata-committed");ct.ThrowIfCancellationRequested();
                using(var c=store.Open())RequireOwner(c,work,stamp);
                await RefreshOfficialTagsCore(work,stamp,false,ct);
                var imageInfo=Get(work);
                if(imageInfo.ManualThumbnail){ReadThumbnail(work);}else if(document.ImageUrl!=null)
                {
                    bool cachedImage=false;
                    if(sameImageSource&&imageInfo.Thumbnail!=null)
                    {
                        try{ReadThumbnail(work);cachedImage=true;}catch(Exception e)when(e is IOException or InvalidDataException or UnauthorizedAccessException){}
                    }
                    if(!cachedImage)
                    {
                        var image=await Fetch(Https(document.ImageUrl),5*1024*1024,true,ct);string pending=Path.Combine(store.Root,"cache","work",Store.Id()+".image");Files.RejectLinkAncestors(pending);Directory.CreateDirectory(Path.GetDirectoryName(pending)!);try{await File.WriteAllBytesAsync(pending,image.Bytes,ct);await SaveImage(work,stamp,pending,false,ct);}finally{if(File.Exists(pending))File.Delete(pending);}
                    }
                }
                await Write(c=>{using var t=c.BeginTransaction();RequireOwner(c,work,stamp,t);Store.Exec(c,"UPDATE Job SET state='complete',phase='committed',error=NULL,updatedUtc=$now WHERE kind='metadata' AND target=$target",t,("$target",target),("$now",Store.Now()));t.Commit();},ct);return Get(work);
            }
            catch(Exception e)
            {
                await Write(c=>{using var t=c.BeginTransaction();bool changed=!Owns(c,work,stamp,t);Store.Exec(c,"INSERT OR IGNORE INTO WorkMetadata(workId) VALUES($w);UPDATE WorkMetadata SET error=$e WHERE workId=$w;UPDATE Job SET state=$state,error=$e,updatedUtc=$now WHERE kind='metadata' AND target=$target",t,("$w",work),("$e",e.Message),("$state",changed?"needs-review":e is OperationCanceledException?"cancelled":"failed"),("$target",target),("$now",Store.Now()));Store.Exec(c,"INSERT INTO SourceRecord(id,workId,provider,url,fetchedUtc,raw,error) VALUES($id,$w,$p,$url,$now,'',$e) ON CONFLICT(workId,provider,url) DO UPDATE SET fetchedUtc=excluded.fetchedUtc,error=excluded.error",t,("$id",Store.Id()),("$w",work),("$p",Https(url).Host=="store.steampowered.com"?"steam":"kimochi"),("$url",url),("$now",Store.Now()),("$e",e.Message));t.Commit();});throw;
            }
        }finally{gate.Release();}
    }
    public async Task SetLinks(string work,string article,string official,CancellationToken ct=default)
    {
        if(article.Length>0)Https(article);if(official.Length>0)Https(official);await Write(c=>{using var t=c.BeginTransaction();work=Store.WorkId(c,work,t);Store.Exec(c,"INSERT OR IGNORE INTO WorkMetadata(workId) VALUES($w);UPDATE WorkMetadata SET articleUrl=$article,storeUrl=$store WHERE workId=$w;INSERT OR IGNORE INTO WorkFieldManual VALUES($w,'articleUrl');INSERT OR IGNORE INTO WorkFieldManual VALUES($w,'storeUrl')",t,("$w",work),("$article",article),("$store",official));t.Commit();},ct);
        await RefreshOfficialTags(work,ct);
    }
    public async Task<string> SetThumbnail(string work,string input,CancellationToken ct=default)
    {
        string stamp;using(var c=store.Open()){using var t=c.BeginTransaction(deferred:true);work=Store.WorkId(c,work,t);stamp=AssociationStamp(c,work,t);t.Commit();}var gate=Gate(work);await gate.WaitAsync(ct);try{return await SaveImage(work,stamp,input,true,ct);}finally{gate.Release();}
    }
    async Task<string> SaveImage(string work,string stamp,string input,bool manual,CancellationToken ct)
    {
        using var protection=new Files.ReadProtection([input],ct);if(new FileInfo(input).Length>5*1024*1024)throw new InvalidDataException("画像は5MiB以内で指定してください。");byte[] bytes=await File.ReadAllBytesAsync(input,ct);
        if(bytes.Length>=12&&bytes.AsSpan(0,4).SequenceEqual("RIFF"u8)&&bytes.AsSpan(8,4).SequenceEqual("WEBP"u8)&&store.WorkImageNormalizer is {} normalize)bytes=normalize(bytes);
        if(bytes.Length>5*1024*1024)throw new InvalidDataException("画像は5MiB以内で指定してください。");
        bool png=bytes.Length>24&&bytes.AsSpan(0,8).SequenceEqual(new byte[]{137,80,78,71,13,10,26,10});bool jpg=bytes.Length>4&&bytes[0]==255&&bytes[1]==216&&bytes[2]==255;if(!png&&!jpg)throw new InvalidDataException("PNGまたはJPEG画像を指定してください。");
        WorkImageInfo info;
        if(store.WorkImageDecoder is {} decode)info=decode(bytes);
        else
        {
            string raw=await Files.Run(store.GetSettings().Ffprobe,["-v","error","-protocol_whitelist","file,pipe","-select_streams","v:0","-show_entries","stream=codec_name,width,height","-of","json",input],ct,30);using var json=JsonDocument.Parse(raw);var stream=json.RootElement.GetProperty("streams").EnumerateArray().FirstOrDefault();if(stream.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("画像の構成や解像度を確認できません。");info=new(stream.GetProperty("codec_name").GetString()??"",stream.GetProperty("width").GetInt32(),stream.GetProperty("height").GetInt32());
        }
        if(info.Format is not("png" or "mjpeg")||info.Width<=0||info.Height<=0||(long)info.Width*info.Height>40000000||png&&info.Format!="png"||jpg&&info.Format!="mjpeg")throw new InvalidDataException("画像の構成や解像度を確認できません。");
        string relative="cache/work/"+Store.Id()+(png?".png":".jpg"),output=Path.Combine(store.Root,relative);Files.RejectLinkAncestors(output);Directory.CreateDirectory(Path.GetDirectoryName(output)!);await using(var file=new FileStream(output,FileMode.CreateNew,FileAccess.Write,FileShare.None)){await file.WriteAsync(bytes,ct);file.Flush(true);}string hash=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));Boundary?.Invoke("image-published");using var outputProtection=new Files.ReadProtection([output],ct);if(await Files.Hash(output,ct)!=hash)throw new InvalidDataException("公開画像の内容が一致しません。");
        await Write(c=>{using var t=c.BeginTransaction();RequireOwner(c,work,stamp,t);Store.Exec(c,"INSERT OR IGNORE INTO WorkMetadata(workId) VALUES($w);UPDATE WorkMetadata SET thumbnailPath=$p,thumbnailHash=$hash,thumbnailManual=$manual WHERE workId=$w AND ($manual=1 OR thumbnailManual=0)",t,("$w",work),("$p",relative),("$hash",hash),("$manual",manual));t.Commit();},ct);return output;
    }
    public byte[] ReadThumbnail(string work)
    {
        var info=Get(work);if(info.Thumbnail==null||info.ThumbnailHash==null||!Path.GetRelativePath(store.Root,info.Thumbnail).Replace('\\','/').StartsWith("cache/work/",StringComparison.Ordinal))throw new InvalidDataException("作品画像の検証情報がありません。");using var protection=new Files.ReadProtection([info.Thumbnail],default);if(new FileInfo(info.Thumbnail).Length>5*1024*1024)throw new InvalidDataException("画像が上限を超えています。");byte[] bytes=File.ReadAllBytes(info.Thumbnail);if(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))!=info.ThumbnailHash)throw new InvalidDataException("保存した作品画像の内容が変更されています。");return bytes;
    }
    public async Task Recover(CancellationToken ct=default)=>await Write(c=>Store.Exec(c,"UPDATE Job SET state='interrupted',error='メタデータ取得が中断しました。保存済み情報を保持し、再取得できます。',updatedUtc=$now WHERE kind='metadata' AND state='running'",null,("$now",Store.Now())),ct);
    public async Task<WorkInformation> Retry(string job,CancellationToken ct=default)
    {
        string raw;using(var c=store.Open())raw=Store.Scalar(c,"SELECT manifest FROM Job WHERE id=$id AND kind='metadata'",null,("$id",job)) as string??throw new KeyNotFoundException("メタデータ取得ジョブがありません。");using var json=JsonDocument.Parse(raw);string work=json.RootElement.GetProperty("work").GetString()!;
        if(json.RootElement.TryGetProperty("officialTags",out var official)&&official.ValueKind==JsonValueKind.True){var result=await RefreshOfficialTags(work,ct);if(result.Error!=null)throw new InvalidDataException(result.Error);return Get(work);}
        return json.RootElement.TryGetProperty("cachedSource",out var source)&&source.ValueKind==JsonValueKind.String?await ApplyCachedSource(work,source.GetString()!,ct):await Acquire(work,json.RootElement.GetProperty("url").GetString()!,ct);
    }
}
