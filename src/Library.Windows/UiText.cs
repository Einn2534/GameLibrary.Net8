using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Library.Windows;

internal static class UiText
{
    static readonly IReadOnlyDictionary<string,string> English=ReadCatalog("NativeEnglish");
    static readonly IReadOnlyDictionary<string,string> Messages=ReadCatalog("CoreEnglish");
    static readonly Lazy<(string Prefix,string English)[]> Prefixes=new(()=>Messages.Where(p=>p.Key.EndsWith(':')||p.Key.EndsWith('：')||p.Key.EndsWith(": ")||p.Key.EndsWith('\n')).OrderByDescending(p=>p.Key.Length).Select(p=>(p.Key,p.Value)).ToArray());
    static readonly Lazy<(Regex Pattern,string English)[]> Templates=new(()=>Messages.Where(p=>Regex.IsMatch(p.Key,@"\{\d+(?:[,}:])")).Select(p=>
    {
        int offset=0;string pattern="\\A";foreach(Match hole in Regex.Matches(p.Key,@"\{(\d+)(?:,-?\d+)?(?::[^}]+)?\}")){pattern+=Regex.Escape(p.Key[offset..hole.Index])+"(?<v"+hole.Groups[1].Value+">.*?)";offset=hole.Index+hole.Length;}pattern+=Regex.Escape(p.Key[offset..])+(p.Key.EndsWith(": ")||p.Key.EndsWith('\n')?"(?<tail>.*)":"")+"\\z";
        return(new Regex(pattern,RegexOptions.Singleline|RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(100)),p.Value);
    }).ToArray());
    public static string Language {get;private set;}="ja";
    public static IReadOnlyDictionary<string,string> Catalog=>English;
    public static IReadOnlyDictionary<string,string> DiagnosticCatalog=>Messages;
    public static void UseLanguage(string language)=>Language=language=="en"?"en":"ja";
    public static string T(string text)=>Language=="en"&&English.TryGetValue(text,out var value)?value:text;
    public static string F(FormattableString text)=>string.Format(Language=="en"?CultureInfo.GetCultureInfo("en-US"):CultureInfo.GetCultureInfo("ja-JP"),T(text.Format),text.GetArguments());
    public static string? Diagnostic(string? text)
    {
        if(Language!="en"||text==null)return text;
        if(Messages.TryGetValue(text,out var translated)||English.TryGetValue(text,out translated))return translated;
        foreach(var(prefix,value) in Prefixes.Value)if(text.StartsWith(prefix,StringComparison.Ordinal))return value+text[prefix.Length..];
        foreach(var(pattern,value) in Templates.Value)
        {
            Match match;try{match=pattern.Match(text);}catch(RegexMatchTimeoutException){continue;}
            if(match.Success)return Regex.Replace(value,@"\{(\d+)(?:,-?\d+)?(?::[^}]+)?\}",hole=>match.Groups["v"+hole.Groups[1].Value].Value)+match.Groups["tail"].Value;
        }
        var parts=text.Split(',');if(parts.Length>1&&parts.All(p=>Messages.ContainsKey(p)))return string.Join(", ",parts.Select(p=>Messages[p]));
        return text;
    }
    public static string MediaSummary(string text)
    {
        if(Language!="en")return text;
        var match=System.Text.RegularExpressions.Regex.Match(text,@"^(\d+)本 · 一致(\d+)本$");
        return match.Success?$"{match.Groups[1].Value} videos · {match.Groups[2].Value} matched":text;
    }
    static IReadOnlyDictionary<string,string> ReadCatalog(string name)
    {
        using var stream=Assembly.GetExecutingAssembly().GetManifestResourceStream("Library.Windows."+name+".json")??throw new InvalidDataException("English UI catalog is missing.");
        return JsonSerializer.Deserialize<Dictionary<string,string>>(stream)??throw new InvalidDataException("English UI catalog is invalid.");
    }
}
