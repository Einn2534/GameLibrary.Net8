using System.Net;
using System.Text.RegularExpressions;

namespace Library.Core;

internal sealed partial class DownloadHttp
{
    const string HtmlInsteadOfFile="ファイルの代わりにHTMLが返されました。公開設定、取得制限、確認ページを確認してください。";
    static readonly TimeSpan ConfirmationRegexTime=TimeSpan.FromSeconds(1);

    // A Drive size warning is an ordinary GET confirmation, not an authentication
    // or CAPTCHA flow. Only submit its known fields for the originally requested ID.
    internal static Uri? GoogleDriveConfirmation(Uri requested,Uri response,string html)
    {
        static bool DownloadPage(Uri u)=>u.Scheme=="https"&&u.UserInfo.Length==0&&u.IsDefaultPort&&
            (u.Host=="drive.google.com"&&u.AbsolutePath=="/uc"||u.Host=="drive.usercontent.google.com"&&u.AbsolutePath=="/download");
        static string? QueryId(Uri u)
        {
            var ids=u.Query.TrimStart('?').Split('&').Select(s=>s.Split('=',2)).Where(p=>p.Length==2&&p[0]=="id").Select(p=>Uri.UnescapeDataString(p[1])).ToArray();
            return ids.Length==1?ids[0]:null;
        }
        static Dictionary<string,string>? Attributes(string text)
        {
            var result=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            foreach(Match m in Regex.Matches(text,"([a-zA-Z_:][-a-zA-Z0-9_:]*)\\s*=\\s*(?:\"([^\"]*)\"|'([^']*)')",RegexOptions.None,ConfirmationRegexTime))
                if(!result.TryAdd(m.Groups[1].Value,WebUtility.HtmlDecode(m.Groups[2].Success?m.Groups[2].Value:m.Groups[3].Value)))return null;
            return result;
        }
        if(!DownloadPage(requested)||!DownloadPage(response))return null;
        string? id=QueryId(requested);if(id==null||QueryId(response)!=id)return null;
        var forms=Regex.Matches(html,@"<form\b(?<attrs>[^>]*)>(?<body>.*?)</form>",RegexOptions.IgnoreCase|RegexOptions.Singleline,ConfirmationRegexTime);
        if(forms.Count!=1)return null;
        var form=Attributes(forms[0].Groups["attrs"].Value);
        if(form==null||form.GetValueOrDefault("id")!="download-form"||!string.Equals(form.GetValueOrDefault("method"),"get",StringComparison.OrdinalIgnoreCase)||
            !Uri.TryCreate(response,form.GetValueOrDefault("action"),out var action)||!DownloadPage(action)||action.Query.Length!=0||action.Fragment.Length!=0)return null;
        var fields=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(Match input in Regex.Matches(forms[0].Groups["body"].Value,@"<input\b(?<attrs>[^>]*)>",RegexOptions.IgnoreCase,ConfirmationRegexTime))
        {
            var a=Attributes(input.Groups["attrs"].Value);if(a==null)return null;
            if(!a.TryGetValue("name",out var name))continue;
            if(a.GetValueOrDefault("type")!="hidden"||name is not("id" or "export" or "confirm" or "uuid")||!a.TryGetValue("value",out var value)||!fields.TryAdd(name,value))return null;
        }
        if(fields.Count!=4||fields.GetValueOrDefault("id")!=id||fields.GetValueOrDefault("export")!="download"||fields.GetValueOrDefault("confirm")!="t"||!Guid.TryParseExact(fields.GetValueOrDefault("uuid"),"D",out _))return null;
        return new UriBuilder(action){Query=string.Join("&",new[]{"id","export","confirm","uuid"}.Select(k=>k+"="+Uri.EscapeDataString(fields[k])))}.Uri;
    }

    public async Task<HttpResponseMessage> GetFile(string url,long? offset,string? etag,CancellationToken ct)
    {
        var requested=FileRequest(url);var response=await Get(requested,offset,etag,ct);
        if(!response.IsSuccessStatusCode||response.Content.Headers.ContentType?.MediaType?.Contains("html",StringComparison.OrdinalIgnoreCase)!=true)return response;
        Uri? confirmation;
        try
        {
            // Do not interpret arbitrary host HTML as a Drive confirmation.
            if(requested.Host is not("drive.google.com" or "drive.usercontent.google.com"))throw new InvalidDataException(HtmlInsteadOfFile);
            string html=await KimochiDownloads.Html(response,ct);
            confirmation=GoogleDriveConfirmation(requested,response.RequestMessage!.RequestUri!,html);
            if(confirmation==null)throw new InvalidDataException(HtmlInsteadOfFile);
        }
        finally{response.Dispose();}
        // Exactly one confirmation attempt. Receive still rejects HTML and checks
        // range, ETag, declared size and saved bytes before publishing the file.
        return await Get(confirmation,offset,etag,ct);
    }
}
