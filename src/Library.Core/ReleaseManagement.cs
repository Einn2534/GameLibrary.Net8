using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Library.Core;

public record ReleasePreference(string WorkId,string ReleaseId,string Evidence,string State,string UpdatedUtc);
public record ReleaseUpdateRequest(string WorkId,string ReleaseId,string ArtifactId,string Evidence);

public sealed class ReleaseManagement(Store store)
{
    sealed class UpdateChangedException(string message):InvalidOperationException(message);
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string,SemaphoreSlim> Gates=new(StringComparer.OrdinalIgnoreCase);
    public Action<string>? Boundary {get;set;}
    public ReleasePreference[] Preferences(string work)
    {
        using var c=store.Open();work=Store.WorkId(c,work);
        return Store.Read(c,"SELECT p.workId,p.releaseId,p.evidence,CASE WHEN rc.canonicalId=$w THEN 'available' ELSE 'parent-changed' END,p.updatedUtc FROM ReleasePreference p JOIN CanonicalWork pc ON pc.id=p.workId JOIN Release r ON r.id=p.releaseId JOIN CanonicalWork rc ON rc.id=r.workId WHERE pc.canonicalId=$w ORDER BY CASE WHEN p.workId=$w THEN 0 ELSE 1 END,p.updatedUtc DESC,p.workId",r=>new ReleasePreference(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetString(4)),null,("$w",work)).ToArray();
    }
    // Merged parents retain their own manual choices; conflicting choices need a new explicit selection.
    public string? Preferred(string work)
    {
        var choices=Preferences(work).Where(p=>p.State=="available").ToArray();using var c=store.Open();string root=Store.WorkId(c,work);
        return choices.FirstOrDefault(p=>p.WorkId==root)?.ReleaseId??(choices.Select(p=>p.ReleaseId).Distinct().ToArray() is [var one]?one:null);
    }
    internal static Dictionary<string,(string Label,bool NeedsReview)> PreferredLabels(SqliteConnection c,IEnumerable<string> works,SqliteTransaction? snapshot=null)
    {
        var ids=works.Distinct().ToArray();if(ids.Length==0||Convert.ToInt32(Store.Scalar(c,"SELECT EXISTS(SELECT 1 FROM ReleasePreference)",snapshot))==0)return [];var args=ids.Select((id,index)=>("$w"+index,(object?)id)).ToArray();
        var rows=Store.Read(c,"SELECT pc.canonicalId,p.workId,p.releaseId,r.platform,r.version,r.edition FROM ReleasePreference p JOIN CanonicalWork pc ON pc.id=p.workId JOIN Release r ON r.id=p.releaseId JOIN CanonicalWork rc ON rc.id=r.workId WHERE pc.canonicalId=rc.canonicalId AND pc.canonicalId IN("+string.Join(',',args.Select(a=>a.Item1))+")",r=>(Work:r.GetString(0),Original:r.GetString(1),Release:r.GetString(2),Platform:r.GetString(3),Version:r.GetString(4),Edition:r.GetString(5)),snapshot,args);
        return rows.GroupBy(r=>r.Work).ToDictionary(g=>g.Key,g=>{var explicitChoice=g.FirstOrDefault(r=>r.Original==g.Key);var chosen=explicitChoice.Release!=null?explicitChoice:g.Select(r=>r.Release).Distinct().Count()==1?g.First():default;return chosen.Release==null?(Label:"複数の選択：要確認",NeedsReview:true):(Label:string.Join(' ',new[]{chosen.Platform,chosen.Version,chosen.Edition}.Where(x=>!string.IsNullOrEmpty(x))),NeedsReview:false);});
    }
    static string CheckRelease(SqliteConnection c,SqliteTransaction? t,string work,string release,string? artifact=null,bool install=false)
    {
        work=Store.WorkId(c,work,t);var row=Store.Read(c,"SELECT workId,platform,role FROM Release WHERE id=$r",r=>(Work:r.GetString(0),Platform:r.GetString(1),Role:r.GetString(2)),t,("$r",release)).SingleOrDefault();
        if(row.Work==null||Store.WorkId(c,row.Work,t)!=work)throw new InvalidOperationException("選択した版の所属が変わりました。現在の作品と版を選択し直してください。");
        if(artifact!=null&&Store.Scalar(c,"SELECT artifactId FROM ReleaseArtifact WHERE releaseId=$r AND artifactId=$a",t,("$r",release),("$a",artifact))==null)throw new InvalidOperationException("選択した版と保管物の確定済み対応がありません。");
        if(install&&(!row.Platform.Equals("Windows",StringComparison.OrdinalIgnoreCase)||row.Role!="base"))throw new InvalidOperationException("この更新操作ではWindowsの本体版を選択してください。パッチ・DLC・体験版・他OS版は保管物と役割を保持し、既存本体へ自動適用しません。");
        return work;
    }
    static void SaveChoice(SqliteConnection c,SqliteTransaction t,string work,string release,string evidence)
    {
        Store.Exec(c,"INSERT INTO ReleasePreference VALUES($w,$r,$e,$now) ON CONFLICT(workId) DO UPDATE SET releaseId=excluded.releaseId,evidence=excluded.evidence,updatedUtc=excluded.updatedUtc;UPDATE Work SET updatedUtc=$now WHERE id=$w",t,("$w",work),("$r",release),("$e",evidence),("$now",Store.Now()));
        Tags.Audit(c,t,"preferred-release",work,new{release,evidence,rule="explicit-choice-retain-older-files-v1"});
    }
    static string ChoiceStamp(SqliteConnection c,SqliteTransaction? t,string work,string release)
    {
        var parents=Store.Read(c,"SELECT id,mergedInto FROM Work WHERE id IN(SELECT id FROM CanonicalWork WHERE canonicalId=$w) OR id=$w ORDER BY id",r=>new{Id=r.GetString(0),Merged=r.IsDBNull(1)?null:r.GetString(1)},t,("$w",work));
        var decisions=Store.Read(c,"SELECT id,active FROM IdentityDecision WHERE leftId IN(SELECT id FROM CanonicalWork WHERE canonicalId=$w) OR rightId IN(SELECT id FROM CanonicalWork WHERE canonicalId=$w) ORDER BY id",r=>new{Id=r.GetString(0),Active=r.GetInt32(1)},t,("$w",work));
        var choices=Store.Read(c,"SELECT p.workId,p.releaseId,p.evidence,p.updatedUtc FROM ReleasePreference p JOIN CanonicalWork cw ON cw.id=p.workId WHERE cw.canonicalId=$w ORDER BY p.workId",r=>new{Work=r.GetString(0),Release=r.GetString(1),Evidence=r.GetString(2),Updated=r.GetString(3)},t,("$w",work));
        var changes=Store.Read(c,"SELECT id FROM AuditEvent WHERE kind='preferred-release' AND targetId IN(SELECT id FROM CanonicalWork WHERE canonicalId=$w) ORDER BY id",r=>r.GetString(0),t,("$w",work));
        var selected=Store.Read(c,"SELECT workId,version,platform,language,edition,role FROM Release WHERE id=$r",r=>new{Work=r.GetString(0),Version=r.GetString(1),Platform=r.GetString(2),Language=r.GetString(3),Edition=r.GetString(4),Role=r.GetString(5)},t,("$r",release)).SingleOrDefault();
        return JsonSerializer.Serialize(new{Root=Store.WorkId(c,work,t),parents,decisions,choices,changes,selected});
    }
    static void RequireChoice(SqliteConnection c,SqliteTransaction? t,string work,string release,string stamp)
    {
        if(Store.WorkId(c,work,t)!=work||ChoiceStamp(c,t,work,release)!=stamp)throw new UpdateChangedException("更新中に作品の対応・版情報・推奨版の判断が変わりました。以前の設定とファイルを保持しています。現在の作品詳細で更新先を選択し直してください。");
    }
    static string ProfileStamp(SqliteConnection c,SqliteTransaction? t,string installation)=>JsonSerializer.Serialize(Store.Read(c,"SELECT id,releaseId,relativePaths,compatibilityConfirmed FROM SaveProfile WHERE installationId=$i ORDER BY id",r=>new{Id=r.GetString(0),Release=r.GetString(1),Paths=r.GetString(2),Confirmed=r.GetInt32(3)},t,("$i",installation)));
    public async Task SetPreferred(string work,string release,string evidence,CancellationToken ct=default)
    {
        if(string.IsNullOrWhiteSpace(evidence))throw new ArgumentException("推奨版を選んだ根拠を入力してください。");
        await store.Mutation.WaitAsync(ct);try{using var c=store.Open();using var t=c.BeginTransaction();work=CheckRelease(c,t,work,release);SaveChoice(c,t,work,release,evidence.Trim());t.Commit();}finally{store.Mutation.Release();}
    }
    async Task Phase(string job,string state,string phase,string? error=null)
    {
        await store.Mutation.WaitAsync();try{using var c=store.Open();Store.Exec(c,"UPDATE Job SET state=$state,phase=$phase,error=$e,updatedUtc=$now WHERE id=$id AND state!='complete'",null,("$id",job),("$state",state),("$phase",phase),("$e",error),("$now",Store.Now()));}finally{store.Mutation.Release();}
    }
    public async Task<string> InstallUpdate(string work,string release,string artifact,string evidence,string password="",CancellationToken ct=default)
    {
        if(string.IsNullOrWhiteSpace(evidence))throw new ArgumentException("この版へ更新する判断の根拠を入力してください。");
        string stamp;using(var c=store.Open()){using var t=c.BeginTransaction(deferred:true);if(CheckRelease(c,t,work,release,artifact,true)!=work)throw new UpdateChangedException("作品の所属が変わっています。現在の作品詳細で更新先を選択し直してください。");stamp=ChoiceStamp(c,t,work,release);t.Commit();}
        var gate=Gates.GetOrAdd(store.Root+"|"+work,_=>new(1,1));await gate.WaitAsync(ct);string? job=null;
        try
        {
            await store.Mutation.WaitAsync(ct);try
            {
                using var c=store.Open();using var t=c.BeginTransaction();RequireChoice(c,t,work,release,stamp);CheckRelease(c,t,work,release,artifact,true);string target=release+"|"+artifact;job=Store.Scalar(c,"SELECT id FROM Job WHERE kind='release-update' AND target=$target",t,("$target",target)) as string??Store.Id();
                Store.Exec(c,"INSERT INTO Job(id,kind,target,state,phase,manifest,updatedUtc) VALUES($id,'release-update',$target,'running','expanding',$manifest,$now) ON CONFLICT(kind,target) DO UPDATE SET state='running',phase='expanding',manifest=excluded.manifest,error=NULL,updatedUtc=excluded.updatedUtc",t,("$id",job),("$target",target),("$manifest",JsonSerializer.Serialize(new ReleaseUpdateRequest(work,release,artifact,evidence.Trim()))),("$now",Store.Now()));t.Commit();
            }finally{store.Mutation.Release();}
            string root=await new Storage(store).Reexpand(artifact,password,ct);Boundary?.Invoke("update-expanded");ct.ThrowIfCancellationRequested();
            string installation=await new InstallationSafety(store).Bind(release,artifact,root,evidence,ct);
            using var publication=await store.ProtectPublication(ct);
            using var parents=new WindowsDirectoryProtection(Path.Combine(root,".proof-sentinel"),ct);
            using var c2=store.Open();string manifest,profiles;string[] mutable;
            using(var read=c2.BeginTransaction(deferred:true))
            {
                manifest=Store.Scalar(c2,"SELECT manifest FROM Materialization WHERE artifactId=$a AND root=$root AND state='complete'",read,("$a",artifact),("$root",root)) as string??throw new InvalidDataException("更新先の展開証拠が変わりました。");
                mutable=Store.Read(c2,"SELECT relativePaths FROM SaveProfile WHERE installationId=$i",r=>JsonSerializer.Deserialize<string[]>(r.GetString(0))!,read,("$i",installation)).SelectMany(p=>p).Select(Files.SafeRelative).ToArray();profiles=ProfileStamp(c2,read,installation);read.Commit();
            }
            var files=JsonSerializer.Deserialize<FileProof[]>(manifest)!;
            bool Mutable(string p)=>mutable.Any(m=>p.Equals(m,StringComparison.OrdinalIgnoreCase)||p.StartsWith(m+"/",StringComparison.OrdinalIgnoreCase));
            var immutable=files.Where(f=>!Mutable(f.Path)).ToArray();using var protection=new Files.ReadProtection(immutable.Select(f=>Path.Combine(root,Files.SafeRelative(f.Path))),ct);
            var actual=(await Files.Inventory(root,ct)).Where(f=>!Mutable(f.Path)).ToArray();if(actual.Length!=immutable.Length||immutable.Any(f=>!actual.Any(a=>a.Path.Equals(f.Path,StringComparison.OrdinalIgnoreCase)&&a.Bytes==f.Bytes&&a.Sha256==f.Sha256)))throw new InvalidDataException("更新先の本体が検証記録と一致しません。推奨版を変更せず保持しました。");
            Boundary?.Invoke("update-verified");ct.ThrowIfCancellationRequested();
            await store.Mutation.WaitAsync(ct);try
            {
                using var c=store.Open();using var t=c.BeginTransaction();RequireChoice(c,t,work,release,stamp);CheckRelease(c,t,work,release,artifact,true);
                if(ProfileStamp(c,t,installation)!=profiles)throw new UpdateChangedException("更新の検証後にセーブ範囲の設定が変わりました。設定とファイルを保持して現在の範囲を再確認してください。");
                if(Store.Scalar(c,"SELECT manifest FROM Materialization WHERE artifactId=$a AND root=$root AND state='complete'",t,("$a",artifact),("$root",root)) as string!=manifest)throw new UpdateChangedException("更新の検証後に展開証拠が変わりました。推奨版を変更せず現在の配置を再確認してください。");
                Files.RejectLinks(root);var names=Directory.EnumerateFiles(root,"*",SearchOption.AllDirectories).Select(p=>Files.SafeRelative(Path.GetRelativePath(root,p))).Where(p=>!Mutable(p)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if(names.Count!=immutable.Length||immutable.Any(f=>!names.Contains(f.Path)))throw new InvalidDataException("更新の検証後に本体の構成が変わりました。推奨版を変更せず保持しています。");
                if(Store.Scalar(c,"SELECT id FROM Installation WHERE id=$i AND releaseId=$r AND artifactId=$a AND root=$root AND state='available'",t,("$i",installation),("$r",release),("$a",artifact),("$root",root))==null)throw new InvalidDataException("更新先の配置が変更されています。現在の対応を確認してください。");
                SaveChoice(c,t,work,release,evidence.Trim());Store.Exec(c,"UPDATE Job SET state='complete',phase='committed',error=NULL,updatedUtc=$now WHERE id=$id",t,("$id",job),("$now",Store.Now()));Tags.Audit(c,t,"release-update",job,new{work,release,artifact,installation,root,retainedOlderInstallations=true,automaticSaveTransfer=false});t.Commit();
            }finally{store.Mutation.Release();}
            Boundary?.Invoke("update-committed");return installation;
        }
        catch(Exception e){if(job!=null)await Phase(job,e is UpdateChangedException?"needs-review":e is OperationCanceledException?"interrupted":"failed","retry-required",e.Message);throw;}
        finally{gate.Release();}
    }
    public async Task Recover(CancellationToken ct=default)
    {
        await store.Mutation.WaitAsync(ct);try{using var c=store.Open();Store.Exec(c,"UPDATE Job SET state='interrupted',error='版の更新が中断しました。保管物・配置・以前の推奨版を確認して再試行できます。',updatedUtc=$now WHERE kind='release-update' AND state='running'",null,("$now",Store.Now()));}finally{store.Mutation.Release();}
    }
    public async Task<string> Retry(string job,string password="",CancellationToken ct=default)
    {
        using var c=store.Open();string json=Store.Scalar(c,"SELECT manifest FROM Job WHERE id=$id AND kind='release-update'",null,("$id",job)) as string??throw new InvalidDataException("版の更新記録がありません。");var request=JsonSerializer.Deserialize<ReleaseUpdateRequest>(json)!;return await InstallUpdate(request.WorkId,request.ReleaseId,request.ArtifactId,request.Evidence,password,ct);
    }
}
