using System.Text.Json;

namespace Library.Core;

public record StorageCandidate(string ArtifactId,string WorkId,string Title,string Root,long RecordedBytes,int SharedWorks,string SaveStatus,string VerificationStatus);
public record StorageCandidatesResult(StorageCandidate[] Items,int Total);

public sealed partial class Storage
{
    // The manifest capacity is a saved observation. It never authorizes deletion.
    public StorageCandidatesResult Candidates(int page=0,int pageSize=60)
    {
        using var c=store.Open();const string filter="a.format IN('.zip','.rar','.7z') AND mat.state='complete'";
        int total=Convert.ToInt32(Store.Scalar(c,"SELECT COUNT(*) FROM Artifact a JOIN Materialization mat ON mat.artifactId=a.id WHERE "+filter));
        var rows=Store.Read(c,"SELECT a.id,mat.root,mat.manifest,(SELECT COUNT(DISTINCT cw.canonicalId) FROM WorkArtifact wa JOIN CanonicalWork cw ON cw.id=wa.workId WHERE wa.artifactId=a.id),(SELECT COUNT(*) FROM Installation i WHERE i.artifactId=a.id AND i.root=mat.root),(SELECT COUNT(*) FROM SaveProfile p JOIN Installation i ON i.id=p.installationId WHERE i.artifactId=a.id AND i.root=mat.root),(SELECT COUNT(*) FROM SaveProfile p JOIN Installation i ON i.id=p.installationId WHERE i.artifactId=a.id AND i.root=mat.root AND p.compatibilityConfirmed=0) FROM Artifact a JOIN Materialization mat ON mat.artifactId=a.id WHERE "+filter+" ORDER BY (SELECT COALESCE(SUM(json_extract(value,'$.Bytes')),0) FROM json_each(mat.manifest)) DESC,a.id LIMIT $limit OFFSET $offset",r=>(Id:r.GetString(0),Root:r.GetString(1),Manifest:r.GetString(2),Shared:r.GetInt32(3),Installations:r.GetInt32(4),Profiles:r.GetInt32(5),Unconfirmed:r.GetInt32(6)),null,("$limit",Math.Clamp(pageSize,1,100)),("$offset",Math.Max(0,page)*Math.Clamp(pageSize,1,100)));
        var items=rows.Select(row=>
        {
            var parents=Store.Read(c,"SELECT DISTINCT cw.canonicalId,w.title FROM WorkArtifact wa JOIN CanonicalWork cw ON cw.id=wa.workId JOIN Work w ON w.id=cw.canonicalId WHERE wa.artifactId=$a ORDER BY w.title,cw.canonicalId",r=>(Id:r.GetString(0),Title:r.GetString(1)),null,("$a",row.Id));
            string saves=row.Unconfirmed>0?"互換性未確定：削除を保留":row.Installations>0&&row.Profiles==0?"セーブ範囲の確認が必要":row.Profiles>0?"削除前にセーブ世代を検証保存":"ゲーム配置なし";
            return new StorageCandidate(row.Id,parents.FirstOrDefault().Id??"",string.Join(" / ",parents.Select(p=>p.Title)),row.Root,JsonSerializer.Deserialize<FileProof[]>(row.Manifest)!.Sum(f=>f.Bytes),row.Shared,saves,"記録時の容量。実ファイル・保管元・変更を操作前に再検証");
        }).ToArray();return new(items,total);
    }
}
