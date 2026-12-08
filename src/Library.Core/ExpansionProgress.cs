using System.Diagnostics;

namespace Library.Core;

public record ExpansionProgress(string ArtifactId,string Title,string Phase,long Bytes=0,long? TotalBytes=null,int Files=0,int? TotalFiles=null,double? Percent=null,string? File=null);
public readonly record struct FileScanProgress(long Bytes,int Files,int TotalFiles,string? File);
public readonly record struct ArchiveExtractionProgress(double Percent,long Bytes,int Files,string? File);

internal sealed class ExpansionReporter
{
    readonly IProgress<ExpansionProgress>? sink;
    readonly string artifact,title;
    readonly Stopwatch throttle=Stopwatch.StartNew();
    ExpansionProgress? last;
    public bool Enabled=>sink!=null;
    public ExpansionReporter(Store store,string artifact)
    {
        sink=store.ExpansionProgress;this.artifact=artifact;title="";
        if(sink!=null){using var c=store.Open();title=Store.Scalar(c,"SELECT w.title FROM WorkArtifact wa JOIN CanonicalWork cw ON cw.id=wa.workId JOIN Work w ON w.id=cw.canonicalId WHERE wa.artifactId=$a ORDER BY w.id LIMIT 1",null,("$a",artifact)) as string??"";}
    }
    public void Report(string phase,long bytes=0,long? totalBytes=null,int files=0,int? totalFiles=null,double? percent=null,string? file=null)
    {
        if(sink==null)return;
        bool finished=percent==100||totalFiles!=null&&files==totalFiles&&(totalBytes==null||bytes==totalBytes);
        if(last?.Phase==phase&&!finished&&throttle.ElapsedMilliseconds<100)return;
        last=new(artifact,title,phase,bytes,totalBytes,files,totalFiles,percent,file);throttle.Restart();sink.Report(last);
    }
    public Action<long>? Hash(string phase,long total)=>Enabled?done=>Report(phase,done,total):null;
    public Action<FileScanProgress>? Scan(string phase,long total)=>Enabled?p=>Report(phase,p.Bytes,total,p.Files,p.TotalFiles,file:p.File):null;
    public void End(string phase)
    {
        if(sink==null)return;
        last=last==null?new(artifact,title,phase):last with{Phase=phase,File=null,Percent=phase=="complete"?100:last.Percent};sink.Report(last);
    }
}
