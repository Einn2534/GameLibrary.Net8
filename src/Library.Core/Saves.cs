using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace Library.Core;

public record SaveProfileRow(string Id,string ReleaseId,string InstallationId,string Root,string[] Paths,bool Confirmed);
public record SaveGenerationRow(string Id,string ProfileId,string Root,FileProof[] Files,string State,string CreatedUtc,string PayloadHash,string[] ProfilePaths);

public sealed class Saves(Store store)
{
    record Journal(string ProfileId,string GenerationId,string PayloadHash,string[] Paths,FileProof[] Files,string TargetRoot,string? BeforeGeneration=null,string? ScratchRoot=null,FileProof[]? ScratchFiles=null);
    public Action<string>? Boundary { get; set; }
    public SaveProfileRow[] Profiles(string installation)
    {
        using var c=store.Open();return Store.Read(c,"SELECT p.id,p.releaseId,p.installationId,i.root,p.relativePaths,p.compatibilityConfirmed FROM SaveProfile p JOIN Installation i ON i.id=p.installationId WHERE p.installationId=$id",r=>new SaveProfileRow(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3),JsonSerializer.Deserialize<string[]>(r.GetString(4))!,r.GetBoolean(5)),null,("$id",installation)).ToArray();
    }
    SaveProfileRow Profile(string id)
    {
        using var c=store.Open();return Store.Read(c,"SELECT p.id,p.releaseId,p.installationId,i.root,p.relativePaths,p.compatibilityConfirmed FROM SaveProfile p JOIN Installation i ON i.id=p.installationId WHERE p.id=$id",r=>new SaveProfileRow(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3),JsonSerializer.Deserialize<string[]>(r.GetString(4))!,r.GetBoolean(5)),null,("$id",id)).Single();
    }
    public SaveGenerationRow[] Generations(string? profile=null)
    {
        using var c=store.Open();return Store.Read(c,"SELECT id,profileId,root,manifest,state,createdUtc,payloadHash,profilePaths FROM SaveGeneration WHERE $profile IS NULL OR profileId=$profile ORDER BY createdUtc DESC",r=>new SaveGenerationRow(r.GetString(0),r.GetString(1),r.GetString(2),JsonSerializer.Deserialize<FileProof[]>(r.GetString(3))!,r.GetString(4),r.GetString(5),r.GetString(6),JsonSerializer.Deserialize<string[]>(r.GetString(7))!),null,("$profile",profile)).ToArray();
    }
    public async Task<string> Configure(string installation,string[] relativePaths,bool confirmed,string evidence,CancellationToken ct=default)
    {
        if(string.IsNullOrWhiteSpace(evidence))throw new ArgumentException("セーブ対象を指定した根拠を入力してください。");
        var paths=relativePaths.Where(p=>!string.IsNullOrWhiteSpace(p)).Select(p=>Files.SafeRelative(p.Trim())).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if(paths.Length==0||paths.Length>100||paths.Any(p=>Path.GetExtension(p).Equals(".exe",StringComparison.OrdinalIgnoreCase)||Path.GetExtension(p).Equals(".dll",StringComparison.OrdinalIgnoreCase)))throw new ArgumentException("セーブの相対ファイル/フォルダーを1〜100件指定してください。実行ファイルは対象にできません。");
        using var publication=await store.ProtectPublication(ct);await store.Mutation.WaitAsync(ct);
        try
        {
            using var c=store.Open();var install=Store.Read(c,"SELECT releaseId,root,executable FROM Installation WHERE id=$id",r=>(Release:r.GetString(0),Root:r.GetString(1),Exe:r.IsDBNull(2)?null:r.GetString(2)),null,("$id",installation)).Single();
            Files.RejectLinks(install.Root);foreach(var path in paths)Files.RejectLinkAncestors(Path.Combine(install.Root,path));
            if(install.Exe!=null&&Contains(Path.GetRelativePath(install.Root,install.Exe).Replace('\\','/'),paths))throw new InvalidDataException("起動対象を含む範囲はセーブ対象にできません。");
            var manifest=JsonSerializer.Deserialize<FileProof[]>(Store.Scalar(c,"SELECT mat.manifest FROM Installation i JOIN Materialization mat ON mat.artifactId=i.artifactId WHERE i.id=$id",null,("$id",installation)) as string??"[]")!;
            if(manifest.Any(f=>(Files.Kind(f.Path)=="exe"||Path.GetExtension(f.Path).Equals(".dll",StringComparison.OrdinalIgnoreCase))&&Contains(f.Path,paths)))throw new InvalidDataException("ゲームの実行ファイルを含む範囲はセーブ対象にできません。");
            var profiles=Profiles(installation);if(profiles.Length>1)throw new InvalidOperationException("複数のセーブ設定があります。既存設定を確認してください。");string id=profiles.SingleOrDefault()?.Id??Store.Id();
            using var t=c.BeginTransaction();Store.Exec(c,"INSERT INTO SaveProfile VALUES($id,$r,$i,$paths,$confirmed) ON CONFLICT(id) DO UPDATE SET relativePaths=excluded.relativePaths,compatibilityConfirmed=excluded.compatibilityConfirmed",t,("$id",id),("$r",install.Release),("$i",installation),("$paths",JsonSerializer.Serialize(paths)),("$confirmed",confirmed));
            Tags.Audit(c,t,"save-profile",id,new{installation,paths,confirmed,evidence});t.Commit();return id;
        }
        finally{store.Mutation.Release();publication.Dispose();}
    }
    public async Task<string> Backup(string profile,CancellationToken ct=default)
    {
        using var publication=await store.ProtectPublication(ct);await store.Mutation.WaitAsync(ct);try{await RecoverCore(ct);return await BackupCore(Profile(profile),ct);}finally{store.Mutation.Release();publication.Dispose();}
    }
    internal async Task<string> BackupLocked(string profile,CancellationToken ct){await RecoverCore(ct);return await BackupCore(Profile(profile),ct);}
    internal async Task<bool> HasFilesLocked(string profile,CancellationToken ct)=>(await SelectedFiles(Profile(profile),ct)).Length>0;
    async Task<string> BackupCore(SaveProfileRow profile,CancellationToken ct)
    {
        using(var c=store.Open())if(Convert.ToInt32(Store.Scalar(c,"SELECT COUNT(*) FROM Job WHERE kind='save-backup' AND target=$id AND state!='complete' AND phase IN('save-verified','save-published')",null,("$id",profile.Id)))>0)throw new InvalidDataException("検証済みセーブ世代の復旧が保留されています。ジョブの理由を確認してください。");
        string payload=await Payload(profile,ct);var files=await SelectedFiles(profile,ct);
        if(files.Length==0)throw new FileNotFoundException("設定したセーブ対象にファイルがありません。対象パスを確認してください。");
        string generation=Store.Id(),output=Path.Combine(store.Root,"saves",generation),stage=Path.Combine(store.Root,"saves",".staging",generation);Files.RejectLinkAncestors(stage);Directory.CreateDirectory(stage);
        var journal=new Journal(profile.Id,generation,payload,profile.Paths,files,profile.Root);string job=Begin("save-backup",profile.Id,stage,output,journal);
        try
        {
            Boundary?.Invoke("save-copying");foreach(var f in files)await Copy(profile.Root,stage,f,ct);
            await Files.Verify(stage,files,ct);await Files.Verify(profile.Root,files,ct);
            Phase(job,"save-verified",journal);Boundary?.Invoke("save-verified");ct.ThrowIfCancellationRequested();
            await Files.Verify(stage,files,ct);Files.RejectLinkAncestors(stage);Files.RejectLinkAncestors(output);Directory.Move(stage,output);Phase(job,"save-published",journal);Boundary?.Invoke("save-published");
            using var protection=Files.ProtectManifest(output,files,ct);await Files.Verify(output,files,ct);
            CommitBackup(job,output,journal);Boundary?.Invoke("save-committed");return generation;
        }
        catch(Exception e){Fail(job,e);throw;}
    }
    public async Task ConfirmCompatibility(string generation,string targetProfile,string evidence,CancellationToken ct=default)
    {
        if(string.IsNullOrWhiteSpace(evidence))throw new ArgumentException("セーブ互換性の確認根拠を入力してください。");
        using var publication=await store.ProtectPublication(ct);await store.Mutation.WaitAsync(ct);
        try
        {
            var source=Generations().Single(g=>g.Id==generation);var target=Profile(targetProfile);await VerifyGeneration(source,ct);CheckPaths(source,target);string payload=await Payload(target,ct);
            using var c=store.Open();using var t=c.BeginTransaction();Store.Exec(c,"INSERT INTO SaveCompatibility VALUES($source,$target,$payload,$evidence,$now) ON CONFLICT(sourceProfileId,targetProfileId,targetPayloadHash) DO UPDATE SET evidence=excluded.evidence,createdUtc=excluded.createdUtc",t,("$source",source.ProfileId),("$target",target.Id),("$payload",payload),("$evidence",evidence),("$now",Store.Now()));
            Tags.Audit(c,t,"save-compatibility",generation,new{targetProfile,payload,evidence});t.Commit();
        }
        finally{store.Mutation.Release();publication.Dispose();}
    }
    public async Task Restore(string generation,string targetProfile,CancellationToken ct=default)
    {
        using var publication=await store.ProtectPublication(ct);await store.Mutation.WaitAsync(ct);
        try
        {
            await RecoverCore(ct);string targetKey=generation+"|"+targetProfile;
            using(var c=store.Open())
                if(Convert.ToInt32(Store.Scalar(c,"SELECT COUNT(*) FROM Job WHERE kind='save-restore' AND target=$key AND state!='complete' AND phase IN('save-restore-verified','save-restore-published')",null,("$key",targetKey)))>0)throw new InvalidDataException("復元の途中状態が保留されています。現在のセーブを保持してジョブの理由を確認してください。");
            var source=Generations().Single(g=>g.Id==generation);var target=Profile(targetProfile);await VerifyGeneration(source,ct);CheckPaths(source,target);string payload=await Payload(target,ct);
            using(var c=store.Open())
            {
                bool same=source.ProfileId==target.Id&&target.Confirmed&&source.PayloadHash.Length>0&&source.PayloadHash==payload;
                bool explicitCompatibility=Convert.ToInt32(Store.Scalar(c,"SELECT COUNT(*) FROM SaveCompatibility WHERE sourceProfileId=$s AND targetProfileId=$t AND targetPayloadHash=$p",null,("$s",source.ProfileId),("$t",target.Id),("$p",payload)))>0;
                if(!same&&!explicitCompatibility)throw new InvalidOperationException("このセーブ世代と対象配置の互換性が未確認です。版と対象を比較し、根拠付きで互換性を確定してください。");
            }
            var before=await SelectedFiles(target,ct);
            if(before.Length==source.Files.Length&&before.All(f=>source.Files.Any(n=>n.Path.Equals(f.Path,StringComparison.OrdinalIgnoreCase)&&Same(f,n))))return;
            string? beforeGeneration=before.Length==0?null:await BackupCore(target,ct);
            string scratch=Path.Combine(target.Root,".GameLibrary-save-write-"+Store.Id());Files.RejectLinkAncestors(scratch);if(Directory.Exists(scratch)||File.Exists(scratch))throw new IOException("セーブ復元の作業先が既に存在します。");
            var journal=new Journal(target.Id,generation,payload,target.Paths,source.Files,target.Root,beforeGeneration,scratch);
            string stage=Path.Combine(store.Root,"saves",".restore-staging",Store.Id());Files.RejectLinkAncestors(stage);Directory.CreateDirectory(stage);
            string job=Begin("save-restore",targetKey,stage,target.Root,journal);
            try
            {
                foreach(var f in source.Files)await Copy(source.Root,stage,f,ct);await Files.Verify(stage,source.Files,ct);
                Phase(job,"save-restore-verified",journal);Boundary?.Invoke("save-restore-verified");ct.ThrowIfCancellationRequested();
                journal=await PublishRestore(job,stage,journal,ct);Phase(job,"save-restore-published",journal);Boundary?.Invoke("save-restore-published");
                using var protection=Files.ProtectManifest(journal.TargetRoot,journal.Files,ct);await Files.Verify(journal.TargetRoot,journal.Files,ct);
                Complete(job);Boundary?.Invoke("save-restore-committed");
            }
            catch(Exception e){Fail(job,e);throw;}
        }
        finally{store.Mutation.Release();publication.Dispose();}
    }
    public Task Verify(string generation,CancellationToken ct=default)=>VerifyGeneration(Generations().Single(g=>g.Id==generation),ct);
    static async Task VerifyGeneration(SaveGenerationRow source,CancellationToken ct)
    {
        if(source.State!="complete"||source.Files.Length==0||source.Files.Select(f=>Files.SafeRelative(f.Path)).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=source.Files.Length)throw new InvalidDataException("未完了または構成が不正なセーブ世代です。");await Files.Verify(source.Root,source.Files,ct);
    }
    static void CheckPaths(SaveGenerationRow source,SaveProfileRow target)
    {
        if(source.ProfilePaths.Length==0||!source.ProfilePaths.Order(StringComparer.OrdinalIgnoreCase).SequenceEqual(target.Paths.Order(StringComparer.OrdinalIgnoreCase),StringComparer.OrdinalIgnoreCase)||source.Files.Any(f=>!Contains(Files.SafeRelative(f.Path),target.Paths)))throw new InvalidDataException("世代の対象パスと現在のセーブ設定が異なります。設定を照合してください。");
    }
    static bool Contains(string path,string[] selected)=>selected.Any(p=>path.Equals(p,StringComparison.OrdinalIgnoreCase)||path.StartsWith(p.TrimEnd('/')+"/",StringComparison.OrdinalIgnoreCase));
    async Task<FileProof[]> SelectedFiles(SaveProfileRow profile,CancellationToken ct)
    {
        var result=new List<FileProof>();Files.RejectLinks(profile.Root);
        foreach(string relative in profile.Paths.Select(Files.SafeRelative))
        {
            string path=Path.Combine(profile.Root,relative);
            if(Directory.Exists(path))result.AddRange((await Files.Inventory(path,ct)).Select(f=>f with{Path=relative+"/"+f.Path}));
            else if(File.Exists(path))result.Add(new(relative,new FileInfo(path).Length,await Files.Hash(path,ct)));
        }
        return result.DistinctBy(f=>f.Path,StringComparer.OrdinalIgnoreCase).OrderBy(f=>f.Path,StringComparer.Ordinal).ToArray();
    }
    async Task<string> Payload(SaveProfileRow profile,CancellationToken ct,Journal? restore=null)
    {
        using var c=store.Open();var install=Store.Read(c,"SELECT i.artifactId,i.state,i.executable,mat.manifest FROM Installation i JOIN Materialization mat ON mat.artifactId=i.artifactId WHERE i.id=$id AND i.releaseId=$release",r=>(Artifact:r.GetString(0),State:r.GetString(1),Exe:r.IsDBNull(2)?null:r.GetString(2),Manifest:r.GetString(3)),null,("$id",profile.InstallationId),("$release",profile.ReleaseId)).Single();
        if(install.State!="available")throw new InvalidDataException("配置が不在または変更されています。内容と所在を確認して再登録してください。");
        var all=JsonSerializer.Deserialize<FileProof[]>(install.Manifest)!;var files=all.Where(f=>!Contains(f.Path,profile.Paths)).ToArray();
        if(files.Length==0||install.Exe!=null&&Contains(Files.SafeRelative(Path.GetRelativePath(profile.Root,install.Exe)),profile.Paths))throw new InvalidDataException("セーブ対象がゲーム本体を含んでいます。対象を限定してください。");
        var actual=(await Files.Inventory(profile.Root,ct)).Where(f=>!Contains(f.Path,profile.Paths)).ToArray();
        if(restore?.ScratchRoot!=null)
        {
            string prefix=Files.SafeRelative(Path.GetRelativePath(profile.Root,restore.ScratchRoot));
            var owned=(restore.ScratchFiles??[]).Select(f=>prefix+"/"+Files.SafeRelative(f.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            actual=actual.Where(f=>!owned.Contains(f.Path)).ToArray();
        }
        if(actual.Length!=files.Length||files.Any(f=>!actual.Any(a=>a.Path.Equals(f.Path,StringComparison.OrdinalIgnoreCase)&&Same(f,a))))throw new InvalidDataException("ゲーム本体の追加・変更・不足を検出しました。互換性を再確認するまでセーブを復元しません。");
        return Files.InventoryHash(files);
    }
    static async Task Copy(string sourceRoot,string targetRoot,FileProof proof,CancellationToken ct,string? targetRelative=null)
    {
        string source=Path.Combine(sourceRoot,Files.SafeRelative(proof.Path)),target=Path.Combine(targetRoot,Files.SafeRelative(targetRelative??proof.Path));Files.RejectLinkAncestors(source);Files.RejectLinkAncestors(target);Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        await using(var input=new FileStream(source,FileMode.Open,FileAccess.Read,FileShare.Read,131072,true))await using(var output=new FileStream(target,FileMode.CreateNew,FileAccess.Write,FileShare.None,131072,true)){await input.CopyToAsync(output,ct);output.Flush(true);}
        await Files.Verify(targetRoot,[proof with{Path=targetRelative??proof.Path}],ct);
    }
    async Task<Journal> PublishRestore(string job,string stage,Journal journal,CancellationToken ct)
    {
        var profile=Profile(journal.ProfileId);if(!string.Equals(profile.Root,journal.TargetRoot,StringComparison.OrdinalIgnoreCase)||await Payload(profile,ct,journal)!=journal.PayloadHash)throw new InvalidDataException("復元対象の配置または本体が変更されています。現在のファイルを保持して保留します。");
        if(!profile.Paths.Order(StringComparer.OrdinalIgnoreCase).SequenceEqual(journal.Paths.Order(StringComparer.OrdinalIgnoreCase),StringComparer.OrdinalIgnoreCase))throw new InvalidDataException("復元中にセーブ設定が変更されました。");
        FileProof[] before=[];
        if(journal.BeforeGeneration!=null){var previous=Generations(profile.Id).Single(g=>g.Id==journal.BeforeGeneration);await VerifyGeneration(previous,ct);before=previous.Files;}
        await Files.Verify(stage,journal.Files,ct);Files.RejectLinks(profile.Root);
        var current=await SelectedFiles(profile,ct);
        foreach(var f in before.Where(f=>journal.Files.Any(n=>n.Path.Equals(f.Path,StringComparison.OrdinalIgnoreCase))))
            if(!current.Any(n=>n.Path.Equals(f.Path,StringComparison.OrdinalIgnoreCase)))throw new InvalidDataException("バックアップ後にセーブが外部削除されています。復元を保留します: "+f.Path);
        foreach(var f in current)
        {
            var expected=journal.Files.SingleOrDefault(n=>n.Path.Equals(f.Path,StringComparison.OrdinalIgnoreCase));var previous=before.SingleOrDefault(n=>n.Path.Equals(f.Path,StringComparison.OrdinalIgnoreCase));
            if(!(expected!=null&&Same(f,expected))&&!(previous!=null&&Same(f,previous)))throw new InvalidDataException("バックアップ後にセーブが変更されています。上書きしません: "+f.Path);
        }
        foreach(var f in journal.Files)
        {
            ct.ThrowIfCancellationRequested();string destination=Path.Combine(profile.Root,Files.SafeRelative(f.Path));Files.RejectLinkAncestors(destination);
            if(File.Exists(destination)&&new FileInfo(destination).Length==f.Bytes&&await Files.Hash(destination,ct)==f.Sha256)continue;
            var previous=before.SingleOrDefault(n=>n.Path.Equals(f.Path,StringComparison.OrdinalIgnoreCase));
            if(File.Exists(destination)&&(previous==null||new FileInfo(destination).Length!=previous.Bytes||await Files.Hash(destination,ct)!=previous.Sha256))throw new InvalidDataException("復元直前にセーブが変更されています: "+f.Path);
            string scratch=journal.ScratchRoot??throw new InvalidDataException("復元の作業先記録がありません。");
            if(!Path.GetFullPath(scratch).StartsWith(Path.GetFullPath(profile.Root).TrimEnd(Path.DirectorySeparatorChar)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)||!Path.GetFileName(scratch).StartsWith(".GameLibrary-save-write-",StringComparison.Ordinal)||Contains(Path.GetRelativePath(profile.Root,scratch).Replace('\\','/'),profile.Paths))throw new InvalidDataException("復元の作業先が対象と競合しています。");
            Files.RejectLinkAncestors(scratch);string temporary=Path.Combine(scratch,Store.Id()+".tmp");
            journal=journal with{ScratchFiles=(journal.ScratchFiles??[]).Append(f with{Path=Path.GetFileName(temporary)}).ToArray()};Phase(job,"save-restore-verified",journal);
            await Copy(stage,scratch,f,ct,Path.GetFileName(temporary));
            Files.RejectLinkAncestors(destination);
            if(File.Exists(destination)&&(previous==null||new FileInfo(destination).Length!=previous.Bytes||await Files.Hash(destination,ct)!=previous.Sha256))throw new InvalidDataException("公開直前にセーブが変更されています。元ファイルを保持します: "+f.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);Files.RejectLinkAncestors(destination);File.Move(temporary,destination,true);Boundary?.Invoke("save-restore-file");
        }
        foreach(var f in before.Where(f=>!journal.Files.Any(n=>n.Path.Equals(f.Path,StringComparison.OrdinalIgnoreCase))))
        {
            ct.ThrowIfCancellationRequested();string path=Path.Combine(profile.Root,Files.SafeRelative(f.Path));Files.RejectLinkAncestors(path);if(!File.Exists(path))continue;
            if(new FileInfo(path).Length!=f.Bytes||await Files.Hash(path,ct)!=f.Sha256)throw new InvalidDataException("削除対象のセーブが変更されています。保持します: "+f.Path);File.Delete(path);Boundary?.Invoke("save-restore-file");
        }
        await Files.Verify(profile.Root,journal.Files,ct);
        if(journal.ScratchRoot!=null&&Directory.Exists(journal.ScratchRoot))
        {
            Files.RejectLinks(journal.ScratchRoot);
            var owned=(journal.ScratchFiles??[]).ToDictionary(f=>f.Path,StringComparer.OrdinalIgnoreCase);
            foreach(string path in Directory.EnumerateFiles(journal.ScratchRoot))
            {
                if(!owned.TryGetValue(Path.GetFileName(path),out var expected))throw new InvalidDataException("セーブ復元作業先に不明なファイルがあります。保持します。");
                var actual=new FileProof(expected.Path,new FileInfo(path).Length,await Files.Hash(path,ct));
                if(!Same(actual,expected))
                {
                    string receipt=Path.Combine(store.Root,"recovery","save-scratch-"+Store.Id());await Copy(journal.ScratchRoot,receipt,actual,ct);
                    using var c=store.Open();using var t=c.BeginTransaction();Tags.Audit(c,t,"save-scratch-retained",job,new{source=path,receipt,actual});t.Commit();
                    if(new FileInfo(path).Length!=actual.Bytes||await Files.Hash(path,ct)!=actual.Sha256)throw new InvalidDataException("作業ファイルが変更されています。保持します。");
                }
                File.Delete(path);
            }
            if(Directory.EnumerateFileSystemEntries(journal.ScratchRoot).Any())throw new InvalidDataException("セーブ復元の作業先に不明な構成が残っています。");Directory.Delete(journal.ScratchRoot);
        }
        return journal;
    }
    static bool Same(FileProof a,FileProof b)=>a.Bytes==b.Bytes&&a.Sha256==b.Sha256;
    public async Task Recover(CancellationToken ct=default){using var publication=await store.ProtectPublication(ct);await store.Mutation.WaitAsync(ct);try{await RecoverCore(ct);}finally{store.Mutation.Release();publication.Dispose();}}
    async Task RecoverCore(CancellationToken ct)
    {
        using var c=store.Open();var jobs=Store.Read(c,"SELECT id,kind,stagePath,outputPath,manifest FROM Job WHERE kind IN('save-backup','save-restore') AND state!='complete' AND phase IN('save-verified','save-published','save-restore-verified','save-restore-published')",r=>(Id:r.GetString(0),Kind:r.GetString(1),Stage:r.GetString(2),Output:r.GetString(3),Json:r.GetString(4)));
        foreach(var job in jobs)
        {
            try
            {
                var journal=JsonSerializer.Deserialize<Journal>(job.Json)!;
                if(job.Kind=="save-backup")
                {
                    if(!Directory.Exists(job.Output)){await Files.Verify(job.Stage,journal.Files,ct);Files.RejectLinkAncestors(job.Output);Directory.Move(job.Stage,job.Output);}
                    using var protection=Files.ProtectManifest(job.Output,journal.Files,ct);await Files.Verify(job.Output,journal.Files,ct);CommitBackup(job.Id,job.Output,journal);
                }
                else{await PublishRestore(job.Id,job.Stage,journal,ct);using var protection=Files.ProtectManifest(journal.TargetRoot,journal.Files,ct);await Files.Verify(journal.TargetRoot,journal.Files,ct);Complete(job.Id);}
            }
            catch(Exception e){Fail(job.Id,e);}
        }
        Store.Exec(c,"UPDATE Job SET state='interrupted',error='セーブ操作が中断しました。元ファイルとステージを保持しています。',updatedUtc=$now WHERE kind IN('save-backup','save-restore') AND state='running'",null,("$now",Store.Now()));
    }
    public async Task Retry(string jobId,CancellationToken ct=default)
    {
        await Recover(ct);using var c=store.Open();var job=Store.Read(c,"SELECT kind,state,manifest,phase FROM Job WHERE id=$id",r=>(Kind:r.GetString(0),State:r.GetString(1),Json:r.GetString(2),Phase:r.GetString(3)),null,("$id",jobId)).Single();if(job.State=="complete")return;
        if(job.Phase=="restore-review")throw new InvalidDataException("全体復旧前の途中操作です。復旧先の配置とセーブ対象を確認し、世代一覧から復元を指定してください。");var journal=JsonSerializer.Deserialize<Journal>(job.Json)!;
        if(job.Kind=="save-backup")await Backup(journal.ProfileId,ct);else if(job.Kind=="save-restore")await Restore(journal.GenerationId,journal.ProfileId,ct);else throw new ArgumentException("セーブのジョブを指定してください。");
    }
    string Begin(string kind,string target,string stage,string output,Journal journal)
    {
        using var c=store.Open();using var t=c.BeginTransaction();string id=Store.Scalar(c,"SELECT id FROM Job WHERE kind=$kind AND target=$target",t,("$kind",kind),("$target",target)) as string??Store.Id();
        var prior=Store.Read(c,"SELECT phase,stagePath,outputPath,manifest,error FROM Job WHERE id=$id",r=>new{Phase=r.GetString(0),Stage=r.IsDBNull(1)?null:r.GetString(1),Output=r.IsDBNull(2)?null:r.GetString(2),Manifest=r.IsDBNull(3)?null:r.GetString(3),Error=r.IsDBNull(4)?null:r.GetString(4)},t,("$id",id)).SingleOrDefault();if(prior!=null)Tags.Audit(c,t,"job-retry",id,prior);
        Store.Exec(c,"INSERT INTO Job(id,kind,target,state,phase,stagePath,outputPath,manifest,updatedUtc) VALUES($id,$kind,$target,'running','save-copying',$stage,$output,$json,$now) ON CONFLICT(kind,target) DO UPDATE SET state='running',phase='save-copying',stagePath=excluded.stagePath,outputPath=excluded.outputPath,manifest=excluded.manifest,error=NULL,updatedUtc=excluded.updatedUtc",t,("$id",id),("$kind",kind),("$target",target),("$stage",stage),("$output",output),("$json",JsonSerializer.Serialize(journal)),("$now",Store.Now()));t.Commit();return id;
    }
    void Phase(string id,string phase,Journal journal){using var c=store.Open();Store.Exec(c,"UPDATE Job SET phase=$p,manifest=$m,updatedUtc=$now WHERE id=$id",null,("$id",id),("$p",phase),("$m",JsonSerializer.Serialize(journal)),("$now",Store.Now()));}
    void CommitBackup(string job,string output,Journal journal)
    {
        using var c=store.Open();using var t=c.BeginTransaction();Store.Exec(c,"INSERT OR IGNORE INTO SaveGeneration(id,profileId,root,manifest,state,createdUtc,payloadHash,profilePaths) VALUES($id,$profile,$root,$files,'complete',$now,$payload,$paths)",t,("$id",journal.GenerationId),("$profile",journal.ProfileId),("$root",output),("$files",JsonSerializer.Serialize(journal.Files)),("$payload",journal.PayloadHash),("$paths",JsonSerializer.Serialize(journal.Paths)),("$now",Store.Now()));Store.Exec(c,"UPDATE Job SET state='complete',phase='save-committed',error=NULL,updatedUtc=$now WHERE id=$id",t,("$id",job),("$now",Store.Now()));t.Commit();
    }
    void Complete(string id){using var c=store.Open();Store.Exec(c,"UPDATE Job SET state='complete',phase='save-restore-committed',error=NULL,updatedUtc=$now WHERE id=$id",null,("$id",id),("$now",Store.Now()));}
    void Fail(string id,Exception e){using var c=store.Open();Store.Exec(c,"UPDATE Job SET state=$s,error=$e,updatedUtc=$now WHERE id=$id",null,("$id",id),("$s",e is OperationCanceledException?"cancelled":"failed"),("$e",e.Message),("$now",Store.Now()));}
}
