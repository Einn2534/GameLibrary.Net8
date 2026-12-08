using System.Text.Json;

namespace Library.Core;

// Observes availability without deleting references or claiming a fresh content hash.
public sealed class Presence(Store store)
{
    record Observation(string State,string? Path=null,string? Error=null);
    record Artifact(string Id,string Format,long Bytes,string? Root,string? MaterializationState,string Inspection);
    public async Task RefreshAll(IProgress<PresenceResult>? progress=null,CancellationToken ct=default)
    {
        string[] ids;using(var c=store.Open())ids=Store.Read(c,"SELECT id FROM Work WHERE mergedInto IS NULL ORDER BY id",r=>r.GetString(0)).ToArray();
        foreach(string id in ids){ct.ThrowIfCancellationRequested();progress?.Report(await Refresh(id,ct));}
    }
    public async Task<PresenceResult> Refresh(string workId,CancellationToken ct=default)
    {
        await store.Mutation.WaitAsync(ct);
        try
        {
            using var c=store.Open();workId=Store.WorkId(c,workId);
            var artifacts=Store.Read(c,"SELECT a.id,a.format,a.bytes,mat.root,mat.state,COALESCE(ai.state,'known') FROM WorkArtifact wa JOIN Artifact a ON a.id=wa.artifactId LEFT JOIN Materialization mat ON mat.artifactId=a.id LEFT JOIN ArtifactInspection ai ON ai.artifactId=a.id WHERE wa.workId=$w",r=>new Artifact(r.GetString(0),r.GetString(1),r.GetInt64(2),r.IsDBNull(3)?null:r.GetString(3),r.IsDBNull(4)?null:r.GetString(4),r.GetString(5)),null,("$w",workId));
            var locations=Store.Read(c,"SELECT fl.artifactId,fl.path,fl.state,a.format,a.bytes FROM FileLocation fl JOIN Artifact a ON a.id=fl.artifactId WHERE fl.artifactId IN(SELECT artifactId FROM WorkArtifact WHERE workId=$w)",r=>(Artifact:r.GetString(0),Path:r.GetString(1),State:r.GetString(2),Format:r.GetString(3),Bytes:r.GetInt64(4)),null,("$w",workId));
            var locationStates=locations.Select(l=>(l.Artifact,Observation:l.State=="changed"?new Observation("changed",l.Path,"登録時から内容が変わっています。対象を選んで再取り込みしてください。"):Observe(l.Path,l.Format=="folder",l.Format=="folder"?null:l.Bytes))).ToArray();
            var roots=artifacts.ToDictionary(a=>a.Id,a=>a.Root==null?new Observation("missing"):a.MaterializationState=="changed"?new Observation("changed",a.Root,"配置の内容が変わっています。"):Observe(a.Root,true));
            var members=Store.Read(c,"SELECT m.id,ms.artifactId,am.path,am.bytes,a.format FROM MediaItem m JOIN MediaSource ms ON ms.mediaId=m.id JOIN ArchiveMember am ON am.id=ms.memberId JOIN Artifact a ON a.id=ms.artifactId WHERE m.workId=$w",r=>(Media:r.GetString(0),Artifact:r.GetString(1),Path:r.GetString(2),Bytes:r.GetInt64(3),Format:r.GetString(4)),null,("$w",workId));
            var mediaStates=new List<(string Id,Observation Observation)>();
            foreach(var group in members.GroupBy(m=>m.Media))
            {
                ct.ThrowIfCancellationRequested();var candidates=new List<Observation>();
                foreach(var member in group)
                {
                    var a=artifacts.SingleOrDefault(a=>a.Id==member.Artifact);if(a==null)continue;
                    if(a.MaterializationState=="complete"&&a.Root!=null){var root=roots[a.Id];candidates.Add(root.State=="present"?AsAvailable(Observe(Path.Combine(a.Root,Files.SafeRelative(member.Path)),false,member.Bytes)):root);}
                    foreach(var location in locationStates.Where(l=>l.Artifact==a.Id))
                    {
                        if(a.Format=="folder")candidates.Add(location.Observation.State=="present"?AsAvailable(Observe(Path.Combine(location.Observation.Path!,Files.SafeRelative(member.Path)),false,member.Bytes)):location.Observation);
                        else if(Files.MediaExtensions.Contains(a.Format))candidates.Add(AsAvailable(location.Observation));
                        else candidates.Add(location.Observation.State=="present"?location.Observation with{State="stored"}:location.Observation);
                    }
                }
                mediaStates.Add((group.Key,Best(candidates)));
            }
            var installations=Store.Read(c,"SELECT i.id,i.root,i.executable,i.state,mat.manifest FROM Installation i JOIN Release r ON r.id=i.releaseId LEFT JOIN Materialization mat ON mat.artifactId=i.artifactId WHERE r.workId=$w",r=>(Id:r.GetString(0),Root:r.GetString(1),Exe:r.IsDBNull(2)?null:r.GetString(2),State:r.GetString(3),Manifest:r.IsDBNull(4)?"[]":r.GetString(4)),null,("$w",workId));
            var installationStates=new List<Observation>();
            foreach(var install in installations)
            {
                ct.ThrowIfCancellationRequested();var observed=Observe(install.Root,true);if(observed.State!="present"){installationStates.Add(observed);continue;}if(install.State=="changed"){installationStates.Add(new("changed",install.Root,"登録後に配置の内容が変わっています。"));continue;}
                var mutable=Store.Read(c,"SELECT relativePaths FROM SaveProfile WHERE installationId=$id",r=>JsonSerializer.Deserialize<string[]>(r.GetString(0))!,null,("$id",install.Id)).SelectMany(p=>p).Select(Files.SafeRelative).ToArray();
                bool Mutable(string p)=>mutable.Any(m=>p.Equals(m,StringComparison.OrdinalIgnoreCase)||p.StartsWith(m+"/",StringComparison.OrdinalIgnoreCase));
                var files=JsonSerializer.Deserialize<FileProof[]>(install.Manifest)!.Where(f=>!Mutable(f.Path)).ToArray();var fileStates=new List<Observation>();
                foreach(var file in files){ct.ThrowIfCancellationRequested();fileStates.Add(Observe(Path.Combine(install.Root,Files.SafeRelative(file.Path)),false,file.Bytes));}
                if(install.Exe!=null)fileStates.Add(Observe(install.Exe,false));
                var failure=fileStates.FirstOrDefault(f=>f.State!="present");
                if(failure!=null){installationStates.Add(failure);continue;}
                if(files.Length==0){installationStates.Add(new("unverified",install.Root,"本体の登録内容がありません。再取り込みで確認してください。"));continue;}
                try
                {
                    Files.RejectLinks(install.Root);var names=files.Select(f=>f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);string? extra=Directory.EnumerateFiles(install.Root,"*",SearchOption.AllDirectories).Select(f=>Files.SafeRelative(Path.GetRelativePath(install.Root,f))).FirstOrDefault(p=>!Mutable(p)&&!names.Contains(p));
                    installationStates.Add(extra==null?new("available",install.Root):new("changed",install.Root,"未登録の追加ファイルがあります: "+extra));
                }
                catch(Exception e) when(e is IOException or InvalidDataException or UnauthorizedAccessException){installationStates.Add(new("changed",install.Root,e.Message));}
            }
            int available=mediaStates.Count(m=>m.Observation.State=="available");string state;var required=mediaStates.Select(m=>m.Observation).Concat(installationStates).ToArray();
            if(required.Length>0){int ready=required.Count(o=>o.State=="available");state=ready==required.Length?"available":ready>0?"partial":Best(required).State;if(ready==0&&state is "missing" or "offline" or "changed" or "unavailable"){var stored=locationStates.Where(l=>artifacts.Single(a=>a.Id==l.Artifact).Format!="folder"&&l.Observation.State=="present");if(stored.Any())state="stored";}}
            else
            {
                var candidates=new List<Observation>();foreach(var a in artifacts)
                {
                    if(a.MaterializationState=="complete"&&a.Root!=null)candidates.Add(AsAvailable(roots[a.Id]));
                    foreach(var l in locationStates.Where(l=>l.Artifact==a.Id))candidates.Add(l.Observation.State=="present"?l.Observation with{State=a.Inspection=="unverified"?"unverified":a.Format=="folder"?"available":"stored"}:l.Observation);
                }state=Best(candidates).State;
            }
            string? error=string.Join(Environment.NewLine,mediaStates.Select(m=>m.Observation.Error).Concat(installationStates.Select(i=>i.Error)).Concat(locationStates.Select(l=>l.Observation.Error)).Concat(roots.Values.Select(r=>r.Error)).Where(e=>e!=null).Distinct().Take(10));if(error.Length==0)error=null;
            string now=Store.Now();ct.ThrowIfCancellationRequested();using(var t=c.BeginTransaction())
            {
                foreach(var m in mediaStates)Store.Exec(c,"INSERT INTO MediaPresence VALUES($id,$state,$path,$now,$error) ON CONFLICT(mediaId) DO UPDATE SET state=excluded.state,path=excluded.path,checkedUtc=excluded.checkedUtc,error=excluded.error",t,("$id",m.Id),("$state",m.Observation.State),("$path",m.Observation.Path),("$now",now),("$error",m.Observation.Error));
                Store.Exec(c,"INSERT INTO WorkPresence VALUES($id,$state,$now,$error) ON CONFLICT(workId) DO UPDATE SET state=excluded.state,checkedUtc=excluded.checkedUtc,error=excluded.error",t,("$id",workId),("$state",state),("$now",now),("$error",error));t.Commit();
            }
            return new(workId,state,now,error,available,mediaStates.Count);
        }
        finally{store.Mutation.Release();}
    }
    static Observation AsAvailable(Observation o)=>o.State=="present"?o with{State="available"}:o;
    static Observation Best(IEnumerable<Observation> values)=>values.OrderBy(o=>o.State switch{"available"=>0,"stored"=>1,"unverified"=>2,"changed"=>3,"unavailable"=>4,"offline"=>5,_=>6}).FirstOrDefault()??new("missing",Error:"参照先がありません。所在を選択して再取り込みしてください。");
    static Observation Observe(string path,bool directory,long? bytes=null)
    {
        try
        {
            string? root=Path.GetPathRoot(path);if(root!=null&&!root.StartsWith(@"\\",StringComparison.Ordinal)&&!new DriveInfo(root).IsReady)return new("offline",path,"ドライブが不在です。接続後に所在を再確認してください。");
            Files.RejectLinkAncestors(path);var attributes=File.GetAttributes(path);if(directory!=( (attributes&FileAttributes.Directory)!=0))return new("changed",path,"ファイル/フォルダーの種別が変わっています。");
            if(bytes!=null&&new FileInfo(path).Length!=bytes)return new("changed",path,"登録したサイズと異なります。再取り込みで内容を確認してください。");return new("present",path);
        }
        catch(Exception e) when(e is FileNotFoundException or DirectoryNotFoundException){return new(path.StartsWith(@"\\",StringComparison.Ordinal)?"offline":"missing",path,e.Message);}
        catch(UnauthorizedAccessException e){return new("unavailable",path,e.Message);}
        catch(Exception e) when(e is IOException or InvalidDataException or ArgumentException){return new("changed",path,e.Message);}
    }
}
