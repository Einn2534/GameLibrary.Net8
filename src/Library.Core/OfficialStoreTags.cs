using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Library.Core;

public record OfficialTagResult(string WorkId,string Url,string Status,string[] Tags,string? Error=null);

public sealed partial class WorkMetadata
{
    static readonly TimeSpan TagRegexTimeout=TimeSpan.FromSeconds(2);
    static MatchCollection Matches(string text,string pattern)=>Regex.Matches(text,pattern,RegexOptions.IgnoreCase|RegexOptions.Singleline,TagRegexTimeout);
    static string Attribute(string html,string name)
    {
        var m=Regex.Match(html,@"(?:^|\s)"+Regex.Escape(name)+@"\s*=\s*(?:""(?<value>[^""]*)""|'(?<value>[^']*)')",RegexOptions.IgnoreCase,TagRegexTimeout);
        return WebUtility.HtmlDecode(m.Groups["value"].Value);
    }
    static bool HasClass(string attributes,string name)=>Attribute(attributes,"class").Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries).Contains(name,StringComparer.OrdinalIgnoreCase);
    static string TagText(string html)=>Regex.Replace(Text(html),@"\s+"," ",RegexOptions.None,TagRegexTimeout).Trim();

    public static string OfficialStoreUrl(string url)
    {
        var uri=Https(url);string path=Uri.UnescapeDataString(uri.AbsolutePath);Match id;
        if(uri.Host=="www.dlsite.com")
        {
            id=Regex.Match(path,@"^/(?<site>[a-z-]+)/work/=/product_id/(?<id>(?:RJ|BJ|VJ)[0-9]+)(?:\.html)?/?$",RegexOptions.IgnoreCase,TagRegexTimeout);
            if(id.Success)return $"https://www.dlsite.com/{id.Groups["site"].Value.ToLowerInvariant()}/work/=/product_id/{id.Groups["id"].Value.ToUpperInvariant()}.html";
        }
        else if(uri.Host=="store.steampowered.com")
        {
            id=Regex.Match(path,@"^/app/([1-9][0-9]*)(?:/|$)",RegexOptions.None,TagRegexTimeout);
            if(id.Success&&int.TryParse(id.Groups[1].Value,out int app))return $"https://store.steampowered.com/app/{app}/";
        }
        else if(uri.Host.EndsWith(".itch.io",StringComparison.OrdinalIgnoreCase)&&uri.Host.Split('.').Length==3)
        {
            id=Regex.Match(path,@"^/([a-z0-9][a-z0-9_-]*)/?$",RegexOptions.IgnoreCase,TagRegexTimeout);
            if(id.Success)return $"https://{uri.Host}/{id.Groups[1].Value}";
        }
        throw new ArgumentException("公式タグはDLsite・Steam・itch.ioの作品ページに対応しています。作品単体のURLを指定してください。");
    }
    static bool SameOfficialProduct(string left,string right)
    {
        var a=new Uri(OfficialStoreUrl(left));var b=new Uri(OfficialStoreUrl(right));
        return a.Host==b.Host&&(a.Host=="www.dlsite.com"?Path.GetFileName(a.AbsolutePath)==Path.GetFileName(b.AbsolutePath):a.AbsolutePath==b.AbsolutePath);
    }

    public static MetadataDocument ParseOfficialTags(string html,string url)
    {
        url=OfficialStoreUrl(url);var uri=new Uri(url);string provider=uri.Host=="www.dlsite.com"?"dlsite":uri.Host=="store.steampowered.com"?"steam":"itch";
        string? canonical=Matches(html,@"<link\b[^>]*>").Cast<Match>().Where(m=>Attribute(m.Value,"rel").Equals("canonical",StringComparison.OrdinalIgnoreCase)).Select(m=>Attribute(m.Value,"href")).FirstOrDefault();
        if(!string.IsNullOrEmpty(canonical)&&!SameOfficialProduct(new Uri(uri,canonical).AbsoluteUri,url))throw new InvalidDataException("公式ストアの作品URLが取得対象と一致しません。");
        if(provider=="dlsite"&&string.IsNullOrEmpty(canonical))throw new InvalidDataException("DLsiteの作品ページを確認できませんでした。");
        if(provider=="dlsite"&&html.Contains("この作品はDLsiteユーザー限定コンテンツです",StringComparison.Ordinal))throw new InvalidDataException("DLsiteへのログインが必要なため、公式タグを取得できませんでした。保存済みタグは保持します。");
        string title=Meta(html,"og:title");if(title.Length==0)title=Matches(html,@"<h1\b[^>]*>(.*?)</h1>").Cast<Match>().Select(m=>TagText(m.Groups[1].Value)).FirstOrDefault()??"";
        var tags=new List<string>();
        void Add(string fragment){string value=TagText(fragment);if(value.Length is >0 and <=100)tags.Add(value);}
        void Links(string fragment){foreach(Match link in Matches(fragment,@"<a\b[^>]*>(.*?)</a>"))Add(link.Groups[1].Value);}
        if(provider=="dlsite")
        {
            // Read only the product's labelled rows, excluding site navigation, reviews and recommendations.
            foreach(Match row in Matches(html,@"<(?:dt|th)\b[^>]*>(?<key>.*?)</(?:dt|th)>\s*<(?:dd|td)\b[^>]*>(?<value>.*?)</(?:dd|td)>"))
            {
                string key=TagText(row.Groups["key"].Value),value=row.Groups["value"].Value;
                if(key is "ジャンル" or "Genre" or "ジャンル・タグ" or "タグ")Links(value);
                if(key is "作品形式" or "Work Format")
                {
                    Links(value);
                    foreach(Match label in Matches(value,@"<span\b(?<attributes>[^>]*)>(?<value>.*?)</span>"))
                        if(HasClass(label.Groups["attributes"].Value,"label_general")||HasClass(label.Groups["attributes"].Value,"icon_work"))Add(label.Groups["value"].Value);
                }
            }
        }
        else if(provider=="itch")
        {
            foreach(Match row in Matches(html,@"<tr\b[^>]*>\s*<td\b[^>]*>(?<key>.*?)</td>\s*<td\b[^>]*>(?<value>.*?)</td>\s*</tr>"))
                if(TagText(row.Groups["key"].Value) is "Genre" or "Tags")Links(row.Groups["value"].Value);
        }
        else
        {
            foreach(Match link in Matches(html,@"<a\b(?<attributes>[^>]*)>(?<value>.*?)</a>"))
            {
                string attributes=link.Groups["attributes"].Value,href=Attribute(attributes,"href");
                if(HasClass(attributes,"app_tag")||HasClass(attributes,"game_area_details_specs_ctn"))Add(link.Groups["value"].Value);
                else if(Uri.TryCreate(uri,href,out var target)&&target.Host==uri.Host&&target.AbsolutePath.StartsWith("/genre/",StringComparison.Ordinal))Add(link.Groups["value"].Value);
            }
        }
        string[] names=tags.DistinctBy(Catalog.NormalizeTag).Take(100).ToArray();
        if(title.Length==0||names.Length==0)throw new InvalidDataException("公式ストアのジャンル・属性タグを確認できませんでした。保存済みタグは保持します。");
        return new("official-tags:"+provider,url,TagText(title),"","",url,null,names,null,null,url,html);
    }

    public async Task<MetadataDocument> ReadOfficialTags(string url,CancellationToken ct=default)
    {
        string expected=OfficialStoreUrl(url);var uri=new Uri(expected);string language=store.GetSettings().Language=="en"?"english":"japanese";
        if(uri.Host=="store.steampowered.com")uri=new Uri(expected+"?l="+language+"&cc=jp");
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);deadline.CancelAfter(TimeSpan.FromSeconds(30));
        using var handler=new HttpClientHandler{AllowAutoRedirect=false,UseCookies=false,AutomaticDecompression=DecompressionMethods.All};using var client=new HttpClient(handler);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("GameLibraryNext/0.1");client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("ja,en;q=0.8");
        client.DefaultRequestHeaders.Add("Cookie","adultchecked=1; age_check_done=1; birthtime=0; lastagecheckage=1-January-1990; wants_mature_content=1");
        for(int redirects=0;redirects<6;redirects++)
        {
            if(uri.Host=="store.steampowered.com"&&(uri.AbsolutePath.StartsWith("/login/",StringComparison.Ordinal)||uri.AbsolutePath.StartsWith("/agecheck/",StringComparison.Ordinal)))throw new InvalidDataException("Steamへのログイン・年齢確認が必要なため、公式タグを取得できませんでした。保存済みタグは保持します。");
            if(!SameOfficialProduct(uri.AbsoluteUri,expected))throw new InvalidDataException("公式ストアの別作品・対応外ページへの遷移は保留します。");
            using var response=await client.GetAsync(uri,HttpCompletionOption.ResponseHeadersRead,deadline.Token);
            if((int)response.StatusCode is >=300 and <400){var next=response.Headers.Location??throw new InvalidDataException("転送先がありません。");uri=next.IsAbsoluteUri?next:new Uri(uri,next);continue;}
            response.EnsureSuccessStatusCode();const int limit=8*1024*1024;if(response.Content.Headers.ContentLength>limit)throw new InvalidDataException("公式ストアのデータが上限を超えています。");
            await using var input=await response.Content.ReadAsStreamAsync(deadline.Token);using var output=new MemoryStream();byte[] buffer=new byte[65536];int read;
            while((read=await input.ReadAsync(buffer,deadline.Token))!=0){if(output.Length+read>limit)throw new InvalidDataException("公式ストアのデータが上限を超えています。");output.Write(buffer,0,read);}
            return ParseOfficialTags(Encoding.UTF8.GetString(output.ToArray()),expected) with{ResponseUrl=uri.AbsoluteUri};
        }
        throw new InvalidDataException("公式ストアの転送回数が上限を超えています。");
    }

    public async Task<OfficialTagResult> RefreshOfficialTags(string work,CancellationToken ct=default)
    {
        string stamp;using(var c=store.Open()){using var t=c.BeginTransaction(deferred:true);work=Store.WorkId(c,work,t);stamp=AssociationStamp(c,work,t);t.Commit();}
        var gate=Gate(work);await gate.WaitAsync(ct);try{return await RefreshOfficialTagsCore(work,stamp,true,ct);}finally{gate.Release();}
    }

    async Task<OfficialTagResult> RefreshOfficialTagsCore(string work,string stamp,bool force,CancellationToken ct)
    {
        string original=Get(work).StoreUrl;if(original.Length==0)return new(work,"","missing-link",[]);
        string url=original;string provider="official-tags",target="";
        try{url=OfficialStoreUrl(original);}catch(ArgumentException error){return new(work,original,"unsupported-link",[],error.Message);}
        try
        {
            string host=new Uri(url).Host;
            provider="official-tags:"+(host=="www.dlsite.com"?"dlsite":host=="store.steampowered.com"?"steam":"itch");target=work+"|official-tags:"+url;
            if(!force)
            {
                using var c=store.Open();var cached=Store.Read(c,"SELECT raw,fetchedUtc FROM SourceRecord WHERE workId=$w AND provider=$p AND url=$url AND error IS NULL",r=>(Raw:r.GetString(0),Fetched:r.GetString(1)),null,("$w",work),("$p",provider),("$url",url)).SingleOrDefault();
                if(cached.Raw!=null&&DateTimeOffset.TryParse(cached.Fetched,out var at)&&DateTimeOffset.UtcNow-at<TimeSpan.FromDays(7))
                {
                    var saved=JsonSerializer.Deserialize<MetadataDocument>(cached.Raw);
                    if(saved?.Tags.Length>0)
                    {
                        using var t=c.BeginTransaction();RequireOfficialOwner(c,t,work,stamp,original);SetOfficialTags(c,t,work,url,saved.Tags);t.Commit();
                        return new(work,url,"cached",saved.Tags);
                    }
                }
            }
            await Write(c=>{using var t=c.BeginTransaction();RequireOfficialOwner(c,t,work,stamp,original);Store.Exec(c,"INSERT INTO Job(id,kind,target,state,phase,manifest,updatedUtc) VALUES($id,'metadata',$target,'running','official-tags-fetching',$json,$now) ON CONFLICT(kind,target) DO UPDATE SET state='running',phase='official-tags-fetching',manifest=excluded.manifest,error=NULL,updatedUtc=excluded.updatedUtc",t,("$id",Store.Id()),("$target",target),("$json",JsonSerializer.Serialize(new{work,url,officialTags=true})),("$now",Store.Now()));t.Commit();},ct);
            var document=await (store.OfficialTagReader?.Invoke(url,ct)??ReadOfficialTags(url,ct));ct.ThrowIfCancellationRequested();
            if(document.Provider!=provider||document.Url!=url||document.Tags.Length is <1 or >100||document.Tags.Any(n=>string.IsNullOrWhiteSpace(n)||n.Length>100))throw new InvalidDataException("公式ストアのタグと取得元を確認できません。");
            Boundary?.Invoke("official-tags-fetched");
            await Write(c=>
            {
                using var t=c.BeginTransaction();RequireOfficialOwner(c,t,work,stamp,original);string now=Store.Now();
                Store.Exec(c,"INSERT INTO SourceRecord(id,workId,provider,url,fetchedUtc,raw,summary) VALUES($id,$w,$p,$url,$now,$raw,$summary) ON CONFLICT(workId,provider,url) DO UPDATE SET fetchedUtc=excluded.fetchedUtc,raw=excluded.raw,summary=excluded.summary,error=NULL",t,("$id",Store.Id()),("$w",work),("$p",provider),("$url",url),("$now",now),("$raw",JsonSerializer.Serialize(document)),("$summary",JsonSerializer.Serialize(document with{Raw=""})));
                SetOfficialTags(c,t,work,url,document.Tags);
                Store.Exec(c,"UPDATE Job SET state='complete',phase='committed',error=NULL,updatedUtc=$now WHERE kind='metadata' AND target=$target",t,("$target",target),("$now",now));
                Tags.Audit(c,t,"official-store-tags-applied",work,new{url,document.Tags});t.Commit();
            },ct);
            return new(work,url,"complete",document.Tags);
        }
        catch(Exception error)
        {
            // Optional enrichment cannot block archive registration or erase the last successful tag set.
            await Write(c=>
            {
                using var t=c.BeginTransaction();bool owner=Owns(c,work,stamp,t)&&(Store.Scalar(c,"SELECT storeUrl FROM WorkMetadata WHERE workId=$w",t,("$w",work)) as string)==original;
                if(owner)Store.Exec(c,"INSERT INTO SourceRecord(id,workId,provider,url,fetchedUtc,raw,error) VALUES($id,$w,$p,$url,$now,'',$e) ON CONFLICT(workId,provider,url) DO UPDATE SET error=excluded.error",t,("$id",Store.Id()),("$w",work),("$p",provider),("$url",url),("$now",Store.Now()),("$e",error.Message));
                Store.Exec(c,"UPDATE Job SET state=$state,error=$e,updatedUtc=$now WHERE kind='metadata' AND target=$target",t,("$target",target),("$state",!owner?"needs-review":error is OperationCanceledException&&ct.IsCancellationRequested?"cancelled":"failed"),("$e",error.Message),("$now",Store.Now()));t.Commit();
            });
            if(error is OperationCanceledException&&ct.IsCancellationRequested)throw;
            using(var c=store.Open())RequireOwner(c,work,stamp);
            return new(work,url,"failed",[],error.Message);
        }
    }
    static void RequireOfficialOwner(Microsoft.Data.Sqlite.SqliteConnection c,Microsoft.Data.Sqlite.SqliteTransaction t,string work,string stamp,string url)
    {
        RequireOwner(c,work,stamp,t);
        if((Store.Scalar(c,"SELECT storeUrl FROM WorkMetadata WHERE workId=$w",t,("$w",work)) as string)!=url)throw new InvalidOperationException("取得中に公式ストアのリンクが変更されたため、タグを適用しませんでした。");
    }
    static void SetOfficialTags(Microsoft.Data.Sqlite.SqliteConnection c,Microsoft.Data.Sqlite.SqliteTransaction t,string work,string url,string[] tags)
    {
        Store.Exec(c,"DELETE FROM TagAssignment WHERE targetType='work' AND targetId=$w AND origin='source' AND source LIKE 'official-store:%'",t,("$w",work));
        Tags.SetAutomatic(c,t,"work",work,"official-store:"+url,tags);
    }
}
