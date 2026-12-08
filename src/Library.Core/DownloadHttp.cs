using System.Net;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace Library.Core;

// One anonymous HTTP session per transfer. No browser credentials or cookies are imported.
internal sealed partial class DownloadHttp:IDisposable
{
    readonly HttpClient client=new(new HttpClientHandler{AllowAutoRedirect=false,AutomaticDecompression=DecompressionMethods.None,CookieContainer=new CookieContainer()}){Timeout=Timeout.InfiniteTimeSpan};
    public DownloadHttp(){client.DefaultRequestHeaders.UserAgent.ParseAdd("GameLibraryNext/0.1");client.DefaultRequestHeaders.AcceptEncoding.ParseAdd("identity");}
    public static Uri PublicUrl(string url)
    {
        if(!Uri.TryCreate(url,UriKind.Absolute,out var uri)||uri.Scheme!="https"||uri.UserInfo.Length>0||uri.IsLoopback||Uri.CheckHostName(uri.Host)!=UriHostNameType.Dns)throw new ArgumentException("公開HTTPSの取得元を指定してください。");return uri;
    }
    public static Uri FileRequest(string url)
    {
        var uri=PublicUrl(url);if(uri.Host!="drive.google.com")return uri;
        var match=Regex.Match(uri.AbsolutePath,@"^/file/d/([a-zA-Z0-9_-]+)(?:/|$)",RegexOptions.None,TimeSpan.FromSeconds(1));
        string? id=match.Success?match.Groups[1].Value:null;
        if(id==null)foreach(string field in uri.Query.TrimStart('?').Split('&')){string[] pair=field.Split('=',2);if(pair.Length==2&&pair[0]=="id")id=Uri.UnescapeDataString(pair[1]);}
        if(id==null||!Regex.IsMatch(id,@"^[a-zA-Z0-9_-]{10,200}$",RegexOptions.None,TimeSpan.FromSeconds(1)))throw new ArgumentException("Google Driveの公開ファイルURLを指定してください。");
        return new Uri("https://drive.google.com/uc?export=download&id="+Uri.EscapeDataString(id));
    }
    internal static bool HasKimochiRoutingHeader(HttpResponseMessage response)
    {
        var source=response.RequestMessage?.RequestUri;
        return source?.Scheme=="https"&&source.Host is "kimochi.info" or "www.kimochi.info"&&source.AbsolutePath.TrimEnd('/')=="/download/file"&&response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Found&&response.Headers.Contains("x-download-url");
    }
    internal static Uri? KimochiRoutingHeader(HttpResponseMessage response)
    {
        if(!HasKimochiRoutingHeader(response))return null;
        var values=response.Headers.GetValues("x-download-url").ToArray();
        if(values.Length!=1||string.IsNullOrWhiteSpace(values[0])||values[0].Length>8192)throw new InvalidDataException("取得先の転送URLが一意ではありません。");
        string target=WebUtility.HtmlDecode(values[0]);
        if(target.Any(ch=>char.IsWhiteSpace(ch)||char.IsControl(ch))||Regex.Matches(target,@"https?://",RegexOptions.IgnoreCase,TimeSpan.FromSeconds(1)).Count!=1)throw new InvalidDataException("取得先の転送URLが一意ではありません。");
        return PublicUrl(target);
    }
    public async Task<HttpResponseMessage> Get(Uri uri,long? offset,string? etag,CancellationToken ct,bool inspectKimochiRouting=false)
    {
        for(int i=0;i<8;i++)
        {
            uri=PublicUrl(uri.AbsoluteUri);using var request=new HttpRequestMessage(HttpMethod.Get,uri);
            if(offset>0&&etag!=null){request.Headers.Range=new RangeHeaderValue(offset,null);request.Headers.IfRange=new RangeConditionHeaderValue(EntityTagHeaderValue.Parse(etag));}
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);deadline.CancelAfter(TimeSpan.FromSeconds(30));var response=await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,deadline.Token);
            if((int)response.StatusCode is >=300 and <400){var next=response.Headers.Location;if(next==null){if(inspectKimochiRouting&&HasKimochiRoutingHeader(response))return response;response.Dispose();throw new InvalidDataException("取得先の転送URLがありません。");}uri=next.IsAbsoluteUri?next:new Uri(uri,next);response.Dispose();continue;}
            return response;
        }
        throw new InvalidDataException("取得先の転送回数が上限を超えています。");
    }
    public void Dispose()=>client.Dispose();
}
