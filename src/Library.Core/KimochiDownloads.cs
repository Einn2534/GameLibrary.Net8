using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Library.Core;

public record ArticleDiscovery(string Url,DateOnly? Date,string Title);
public record DiscoveryPage(string Url,string ResponseUrl,ArticleDiscovery[] Articles,string? Next,string Raw,string Scope="article-elements",bool NewestFirst=false);
public record ArticleDownloadLink(string Channel,string Platform,string Url,string Label);
public record DownloadArticle(MetadataDocument Metadata,ArticleDownloadLink[] Links);
public abstract class DownloadVerificationRequiredException(string pageUrl,string message):IOException(message)
{
    public string PageUrl {get;}=pageUrl;
}
public sealed class HumanVerificationRequiredException(string pageUrl):DownloadVerificationRequiredException(pageUrl,"Workuploadの人間確認ページが返されました。ブラウザーでの確認が必要です。");
public sealed class GatewayVerificationRequiredException(string pageUrl):DownloadVerificationRequiredException(pageUrl,GatewayVerificationRequiredException.ConfirmationMessage)
{
    internal const string ConfirmationMessage="記事の配布ページで確認操作が必要です。項目を選び「このリンクで取得を再開」を押してください。";
}

public sealed class KimochiDownloads(Store store)
{
    static readonly TimeSpan RegexTime=TimeSpan.FromSeconds(1);
    static string Text(string html)=>WebUtility.HtmlDecode(Regex.Replace(html,"<[^>]+>"," ",RegexOptions.Singleline,RegexTime)).Trim();
    static Dictionary<string,string> Attributes(string html)
    {
        var values=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);foreach(Match a in Regex.Matches(html,"([a-zA-Z_:][-a-zA-Z0-9_:]*)\\s*=\\s*(?:\"([^\"]*)\"|'([^']*)')",RegexOptions.None,RegexTime))values[a.Groups[1].Value]=WebUtility.HtmlDecode(a.Groups[2].Success?a.Groups[2].Value:a.Groups[3].Value);return values;
    }
    public static Uri Source(string url){var uri=DownloadHttp.PublicUrl(url);if(uri.Host is not ("kimochi.info" or "www.kimochi.info"))throw new ArgumentException("kimochi.infoの一覧・記事URLを指定してください。");return uri;}
    internal static async Task<string> Html(HttpResponseMessage response,CancellationToken ct)
    {
        const int limit=8*1024*1024;response.EnsureSuccessStatusCode();if(response.Content.Headers.ContentLength>limit)throw new InvalidDataException("記事の取得容量が上限を超えています。");using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);deadline.CancelAfter(TimeSpan.FromSeconds(30));await using var input=await response.Content.ReadAsStreamAsync(deadline.Token);using var output=new MemoryStream();byte[] bytes=new byte[65536];int n;while((n=await input.ReadAsync(bytes,deadline.Token))>0){if(output.Length+n>limit)throw new InvalidDataException("記事の取得容量が上限を超えています。");output.Write(bytes,0,n);}return Encoding.UTF8.GetString(output.ToArray());
    }
    public async Task<DiscoveryPage> ReadIndex(string url="https://kimochi.info/browse/",CancellationToken ct=default)
    {
        var requested=Source(url);var uri=requested;
        if(uri.Query.Length==0&&uri.AbsolutePath=="/")uri=new Uri(uri,"/browse/");
        else if(uri.Query.Length==0&&Regex.IsMatch(uri.AbsolutePath,@"^/page/[0-9]+/?$",RegexOptions.None,RegexTime))uri=new Uri(uri,"/browse"+uri.AbsolutePath);
        using var http=new DownloadHttp();using var response=await http.Get(uri,null,null,ct);string html=await Html(response,ct);Source(response.RequestMessage!.RequestUri!.AbsoluteUri);return ParseIndex(html,response.RequestMessage.RequestUri.AbsoluteUri) with{Url=requested.AbsoluteUri};
    }
    public static DiscoveryPage ParseIndex(string html,string url)
    {
        var uri=Source(url);var articles=new List<ArticleDiscovery>();string scope="article-elements",body=html;var newest=Regex.Match(html,"<section\\b[^>]*id=[\"']section-newest[\"'][^>]*>(?<body>.*?)</section>",RegexOptions.IgnoreCase|RegexOptions.Singleline,RegexTime);if(newest.Success){body=newest.Groups["body"].Value;scope="section-newest";}
        foreach(Match article in Regex.Matches(body,@"<article\b[^>]*>.*?</article>",RegexOptions.IgnoreCase|RegexOptions.Singleline,RegexTime))
        {
            var link=Regex.Match(article.Value,@"<a\b(?<attrs>[^>]*)>",RegexOptions.IgnoreCase,RegexTime);if(!link.Success)continue;var attributes=Attributes(link.Groups["attrs"].Value);if(!attributes.TryGetValue("href",out string? href)||!Uri.TryCreate(uri,href,out var target)||target.Host!=uri.Host||target.AbsolutePath.StartsWith("/browse",StringComparison.Ordinal)||target.AbsolutePath.StartsWith("/page/",StringComparison.Ordinal))continue;
            DateOnly? date=null;var d=Regex.Match(article.Value,@"\b(?:Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Oct|Nov|Dec)[a-z]*\s+[0-9]{1,2},\s+[0-9]{4}\b",RegexOptions.IgnoreCase,RegexTime);if(d.Success&&DateOnly.TryParse(d.Value,CultureInfo.GetCultureInfo("en-US"),DateTimeStyles.None,out var parsed))date=parsed;
            articles.Add(new(target.AbsoluteUri,date,attributes.GetValueOrDefault("aria-label")??""));
        }
        string? next=null;var navigation=Regex.Match(html,"<nav\\b[^>]*aria-label=[\"']Posts navigation[\"'][^>]*>(?<body>.*?)</nav>",RegexOptions.IgnoreCase|RegexOptions.Singleline,RegexTime);
        if(navigation.Success)
        {
            var candidates=new List<string>();foreach(Match link in Regex.Matches(navigation.Groups["body"].Value,@"<a\b(?<attrs>[^>]*)>(?<label>.*?)</a>",RegexOptions.IgnoreCase|RegexOptions.Singleline,RegexTime)){var a=Attributes(link.Groups["attrs"].Value);if(!(Text(link.Groups["label"].Value).Contains("chevron_right",StringComparison.Ordinal)||a.GetValueOrDefault("rel")?.Split(' ').Contains("next")==true||a.GetValueOrDefault("class")?.Split(' ').Contains("next")==true))continue;if(a.TryGetValue("href",out var href)&&Uri.TryCreate(uri,href,out var target))candidates.Add(Source(target.AbsoluteUri).AbsoluteUri);}var unique=candidates.Distinct().ToArray();if(unique.Length>1)throw new InvalidDataException("記事一覧の次ページが複数あります。");next=unique.SingleOrDefault();scope="posts-navigation";
        }
        else foreach(Match link in Regex.Matches(html,@"<(?:link|a)\b(?<attrs>[^>]*)>",RegexOptions.IgnoreCase,RegexTime)){var a=Attributes(link.Groups["attrs"].Value);if(a.GetValueOrDefault("rel")?.Split(' ').Contains("next")==true&&a.TryGetValue("href",out var href)&&Uri.TryCreate(uri,href,out var target)){next=Source(target.AbsoluteUri).AbsoluteUri;break;}}
        bool newestFirst=false;var sort=Regex.Match(html,"<select\\b[^>]*name=[\"']orderby[\"'][^>]*>(?<body>.*?)</select>",RegexOptions.IgnoreCase|RegexOptions.Singleline,RegexTime);if(sort.Success)foreach(Match option in Regex.Matches(sort.Groups["body"].Value,@"<option\b(?<attrs>[^>]*)>",RegexOptions.IgnoreCase,RegexTime)){var attributes=Attributes(option.Groups["attrs"].Value);if(attributes.GetValueOrDefault("value")=="newest"&&Regex.IsMatch(option.Groups["attrs"].Value,@"\bselected(?:\s|=|$)",RegexOptions.IgnoreCase,RegexTime))newestFirst=true;}
        if(articles.Count==0)throw new InvalidDataException("一覧の記事構成を確認できませんでした。空の収集成功として扱いません。");return new(url,url,articles.DistinctBy(a=>a.Url).ToArray(),next,html,scope,newestFirst);
    }
    public async Task<DownloadArticle> ReadArticle(string url,CancellationToken ct=default)
    {
        Source(url);var document=await new WorkMetadata(store).ReadSource(url,ct);return new(document,ParseLinks(document.Raw,document.Url));
    }
    public static ArticleDownloadLink[] ParseLinks(string html,string url)
    {
        var uri=Source(url);var section=Regex.Match(html,"<section\\b[^>]*id=[\"']downloads[\"'][^>]*>(?<body>.*?)(?:</section>|<section\\b)",RegexOptions.IgnoreCase|RegexOptions.Singleline,RegexTime);string body=section.Success?section.Groups["body"].Value:html;var links=new List<ArticleDownloadLink>();
        foreach(Match link in Regex.Matches(body,@"<a\b(?<attrs>[^>]*)>(?<label>.*?)</a>",RegexOptions.IgnoreCase|RegexOptions.Singleline,RegexTime))
        {
            var a=Attributes(link.Groups["attrs"].Value);if(!a.TryGetValue("href",out var href)||!Uri.TryCreate(uri,href,out var target)||target.Scheme!="https")continue;string label=Text(link.Groups["label"].Value);if(!target.AbsolutePath.Contains("/download/",StringComparison.Ordinal)&&target.Host is not ("drive.google.com" or "workupload.com" or "www.workupload.com" or "mediafire.com" or "www.mediafire.com" or "gofile.io"))continue;
            string channel=label.Contains("Drive",StringComparison.OrdinalIgnoreCase)||target.Host=="drive.google.com"?"primary":"mirror",platform="unspecified";
            string context=label+" "+a.GetValueOrDefault("aria-label");var headings=Regex.Matches(body[..link.Index],@"<h[234]\b[^>]*>(?<name>.*?)</h[234]>|<span\b[^>]*>\s*folder_zip\s*</span>\s*<span\b[^>]*>(?<name>[^<]{1,120})</span>",RegexOptions.IgnoreCase|RegexOptions.Singleline,RegexTime);string group=headings.Count>0?Text(headings[^1].Groups["name"].Value):"";context+=" "+group;
            foreach(string name in new[]{"Windows","Android","Linux","Mac"})if(context.Contains(name,StringComparison.OrdinalIgnoreCase)){platform=name.ToLowerInvariant();break;}
            if(platform=="unspecified"&&Regex.IsMatch(context,@"(?<![\p{L}\p{N}])PC(?![\p{L}\p{N}])",RegexOptions.IgnoreCase,RegexTime))platform="pc";
            label=Regex.Replace((group.Length>0?group+" — ":"")+label,@"\s+"," ",RegexOptions.None,RegexTime).Trim();
            links.Add(new(channel,platform,target.AbsoluteUri,label.Length>200?label[..200]:label));
        }
        if(links.Count==0)throw new InvalidDataException("記事のダウンロードリンクを確認できませんでした。");return links.DistinctBy(l=>(l.Channel,l.Platform,l.Url)).ToArray();
    }
    internal static ArticleDownloadLink[] PreferredLinks(ArticleDownloadLink[] links,string channel)
    {
        // Choose the desktop platform across both channels before applying language preference.
        var pc=links.Where(l=>l.Platform.Equals("pc",StringComparison.OrdinalIgnoreCase)||l.Platform.Equals("windows",StringComparison.OrdinalIgnoreCase)).ToArray();
        var platform=pc.Length>0?pc:links;
        // Keep both channels in Japanese when that desktop edition offers Japanese.
        var japanese=platform.Where(l=>Regex.IsMatch(l.Label,@"(?<![\p{L}\p{N}])(?:JP|JPN|JA|Japanese)(?![\p{L}\p{N}])|日本語|日文|日語",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant,RegexTime)).ToArray();
        var candidates=(japanese.Length>0?japanese:platform).Where(l=>l.Channel==channel).DistinctBy(l=>l.Url,StringComparer.Ordinal).ToArray();
        if(candidates.Length<=1)return candidates;
        if(channel!="mirror")return [];
        // Only alternate hosts of the same explicitly named edition are interchangeable.
        // Keep platform/version choices (and ungrouped links) for the user to decide.
        var groups=candidates.Select(l=>
        {
            int separator=l.Label.IndexOf(" — ",StringComparison.Ordinal);if(separator<=0)return null;
            string extra=Regex.Replace(l.Label[(separator+3)..],@"\b(?:cloud_download|whatshot|arrow_forward|add_to_drive|Workupload|MediaFire|GoFile|Google\s+Drive)\b","",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant,RegexTime).Trim();
            return l.Platform+"|"+l.Label[..separator].Trim()+"|"+extra;
        }).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        string Host(ArticleDownloadLink link)=>new[]{"Workupload","MediaFire","GoFile"}.FirstOrDefault(h=>link.Label.Contains(h,StringComparison.OrdinalIgnoreCase))??new Uri(link.Url).Host;
        return groups.Length==1&&groups[0]!=null&&candidates.Select(Host).Distinct(StringComparer.OrdinalIgnoreCase).Count()==candidates.Length?candidates:[];
    }
    internal static string? PreferredUrl(ArticleDownloadLink[] links,string channel)=>PreferredLinks(links,channel).FirstOrDefault()?.Url;
    internal static void CheckHostPage(Uri current,string html)
    {
        if(GatewayDownloadRules.IsGatewayPage(current.AbsoluteUri))
        {
            const RegexOptions options=RegexOptions.IgnoreCase|RegexOptions.Singleline;
            var markup=Regex.Replace(html,@"<!--.*?-->|<(script|style|template)\b[^>]*>.*?</\1\s*>","",options,RegexTime);
            foreach(Match form in Regex.Matches(markup,@"<form\b(?<attrs>[^>]*)>(?<body>.*?)</form\s*>",options,RegexTime))
            {
                var attrs=Attributes(form.Groups["attrs"].Value);
                if(attrs.GetValueOrDefault("id")!="downloadForm"||
                    !string.Equals(attrs.GetValueOrDefault("method"),"post",StringComparison.OrdinalIgnoreCase)||
                    !Uri.TryCreate(current,attrs.GetValueOrDefault("action"),out var action)||
                    action.Scheme!="https"||!action.IsDefaultPort||action.Host!=current.Host||action.UserInfo.Length!=0||
                    action.AbsolutePath is not ("/download/file/" or "/download/file")||action.Query.Length!=0||action.Fragment.Length!=0)continue;
                foreach(Match button in Regex.Matches(form.Groups["body"].Value,@"<button\b(?<attrs>[^>]*)>",options,RegexTime))
                {
                    var submit=Attributes(button.Groups["attrs"].Value);
                    if(submit.GetValueOrDefault("id")=="downloadBtn"&&string.Equals(submit.GetValueOrDefault("type"),"submit",StringComparison.OrdinalIgnoreCase))
                        throw new GatewayVerificationRequiredException(current.AbsoluteUri);
                }
            }
        }
        if(current.Host is "workupload.com" or "www.workupload.com"&&Regex.IsMatch(html,@"<title\b[^>]*>\s*workupload\s*-\s*Are you a human\?\s*</title>",RegexOptions.IgnoreCase,RegexTime))
            throw new HumanVerificationRequiredException(current.AbsoluteUri);
    }
    public Task<string> Resolve(string url,CancellationToken ct=default)=>Resolve(url,false,ct);
    public async Task<string> Resolve(string url,bool useBrowserForWorkupload,CancellationToken ct=default)
    {
        var uri=DownloadHttp.PublicUrl(url);using var http=new DownloadHttp();var seen=new HashSet<string>(StringComparer.Ordinal);
        for(int step=0;step<6;step++)
        {
            ct.ThrowIfCancellationRequested();
            // Workupload's automatic JavaScript check and download share a browser session.
            // Route the file page before an HTTP-only probe mislabels it as a manual challenge.
            if(useBrowserForWorkupload&&BrowserDownloadRules.IsWorkuploadPage(uri.AbsoluteUri))return uri.AbsoluteUri;
            if(!seen.Add(uri.AbsoluteUri))throw new InvalidDataException("中間リンクが循環しています。");if(uri.Host=="drive.google.com"){_ = DownloadHttp.FileRequest(uri.AbsoluteUri);return uri.AbsoluteUri;}
            using var response=await http.Get(uri,null,null,ct,inspectKimochiRouting:true);
            var routing=DownloadHttp.KimochiRoutingHeader(response);if(routing!=null){uri=routing;continue;}
            response.EnsureSuccessStatusCode();
            string type=response.Content.Headers.ContentType?.MediaType??"";if(type.Length>0&&!type.Contains("html",StringComparison.OrdinalIgnoreCase)&&!type.StartsWith("text/",StringComparison.OrdinalIgnoreCase))return response.RequestMessage!.RequestUri!.AbsoluteUri;
            string html=await Html(response,ct);var current=response.RequestMessage!.RequestUri!;
            if(useBrowserForWorkupload&&BrowserDownloadRules.IsWorkuploadPage(current.AbsoluteUri))return current.AbsoluteUri;
            CheckHostPage(current,html);var choices=new List<Uri>();
            foreach(Match link in Regex.Matches(html,@"<a\b(?<attrs>[^>]*)>(?<label>.*?)</a>",RegexOptions.IgnoreCase|RegexOptions.Singleline,RegexTime))
            {
                var a=Attributes(link.Groups["attrs"].Value);if(!a.TryGetValue("href",out var href)||!Uri.TryCreate(current,href,out var target)||target.Scheme!="https")continue;string label=Text(link.Groups["label"].Value);
                if(a.GetValueOrDefault("id") is "downloadButton" or "downloadBtn"||label.Contains("Download File",StringComparison.OrdinalIgnoreCase)||label.Contains("Getlink",StringComparison.OrdinalIgnoreCase)||label.Contains("direct download",StringComparison.OrdinalIgnoreCase))choices.Add(target);
            }
            var distinct=choices.DistinctBy(u=>u.AbsoluteUri).ToArray();if(distinct.Length!=1)throw new InvalidDataException(distinct.Length==0?"取得先リンクを確認できません。取得制限・対応外のホスト・ページ変更を確認してください。":"取得先が複数あります。候補を確認してリンクを指定してください。");uri=DownloadHttp.PublicUrl(distinct[0].AbsoluteUri);
        }
        throw new InvalidDataException("中間リンクの解析回数が上限を超えています。");
    }
}
