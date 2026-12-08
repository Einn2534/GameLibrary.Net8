using Microsoft.Data.Sqlite;

namespace Library.Core;

public record MediaQueueProgress(string Id,int Finished,int Waiting,string State,string? Error);

public sealed partial class MediaAnalysis
{
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string,SemaphoreSlim> QueueGates=new(StringComparer.OrdinalIgnoreCase);
    const string Automatic="CASE WHEN json_valid(j.manifest) THEN json_extract(j.manifest,'$.automatic') ELSE 0 END=1";

    // Called inside the same transaction that commits a verified materialization.
    // Existing failures and manual choices are retained for explicit retry.
    internal static void EnqueueReady(SqliteConnection c,SqliteTransaction? t,string artifact)
    {
        Store.Exec(c,"INSERT INTO Job(id,kind,target,state,phase,manifest,updatedUtc) SELECT lower(hex(randomblob(4)))||'-'||lower(hex(randomblob(2)))||'-4'||substr(lower(hex(randomblob(2))),2)||'-a'||substr(lower(hex(randomblob(2))),2)||'-'||lower(hex(randomblob(6))),'media-probe',m.id,'queued','automatic-waiting','{\"automatic\":true}',$now FROM MediaItem m WHERE EXISTS(SELECT 1 FROM MediaSource ms JOIN ArchiveMember am ON am.id=ms.memberId JOIN Materialization mat ON mat.artifactId=ms.artifactId WHERE ms.mediaId=m.id AND ms.artifactId=$a AND am.sha256 IS NOT NULL AND mat.state='complete') AND NOT EXISTS(SELECT 1 FROM Job j WHERE j.kind='media-probe' AND j.target=m.id) AND (m.duration IS NULL OR m.width IS NULL OR m.height IS NULL OR NOT EXISTS(SELECT 1 FROM MediaAsset asset WHERE asset.mediaId=m.id AND asset.sourceHash IS NOT NULL AND asset.thumbnailPath IS NOT NULL))",t,("$a",artifact),("$now",Store.Now()));
    }

    public int WaitingAutomatic()
    {
        using var c=store.Open();return Convert.ToInt32(Store.Scalar(c,"SELECT COUNT(*) FROM Job j WHERE j.kind='media-probe' AND j.state IN('queued','interrupted') AND "+Automatic));
    }

    async Task<string> AvailablePath(string id,CancellationToken ct)
    {
        var failures=new List<string>();
        using var c=store.Open();var sources=Store.Read(c,"SELECT a.format,mat.root,am.path,am.bytes,am.sha256,a.id FROM MediaSource ms JOIN Artifact a ON a.id=ms.artifactId JOIN ArchiveMember am ON am.id=ms.memberId JOIN Materialization mat ON mat.artifactId=a.id WHERE ms.mediaId=$id AND mat.state='complete' AND am.sha256 IS NOT NULL ORDER BY ms.artifactId",r=>(Format:r.GetString(0),Root:r.GetString(1),Path:r.GetString(2),Bytes:r.GetInt64(3),Hash:r.GetString(4),Artifact:r.GetString(5)),null,("$id",id));
        foreach(var source in sources)
        {
            ct.ThrowIfCancellationRequested();
            var candidates=Files.MediaExtensions.Contains(source.Format)||source.Format=="folder"?Store.Read(c,"SELECT path FROM FileLocation WHERE artifactId=$a ORDER BY verifiedUtc DESC",r=>source.Format=="folder"?Path.Combine(r.GetString(0),Files.SafeRelative(source.Path)):r.GetString(0),null,("$a",source.Artifact)):[Path.Combine(source.Root,Files.SafeRelative(source.Path))];
            foreach(string path in candidates)
            {
                try{Files.RejectLinkAncestors(path);if(File.Exists(path)&&new FileInfo(path).Length==source.Bytes&&await Files.Hash(path,ct)==source.Hash)return path;}
                catch(Exception e) when(e is IOException or UnauthorizedAccessException){failures.Add(e.Message);}
            }
        }
        throw new FileNotFoundException("自動解析の対象動画を検証できません。所在を確認・再展開してからジョブを再試行してください。"+(failures.Count==0?"":" "+string.Join(" / ",failures.Distinct().Take(3))));
    }

    public async Task<int> DrainAvailable(int limit=20,IProgress<MediaQueueProgress>? progress=null,CancellationToken ct=default)
    {
        if(limit is <1 or >1000)throw new ArgumentOutOfRangeException(nameof(limit));
        var queue=QueueGates.GetOrAdd(store.Root,_=>new(1,1));await queue.WaitAsync(ct);int finished=0;
        try
        {
            using var c=store.Open();var pending=Store.Read(c,"SELECT j.target FROM Job j WHERE j.kind='media-probe' AND j.state IN('queued','interrupted') AND "+Automatic+" ORDER BY j.updatedUtc,j.target LIMIT $limit",r=>r.GetString(0),null,("$limit",limit));
            foreach(string id in pending)
            {
                ct.ThrowIfCancellationRequested();var gate=Gate(id);await gate.WaitAsync(ct);
                try
                {
                    if(Convert.ToInt32(Store.Scalar(c,"SELECT COUNT(*) FROM Job j WHERE j.kind='media-probe' AND j.target=$id AND j.state IN('queued','interrupted') AND "+Automatic,null,("$id",id)))==0)continue;
                    try{await AnalyzeLocked(id,"",false,ct,availableOnly:true);finished++;progress?.Report(new(id,finished,WaitingAutomatic(),"complete",null));}
                    catch(OperationCanceledException) when(ct.IsCancellationRequested)
                    {
                        await Write(db=>Store.Exec(db,"UPDATE Job SET state='interrupted',phase='automatic-interrupted',error='動画の自動解析を中断しました。保存済み情報を保持し、再開できます。',updatedUtc=$now WHERE kind='media-probe' AND target=$id AND state='cancelled'",null,("$id",id),("$now",Store.Now())));
                        throw;
                    }
                    catch(Exception e){finished++;progress?.Report(new(id,finished,WaitingAutomatic(),"failed",e.Message));}
                }
                finally{gate.Release();}
            }
            return finished;
        }
        finally{queue.Release();}
    }
}
