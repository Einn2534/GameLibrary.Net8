using System.Text.RegularExpressions;

namespace Library.Core;

public static class GatewayDownloadRules
{
    static bool PublicPage(string url,out Uri uri)
    {
        uri=null!;
        if(string.IsNullOrEmpty(url)||url.Contains('\\')||url.Any(c=>char.IsWhiteSpace(c)||char.IsControl(c)))return false;
        try{uri=DownloadHttp.PublicUrl(url);return uri.IsDefaultPort;}
        catch(ArgumentException){return false;}
    }

    static bool Matches(string value,string pattern)=>Regex.IsMatch(value,pattern,RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1));

    public static bool IsGatewayPage(string url)=>
        PublicPage(url,out var uri)&&uri.Host is "kimochi.info" or "www.kimochi.info"&&
        uri.Query.Length==0&&uri.Fragment.Length==0&&
        Matches(uri.AbsolutePath,@"^/download/[a-zA-Z0-9_-]{1,2048}\.[a-zA-Z0-9_-]{1,2048}\.[a-zA-Z0-9_-]{1,2048}/?$");

    public static bool IsFilePage(string url)
    {
        if(!PublicPage(url,out var uri))return false;
        switch(uri.Host)
        {
            case "workupload.com":
            case "www.workupload.com":
                return BrowserDownloadRules.IsWorkuploadPage(url);
            case "drive.google.com":
                if(Matches(uri.AbsolutePath,@"^/file/d/[a-zA-Z0-9_-]{10,200}(?:/view)?/?$"))return true;
                if(uri.AbsolutePath!="/open")return false;
                var ids=uri.Query.TrimStart('?').Split('&').Where(s=>s.StartsWith("id=",StringComparison.Ordinal)).ToArray();
                return ids.Length==1&&Matches(ids[0],@"^id=[a-zA-Z0-9_-]{10,200}$");
            case "mediafire.com":
            case "www.mediafire.com":
                return Matches(uri.AbsolutePath,@"^/file/[a-zA-Z0-9]+(?:/[^/]+(?:/file)?)?/?$");
            default:
                return false;
        }
    }

    public static bool IsExpectedFilePage(string url,string? expectedProviderHost)
    {
        if(!IsFilePage(url))return false;
        var host=new Uri(url).Host;
        return expectedProviderHost==null||host==expectedProviderHost||host=="www."+expectedProviderHost;
    }

    internal static string? ExpectedProviderHost(string label)
    {
        // Parse the provider button's text, excluding the article/edition heading and material icons.
        string button=label[(label.LastIndexOf('—')+1)..];
        var words=button.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries)
            .Where(w=>w is not ("add_to_drive" or "whatshot" or "cloud_download" or "arrow_forward" or "open_in_new"));
        return string.Join(" ",words).ToLowerInvariant() switch
        {
            "drive" or "google drive"=>"drive.google.com",
            "mediafire"=>"mediafire.com",
            "workupload"=>"workupload.com",
            _=>null
        };
    }
}
