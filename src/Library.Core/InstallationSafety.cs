using System.Text.Json;

namespace Library.Core;

public sealed class InstallationSafety(Store store)
{
    public record ExecutableOptions(string[] Candidates,string? Suggested);
    public ExecutableOptions GetExecutableOptions(string installationId)
    {
        using var c=store.Open();
        var install=Store.Read(c,"SELECT i.root,m.manifest FROM Installation i JOIN Materialization m ON m.artifactId=i.artifactId WHERE i.id=$id",r=>(Root:r.GetString(0),Manifest:r.GetString(1)),null,("$id",installationId)).Single();
        return Options(install.Root,JsonSerializer.Deserialize<FileProof[]>(install.Manifest)!);
    }
    static ExecutableOptions Options(string root,FileProof[] manifest)
    {
        var candidates=manifest.Where(f=>Path.GetExtension(f.Path).Equals(".exe",StringComparison.OrdinalIgnoreCase)).Select(f=>Path.GetFullPath(Path.Combine(root,Files.SafeRelative(f.Path)))).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        bool Helper(string path)
        {
            string relative=Path.GetRelativePath(root,path).Replace('\\','/'),name=Path.GetFileName(path);
            return System.Text.RegularExpressions.Regex.IsMatch(name,@"^(UnityCrashHandler(32|64)?|CrashReportClient|CrashHandler|unins\d*|uninstall|setup|install|dxsetup|vcredist.*|vc_redist.*|dotnet.*)\.exe$",System.Text.RegularExpressions.RegexOptions.IgnoreCase|System.Text.RegularExpressions.RegexOptions.CultureInvariant)
                ||relative.Split('/').SkipLast(1).Any(p=>p.Equals("_CommonRedist",StringComparison.OrdinalIgnoreCase)||p.Equals("redist",StringComparison.OrdinalIgnoreCase)||p.Equals("__Installer",StringComparison.OrdinalIgnoreCase));
        }
        var primary=candidates.Where(p=>!Helper(p)).ToArray();
        return new(candidates,primary.Length==1?primary[0]:null);
    }
    public async Task<string> Bind(string releaseId,string artifactId,string root,string evidence,CancellationToken ct=default)
    {
        if(string.IsNullOrWhiteSpace(evidence))throw new ArgumentException("版と配置の対応を確定した根拠を入力してください。");
        root=Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));await store.Mutation.WaitAsync(ct);
        try
        {
            using var c=store.Open();
            if(Store.Scalar(c,"SELECT ra.releaseId FROM ReleaseArtifact ra JOIN Release r ON r.id=ra.releaseId JOIN Work w ON w.id=r.workId WHERE ra.releaseId=$r AND ra.artifactId=$a AND w.kind IN('game','mixed')",null,("$r",releaseId),("$a",artifactId))==null)throw new InvalidOperationException("この版と保管物の対応がありません。");
            var existing=Store.Read(c,"SELECT id,releaseId FROM Installation WHERE artifactId=$a AND root=$root COLLATE NOCASE",r=>(Id:r.GetString(0),Release:r.GetString(1)),null,("$a",artifactId),("$root",root)).SingleOrDefault();
            string directoryKey=FolderIdentity.Key(root);
            if(existing.Id==null)
            {
                var sameDirectory=Store.Read(c,"SELECT id,releaseId,root FROM Installation WHERE artifactId=$a",r=>(Id:r.GetString(0),Release:r.GetString(1),Root:r.GetString(2)),null,("$a",artifactId)).Where(i=>Directory.Exists(i.Root)&&FolderIdentity.Key(i.Root)==directoryKey).ToArray();
                if(sameDirectory.Length>1)throw new InvalidDataException("同じ物理配置に複数の登録があります。IDとセーブ対応を保持して確認を保留しました。");
                if(sameDirectory.Length==1)existing=(sameDirectory[0].Id,sameDirectory[0].Release);
            }
            if(existing.Id!=null&&existing.Release!=releaseId)throw new InvalidOperationException("この所在は別の版へ登録済みです。その配置とセーブ対応を保持しています。選択した版には別の所在を指定してください。");
            var materialization=Store.Read(c,"SELECT root,state,manifest FROM Materialization WHERE artifactId=$a",r=>(Root:r.GetString(0),State:r.GetString(1),Manifest:r.GetString(2)),null,("$a",artifactId)).Single();
            if(materialization.State!="complete")throw new InvalidDataException("保管物を検証・展開してから配置を登録してください。");
            var manifest=JsonSerializer.Deserialize<FileProof[]>(materialization.Manifest)!;
            var mutable=existing.Id==null?Array.Empty<string>():Store.Read(c,"SELECT relativePaths FROM SaveProfile WHERE installationId=$i",r=>JsonSerializer.Deserialize<string[]>(r.GetString(0))!,null,("$i",existing.Id)).SelectMany(p=>p).Select(Files.SafeRelative).ToArray();
            bool Mutable(string p)=>mutable.Any(m=>p.Equals(m,StringComparison.OrdinalIgnoreCase)||p.StartsWith(m+"/",StringComparison.OrdinalIgnoreCase));
            var immutable=manifest.Where(f=>!Mutable(f.Path)).ToArray();
            var actual=(await Files.Inventory(root,ct)).Where(f=>!Mutable(f.Path)).ToArray();
            if(immutable.Length!=actual.Length||immutable.Any(f=>!actual.Any(a=>a.Path.Equals(f.Path,StringComparison.OrdinalIgnoreCase)&&a.Bytes==f.Bytes&&a.Sha256==f.Sha256)))throw new InvalidDataException("指定した所在の本体が登録した保管物と一致しません。既存ファイルを保持して再確認してください。");
            using var protection=new Files.ReadProtection(actual.Select(f=>Path.Combine(root,Files.SafeRelative(f.Path))).ToArray(),ct);
            await Files.Verify(root,immutable,ct);
            var finalActual=(await Files.Inventory(root,ct)).Where(f=>!Mutable(f.Path)).ToArray();
            if(FolderIdentity.Key(root)!=directoryKey||finalActual.Length!=immutable.Length||immutable.Any(f=>!finalActual.Any(a=>a.Path.Equals(f.Path,StringComparison.OrdinalIgnoreCase)&&a.Bytes==f.Bytes&&a.Sha256==f.Sha256)))throw new IOException("配置の確認中に本体が変わりました。対応は保存していません。");
            bool managed=string.Equals(root,materialization.Root,StringComparison.OrdinalIgnoreCase)&&(Store.Scalar(c,"SELECT format FROM Artifact WHERE id=$a",null,("$a",artifactId)) as string)!="folder";
            string id=existing.Id??Store.Id();using var t=c.BeginTransaction();
            if(existing.Id==null)Store.Exec(c,"INSERT INTO Installation VALUES($id,$r,$a,$root,NULL,'available',$managed)",t,("$id",id),("$r",releaseId),("$a",artifactId),("$root",root),("$managed",managed?1:0));
            else Store.Exec(c,"UPDATE Installation SET state='available' WHERE id=$id",t,("$id",id));
            if((Store.Scalar(c,"SELECT format FROM Artifact WHERE id=$a",t,("$a",artifactId)) as string)=="folder")
            {
                string work=Store.WorkId(c,(string)Store.Scalar(c,"SELECT workId FROM Release WHERE id=$r",t,("$r",releaseId))!,t);
                Store.Exec(c,"INSERT INTO FolderBinding VALUES($id,$key,$w,$i,$a,$root,$mutable,$now) ON CONFLICT(directoryKey,artifactId) DO UPDATE SET workId=excluded.workId,installationId=excluded.installationId,root=excluded.root,mutablePaths=excluded.mutablePaths,observedUtc=excluded.observedUtc",t,("$id",Store.Id()),("$key",directoryKey),("$w",work),("$i",id),("$a",artifactId),("$root",root),("$mutable",JsonSerializer.Serialize(mutable)),("$now",Store.Now()));
            }
            Tags.Audit(c,t,"installation-association",id,new{releaseId,artifactId,root,evidence,rule="explicit-release-and-verified-payload-v1"});t.Commit();return id;
        }
        finally{store.Mutation.Release();}
    }
    public async Task<string> Verify(string installationId, string? chosenExecutable = null, CancellationToken ct = default)
    {
        using var c = store.Open();
        var installation = Store.Read(c, "SELECT root,executable,artifactId,state FROM Installation WHERE id=$id", r => (Root:r.GetString(0), Exe:r.IsDBNull(1)?null:r.GetString(1), Artifact:r.GetString(2), State:r.GetString(3)), null, ("$id",installationId)).Single();
        if (installation.State != "available") throw new InvalidDataException("配置は不在または変更されています。所在と内容を再登録して確認してください。");
        var manifest = JsonSerializer.Deserialize<FileProof[]>(Store.Scalar(c,"SELECT manifest FROM Materialization WHERE artifactId=$a",null,("$a",installation.Artifact)) as string ?? throw new InvalidDataException("配置の内容証拠がありません。再登録してください。"))!;
        string exe = Path.GetFullPath(chosenExecutable ?? installation.Exe ?? Options(installation.Root,manifest).Suggested ?? throw new InvalidOperationException("起動対象を選択してください。"));
        if(!Path.GetExtension(exe).Equals(".exe",StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("登録済みのEXEを起動対象に選択してください。");
        string relative = Files.SafeRelative(Path.GetRelativePath(installation.Root, exe));
        var executable = manifest.SingleOrDefault(f=>f.Path.Equals(relative,StringComparison.OrdinalIgnoreCase)) ?? throw new InvalidDataException("選択した実行ファイルは登録時の構成にありません。再登録して確認してください。");
        var mutable = Store.Read(c,"SELECT relativePaths FROM SaveProfile WHERE installationId=$id",r=>JsonSerializer.Deserialize<string[]>(r.GetString(0))!,null,("$id",installationId)).SelectMany(p=>p).Select(Files.SafeRelative).ToArray();
        var immutable = manifest.Where(f=>!mutable.Any(p=>f.Path.Equals(p,StringComparison.OrdinalIgnoreCase)||f.Path.StartsWith(p+"/",StringComparison.OrdinalIgnoreCase))).Append(executable).DistinctBy(f=>f.Path,StringComparer.OrdinalIgnoreCase).ToArray();
        var actual=(await Files.Inventory(installation.Root,ct)).Where(f=>!mutable.Any(p=>f.Path.Equals(p,StringComparison.OrdinalIgnoreCase)||f.Path.StartsWith(p+"/",StringComparison.OrdinalIgnoreCase))||f.Path.Equals(relative,StringComparison.OrdinalIgnoreCase)).ToArray();
        if(actual.Length!=immutable.Length||immutable.Any(f=>!actual.Any(a=>a.Path.Equals(f.Path,StringComparison.OrdinalIgnoreCase)&&a.Bytes==f.Bytes&&a.Sha256==f.Sha256)))throw new InvalidDataException("配置の本体に追加・変更・不足があります。再登録して確認するまで起動しません。");
        return exe;
    }
    public async Task<string> ChooseExecutable(string id, string path, CancellationToken ct = default)
    {
        await store.Mutation.WaitAsync(ct);
        try { string verified = await Verify(id,path,ct);ct.ThrowIfCancellationRequested();using var c=store.Open();Store.Exec(c,"UPDATE Installation SET executable=$exe WHERE id=$id",null,("$exe",verified),("$id",id));return verified; }
        finally { store.Mutation.Release(); }
    }
}
