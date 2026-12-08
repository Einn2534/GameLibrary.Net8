using System.Text;
using System.Text.RegularExpressions;

namespace Library.Core;

internal sealed class ArchiveExtractionTracker(ArchiveEntry[] entries,Action<ArchiveExtractionProgress> report)
{
    readonly Dictionary<string,long> sizes=entries.Where(e=>!e.Directory).ToDictionary(e=>e.Path,e=>e.Bytes,StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> completed=new(StringComparer.OrdinalIgnoreCase);
    readonly StringBuilder line=new();
    string? current;double percent;long bytes;
    public void Append(string chunk)
    {
        foreach(char ch in chunk)
        {
            if(ch is '\r' or '\n'){ReadLine();line.Clear();}
            else if(ch=='\b'){if(line.Length>0)line.Length--;}
            else if(line.Length<4096)line.Append(ch);
        }
    }
    void ReadLine()
    {
        string text=line.ToString().Trim();
        if(text.StartsWith("- ",StringComparison.Ordinal))
        {
            FinishFile();string path=text[2..].Replace('\\','/');current=sizes.ContainsKey(path)?path:null;
            report(new(percent,bytes,completed.Count,current));return;
        }
        var match=Regex.Match(text,@"^(\d{1,3})%",RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1));
        if(match.Success&&int.TryParse(match.Groups[1].Value,out int value)&&value<=100){percent=Math.Max(percent,value);report(new(percent,bytes,completed.Count,current));}
    }
    void FinishFile(){if(current!=null&&completed.Add(current))bytes+=sizes[current];}
    public void Complete(){ReadLine();FinishFile();report(new(100,sizes.Values.Sum(),sizes.Count,null));}
}
