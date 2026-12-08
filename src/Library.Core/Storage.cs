using System.Text.Json;
using Microsoft.Data.Sqlite;
using System.Collections.Concurrent;

namespace Library.Core;

public record StorageInfo(string ArtifactId,string? ExpandedRoot,long ArchiveBytes,long ExpandedBytes,long SaveBytes,string[] RelatedWorks);

public sealed partial class Storage(Store store)
{
    internal record Saved(string Profile,string Generation);
    internal record DeleteJournal(string Artifact,string Root,string Quarantine,string DirectoryKey,FileProof[] Files,string ArchiveCopy,string ArchiveHash,long ArchiveBytes,Saved[] Saves,bool ConfirmedNoSaves,string? OperationId=null);
    record ReexpandJournal(string Artifact,string DeleteJob,string DeleteJson,string Root,Saved[] Saves,string[] RestoredProfiles);
    static readonly ConcurrentDictionary<string,SemaphoreSlim> restoreGates=new(StringComparer.OrdinalIgnoreCase);
    public Action<string>? Boundary { get; set; }
    public StorageInfo Info(string artifact)
    {
        using var c=store.Open();long bytes=Convert.ToInt64(Store.Scalar(c,"SELECT bytes FROM Artifact WHERE id=$id",null,("$id",artifact)));string? root=Store.Scalar(c,"SELECT root FROM Materialization WHERE artifactId=$id",null,("$id",artifact)) as string;
        long expanded=0;if(root!=null&&Directory.Exists(root)){Files.RejectLinks(root);expanded=Directory.EnumerateFiles(root,"*",SearchOption.AllDirectories).Sum(p=>new FileInfo(p).Length);}
        long saves=Store.Read(c,"SELECT g.manifest FROM SaveGeneration g JOIN SaveProfile p ON p.id=g.profileId JOIN Installation i ON i.id=p.installationId WHERE i.artifactId=$id AND g.state='complete'",r=>JsonSerializer.Deserialize<FileProof[]>(r.GetString(0))!,null,("$id",artifact)).SelectMany(f=>f).Sum(f=>f.Bytes);
        string[] related=Store.Read(c,"SELECT DISTINCT w.title FROM WorkArtifact wa JOIN CanonicalWork cw ON cw.id=wa.workId JOIN Work w ON w.id=cw.canonicalId WHERE wa.artifactId=$id",r=>r.GetString(0),null,("$id",artifact)).ToArray();return new(artifact,root,bytes,expanded,saves,related);
    }
    public async Task DeleteExpanded(string artifact,string selectedRoot,bool confirmedNoSaves=false,CancellationToken ct=default)
    {
        using var publication=await store.ProtectPublication(ct);await store.Mutation.WaitAsync(ct);string? job=null;
        try
        {
            await RecoverCore(ct);using var artifactUse=await store.ProtectArtifact(artifact,ct);using var c=store.Open();var current=Materialization(c,artifact);
            string root=Path.GetFullPath(selectedRoot);if(!string.Equals(root,Path.GetFullPath(current.Root),StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("選択した配置と現在の登録先が異なります。選択し直してください。");
            EnsureOwned(c,artifact,root);Files.RejectLinks(root);
            if(Convert.ToInt32(Store.Scalar(c,"SELECT COUNT(*) FROM Job WHERE kind='storage-delete' AND target=$id AND state!='complete' AND phase IN('delete-verified','delete-quarantined')",null,("$id",artifact)))>0)throw new InvalidDataException("削除の途中記録があります。現在のファイルを保持してジョブから再試行してください。");
            var installations=Store.Read(c,"SELECT id FROM Installation WHERE artifactId=$id AND root=$root",r=>r.GetString(0),null,("$id",artifact),("$root",root));var saves=new Saves(store);var profiles=installations.SelectMany(saves.Profiles).ToArray();
            if(installations.Count>0&&profiles.Length==0&&!confirmedNoSaves)throw new InvalidOperationException("セーブ対象を設定してください。セーブが無い場合は対象配置でその確認を指定してください。");
            if(profiles.Any(p=>!p.Confirmed))throw new InvalidOperationException("セーブ復元の対象・互換性を確認してから削除してください。");
            var files=await Files.Inventory(root,ct);var selected=profiles.SelectMany(p=>p.Paths).ToArray();var immutable=current.Files.Where(f=>!Selected(f.Path,selected)).ToArray();var actual=files.Where(f=>!Selected(f.Path,selected)).ToArray();
            if(immutable.Length!=actual.Length||immutable.Any(f=>!actual.Any(a=>a.Path.Equals(f.Path,StringComparison.OrdinalIgnoreCase)&&Same(f,a))))throw new InvalidDataException("追加・変更・不足したファイルがあります。セーブ対象または本体の変更を確認するまで削除しません。");
            string archive=await RetainArchive(c,artifact,root,ct);var a=Store.Read(c,"SELECT sha256,bytes FROM Artifact WHERE id=$id",r=>(Hash:r.GetString(0),Bytes:r.GetInt64(1)),null,("$id",artifact)).Single();
            var generations=new List<Saved>();foreach(var profile in profiles){if(!await saves.HasFilesLocked(profile.Id,ct)){if(confirmedNoSaves)continue;throw new InvalidOperationException("設定したセーブ対象にファイルがありません。対象またはセーブなしの確認を指定してください。");}string generation=await saves.BackupLocked(profile.Id,ct);generations.Add(new(profile.Id,generation));}
            foreach(var g in generations)await saves.Verify(g.Generation,ct);await Files.Verify(root,files,ct);
            var journal=new DeleteJournal(artifact,root,root+".GameLibrary-delete-"+Store.Id(),FolderIdentity.Key(root),files,archive,a.Hash,a.Bytes,generations.ToArray(),confirmedNoSaves,Store.Id());
            job=Begin("storage-delete",artifact,journal.Root,journal.Quarantine,JsonSerializer.Serialize(journal));Phase(job,"delete-verified");Boundary?.Invoke("delete-verified");ct.ThrowIfCancellationRequested();
            await PublishDelete(job,journal,ct);
        }
        catch(Exception e){if(job!=null)Fail(job,e);throw;}
        finally{store.Mutation.Release();publication.Dispose();}
    }
    static bool Selected(string path,string[] paths)=>paths.Any(p=>path.Equals(p,StringComparison.OrdinalIgnoreCase)||path.StartsWith(p.TrimEnd('/')+"/",StringComparison.OrdinalIgnoreCase));
    static bool Same(FileProof a,FileProof b)=>a.Bytes==b.Bytes&&a.Sha256==b.Sha256;
    static (string Root,FileProof[] Files) Materialization(SqliteConnection c,string artifact)=>Store.Read(c,"SELECT root,manifest FROM Materialization WHERE artifactId=$id",r=>(r.GetString(0),JsonSerializer.Deserialize<FileProof[]>(r.GetString(1))!),null,("$id",artifact)).Single();
    static void EnsureOwned(SqliteConnection c,string artifact,string root)
    {
        string? registered=Store.Scalar(c,"SELECT root FROM Materialization WHERE artifactId=$id",null,("$id",artifact)) as string;
        if(registered==null||!Path.GetFullPath(registered).Equals(Path.GetFullPath(root),StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("現在の管理領域に登録された展開先と異なります。旧領域のファイルは操作しません。");
        string format=Store.Scalar(c,"SELECT format FROM Artifact WHERE id=$id",null,("$id",artifact)) as string??"";
        if(format is not (".zip" or ".rar" or ".7z")||!Path.GetFileName(Path.TrimEndingDirectorySeparator(root)).Equals(artifact,StringComparison.OrdinalIgnoreCase)||Convert.ToInt32(Store.Scalar(c,"SELECT COUNT(*) FROM Installation WHERE root=$root AND managed=0",null,("$root",root)))!=0)throw new InvalidOperationException("この操作は新アプリが展開した配置だけを対象にします。参照元フォルダーは保持します。");
        if(Store.Read(c,"SELECT path FROM FileLocation",r=>r.GetString(0)).Any(p=>Path.GetFullPath(p).StartsWith(root.TrimEnd(Path.DirectorySeparatorChar)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)))throw new InvalidOperationException("配置内に保管物の参照元があります。別の保管元を確認するまで削除しません。");
        if(Convert.ToInt32(Store.Scalar(c,"SELECT COUNT(*) FROM Materialization WHERE root=$root AND artifactId<>$id",null,("$root",root),("$id",artifact)))!=0)throw new InvalidOperationException("別の保管物も同じ配置を使用しています。削除を保留します。");
    }
    async Task<string> RetainArchive(SqliteConnection c,string artifact,string root,CancellationToken ct)
    {
        var a=Store.Read(c,"SELECT sha256,bytes,format FROM Artifact WHERE id=$id",r=>(Hash:r.GetString(0),Bytes:r.GetInt64(1),Format:r.GetString(2)),null,("$id",artifact)).Single();
        string output=Path.Combine(store.Root,"recovery","archives",artifact+a.Format);Files.RejectLinkAncestors(output);
        if(File.Exists(output)){if(new FileInfo(output).Length!=a.Bytes||await Files.Hash(output,ct)!=a.Hash)throw new InvalidDataException("保全用アーカイブが変更されています。上書きせず保留します。");RegisterArchiveCopy(c,artifact,output);return output;}
        string? source=null;
        foreach(string path in Store.Read(c,"SELECT path FROM FileLocation WHERE artifactId=$id ORDER BY verifiedUtc DESC",r=>r.GetString(0),null,("$id",artifact)))
        {try{if(!File.Exists(path))continue;Files.RejectLinkAncestors(path);if(!Path.GetFullPath(path).StartsWith(root+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)&&new FileInfo(path).Length==a.Bytes&&await Files.Hash(path,ct)==a.Hash){source=path;break;}}catch(IOException){}}
        if(source==null)throw new FileNotFoundException("検証できる保管元が不在です。接続・再登録後に再試行してください。");
        if(new DriveInfo(Path.GetPathRoot(store.Root)!).AvailableFreeSpace<a.Bytes)throw new IOException("保全用アーカイブの空き容量が不足しています。");
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);string stage=output+".stage-"+Store.Id();Files.RejectLinkAncestors(stage);
        await using(var input=new FileStream(source,FileMode.Open,FileAccess.Read,FileShare.Read,131072,true))await using(var target=new FileStream(stage,FileMode.CreateNew,FileAccess.Write,FileShare.None,131072,true)){await input.CopyToAsync(target,ct);target.Flush(true);}
        if(new FileInfo(stage).Length!=a.Bytes||await Files.Hash(stage,ct)!=a.Hash)throw new InvalidDataException("保全用アーカイブのコピーが一致しません。");Files.RejectLinkAncestors(stage);Files.RejectLinkAncestors(output);File.Move(stage,output);
        RegisterArchiveCopy(c,artifact,output);return output;
    }
    static void RegisterArchiveCopy(SqliteConnection c,string artifact,string output)=>Store.Exec(c,"INSERT INTO FileLocation VALUES($id,$a,$path,'present',$now) ON CONFLICT(artifactId,path) DO UPDATE SET state='present',verifiedUtc=excluded.verifiedUtc",null,("$id",Store.Id()),("$a",artifact),("$path",output),("$now",Store.Now()));
    async Task PublishDelete(string job,DeleteJournal journal,CancellationToken ct)
    {
        using var c=store.Open();EnsureOwned(c,journal.Artifact,journal.Root);
        using var protection=await ProtectDeletionEvidence(journal,ct);
        Files.RejectLinkAncestors(journal.Root);Files.RejectLinkAncestors(journal.Quarantine);
        if(!Directory.Exists(journal.Quarantine))
        {
            if(!Directory.Exists(journal.Root)||FolderIdentity.Key(journal.Root)!=journal.DirectoryKey)throw new InvalidDataException("削除対象が不在または別フォルダーに置き換わりました。");await Files.Verify(journal.Root,journal.Files,ct);
            if((await Files.Inventory(journal.Root,ct)).Length!=journal.Files.Length)throw new InvalidDataException("削除対象に新しいファイルがあります。保持します。");Directory.Move(journal.Root,journal.Quarantine);
        }
        if(Directory.Exists(journal.Root))throw new InvalidDataException("削除対象の場所に新しいフォルダーが作られました。両方を保持して保留します。");
        if(FolderIdentity.Key(journal.Quarantine)!=journal.DirectoryKey)throw new InvalidDataException("削除用の作業領域が置き換わりました。");
        Files.RejectLinks(journal.Quarantine);var names=journal.Files.Select(f=>f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if(Directory.EnumerateFiles(journal.Quarantine,"*",SearchOption.AllDirectories).Any(p=>!names.Contains(Files.SafeRelative(Path.GetRelativePath(journal.Quarantine,p)))))throw new InvalidDataException("削除作業領域に未記録のファイルがあります。保持します。");
        Phase(job,"delete-quarantined");Boundary?.Invoke("delete-quarantined");
        foreach(var proof in journal.Files)
        {
            ct.ThrowIfCancellationRequested();Files.RejectLinkAncestors(journal.ArchiveCopy);string path=Path.Combine(journal.Quarantine,Files.SafeRelative(proof.Path));Files.RejectLinkAncestors(path);if(!File.Exists(path))continue;
            if(new FileInfo(path).Length!=proof.Bytes||await Files.Hash(path,ct)!=proof.Sha256)throw new InvalidDataException("削除前に内容が変更されています。保持します: "+proof.Path);File.Delete(path);Boundary?.Invoke("delete-file");
        }
        foreach(string directory in Directory.EnumerateDirectories(journal.Quarantine,"*",SearchOption.AllDirectories).OrderByDescending(p=>p.Length)){Files.RejectLinkAncestors(directory);if(Directory.EnumerateFileSystemEntries(directory).Any())throw new IOException("削除作業領域に未確認の内容が残っています。");Directory.Delete(directory);}
        await VerifyDeletionEvidence(journal,ct);Directory.Delete(journal.Quarantine);Boundary?.Invoke("delete-directory-removed");Phase(job,"delete-files-removed");Boundary?.Invoke("delete-files-removed");await VerifyDeletionEvidence(journal,ct);CommitDelete(job,journal);Boundary?.Invoke("delete-committed");
    }
    async Task VerifyDeletionEvidence(DeleteJournal journal,CancellationToken ct)
    {
        using var c=store.Open();var artifact=Store.Read(c,"SELECT format,sha256,bytes FROM Artifact WHERE id=$id",r=>(Format:r.GetString(0),Hash:r.GetString(1),Bytes:r.GetInt64(2)),null,("$id",journal.Artifact)).Single();
        if(artifact.Hash!=journal.ArchiveHash||artifact.Bytes!=journal.ArchiveBytes||!Path.GetFullPath(journal.ArchiveCopy).Equals(Path.GetFullPath(Path.Combine(store.Root,"recovery","archives",journal.Artifact+artifact.Format)),StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("削除履歴の保全用アーカイブと現在の管理領域が対応しません。");
        Files.RejectLinkAncestors(journal.ArchiveCopy);
        if(!File.Exists(journal.ArchiveCopy)||new FileInfo(journal.ArchiveCopy).Length!=journal.ArchiveBytes||await Files.Hash(journal.ArchiveCopy,ct)!=journal.ArchiveHash)throw new InvalidDataException("復元根拠の保全用アーカイブが不在・不一致です。削除を保留します。");
        var saves=new Saves(store);foreach(var generation in journal.Saves)await saves.Verify(generation.Generation,ct);
    }
    sealed class EvidenceProtection:IDisposable
    {
        internal readonly List<FileStream> Handles=[];
        public void Dispose(){foreach(var handle in Handles)handle.Dispose();}
    }
    async Task<EvidenceProtection> ProtectDeletionEvidence(DeleteJournal journal,CancellationToken ct)
    {
        var protection=new EvidenceProtection();
        try
        {
            await VerifyDeletionEvidence(journal,ct);var paths=new List<string>{journal.ArchiveCopy};using var c=store.Open();
            foreach(var saved in journal.Saves)
            {
                var generation=Store.Read(c,"SELECT root,manifest FROM SaveGeneration WHERE id=$id AND state='complete'",r=>(Root:r.GetString(0),Files:JsonSerializer.Deserialize<FileProof[]>(r.GetString(1))!),null,("$id",saved.Generation)).Single();
                paths.AddRange(generation.Files.Select(f=>Path.Combine(generation.Root,Files.SafeRelative(f.Path))));
            }
            foreach(string path in paths.Distinct(StringComparer.OrdinalIgnoreCase)){ct.ThrowIfCancellationRequested();Files.RejectLinkAncestors(path);protection.Handles.Add(new(path,FileMode.Open,FileAccess.Read,FileShare.Read));}
            await VerifyDeletionEvidence(journal,ct);return protection;
        }
        catch{protection.Dispose();throw;}
    }
    void CommitDelete(string job,DeleteJournal journal)
    {
        using var c=store.Open();using var t=c.BeginTransaction();
        if(Directory.Exists(journal.Root)||Directory.Exists(journal.Quarantine)||File.Exists(journal.Root)||File.Exists(journal.Quarantine))throw new InvalidDataException("削除完了を待つ間に対象の場所へ新しい内容が作られました。保持して保留します。");
        Store.Exec(c,"UPDATE Materialization SET state='missing' WHERE artifactId=$a AND root=$root;UPDATE Installation SET state='missing' WHERE artifactId=$a AND root=$root;UPDATE Job SET state='complete',phase='delete-committed',error=NULL,updatedUtc=$now WHERE id=$id",t,("$a",journal.Artifact),("$root",journal.Root),("$id",job),("$now",Store.Now()));Tags.Audit(c,t,"expanded-delete",journal.Artifact,journal);t.Commit();
    }
    public async Task<string> Reexpand(string artifact,string password="",CancellationToken ct=default)
    {
        await Recover(ct);string? job=null;ReexpandJournal? journal=null;
        using var publication=await store.ProtectPublication(ct);await store.Mutation.WaitAsync(ct);
        try
        {
            using var c=store.Open();var prior=Store.Read(c,"SELECT id,manifest FROM Job WHERE kind='storage-delete' AND target=$a AND state='complete' AND phase='delete-committed'",r=>(Id:r.GetString(0),Json:r.GetString(1)),null,("$a",artifact)).SingleOrDefault();
            if(prior.Id!=null)
            {
                var deleted=JsonSerializer.Deserialize<DeleteJournal>(prior.Json)!;journal=new(artifact,prior.Id,prior.Json,deleted.Root,deleted.Saves,[]);job=Begin("storage-reexpand",artifact,deleted.Root,deleted.Root,JsonSerializer.Serialize(journal));
            }
        }
        finally{store.Mutation.Release();publication.Dispose();}
        try
        {
            string root=await new Importer(store).Expand(artifact,password,ct);
            if(journal!=null){if(!string.Equals(root,journal.Root,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("再展開先が削除時と異なります。セーブ復元先を確認してください。");Phase(job!,"reexpand-base-verified");Boundary?.Invoke("reexpand-base-verified");await RestoreDeletedSaves(job!,journal,ct);}return root;
        }
        catch(Exception e){if(job!=null)Fail(job,e);throw;}
    }
    async Task RestoreDeletedSaves(string job,ReexpandJournal journal,CancellationToken ct)
    {
        var gate=restoreGates.GetOrAdd(store.Root,_=>new(1,1));await gate.WaitAsync(ct);
        try{await RestoreDeletedSavesCore(job,journal,ct);}finally{gate.Release();}
    }
    async Task RestoreDeletedSavesCore(string job,ReexpandJournal journal,CancellationToken ct)
    {
        using(var c=store.Open())
        {
            var current=Store.Read(c,"SELECT state,phase,manifest FROM Job WHERE id=$id",r=>(State:r.GetString(0),Phase:r.GetString(1),Json:r.GetString(2)),null,("$id",job)).Single();
            var latest=JsonSerializer.Deserialize<ReexpandJournal>(current.Json)!;
            if(latest.DeleteJob!=journal.DeleteJob||latest.DeleteJson!=journal.DeleteJson)throw new InvalidDataException("再展開履歴が後続の操作に変わりました。復元を保留します。");
            var deletion=Store.Read(c,"SELECT state,phase,manifest FROM Job WHERE id=$id",r=>(State:r.GetString(0),Phase:r.GetString(1),Json:r.GetString(2)),null,("$id",journal.DeleteJob)).Single();
            if(deletion.Json!=journal.DeleteJson||deletion.State!="complete")throw new InvalidDataException("後続の削除操作があります。対象を照合するまで復元を保留します。");
            if(current.State=="complete"&&current.Phase=="reexpand-committed"&&deletion.Phase=="delete-restored")return;
            if(deletion.Phase!="delete-committed")throw new InvalidDataException("削除時のセーブは既に復元済みです。現在の進捗を保持します。");
            journal=latest;Store.Exec(c,"UPDATE Job SET state='running',error=NULL,updatedUtc=$now WHERE id=$id",null,("$id",job),("$now",Store.Now()));
        }
        foreach(var saved in journal.Saves.Where(s=>!journal.RestoredProfiles.Contains(s.Profile)))
        {
            await new Saves(store).Restore(saved.Generation,saved.Profile,ct);journal=journal with{RestoredProfiles=journal.RestoredProfiles.Append(saved.Profile).ToArray()};
            using var c=store.Open();Store.Exec(c,"UPDATE Job SET manifest=$json,phase='reexpand-saves',updatedUtc=$now WHERE id=$id",null,("$id",job),("$json",JsonSerializer.Serialize(journal)),("$now",Store.Now()));Boundary?.Invoke("reexpand-save");
        }
        using var publication=await store.ProtectPublication(ct);await store.Mutation.WaitAsync(ct);
        try
        {
            using var c=store.Open();using var t=c.BeginTransaction();if(Store.Exec(c,"UPDATE Job SET phase='delete-restored',updatedUtc=$now WHERE id=$id AND manifest=$json AND state='complete' AND phase='delete-committed'",t,("$id",journal.DeleteJob),("$json",journal.DeleteJson),("$now",Store.Now()))!=1)throw new InvalidDataException("削除履歴が変更されました。セーブの復元結果を保持します。");
            Store.Exec(c,"UPDATE Job SET state='complete',phase='reexpand-committed',error=NULL,updatedUtc=$now WHERE id=$id",t,("$id",job),("$now",Store.Now()));Tags.Audit(c,t,"expanded-rehydrated",journal.Artifact,journal);t.Commit();Boundary?.Invoke("reexpand-committed");
        }
        finally{store.Mutation.Release();publication.Dispose();}
    }
    public async Task Compact(string artifact,string selectedRoot,CancellationToken ct=default)
    {
        using var publication=await store.ProtectPublication(ct);await store.Mutation.WaitAsync(ct);string? job=null;
        try
        {
            using var artifactUse=await store.ProtectArtifact(artifact,ct);using var c=store.Open();var current=Materialization(c,artifact);string root=Path.GetFullPath(selectedRoot);if(!string.Equals(root,Path.GetFullPath(current.Root),StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("圧縮対象を選択し直してください。");EnsureOwned(c,artifact,root);var proofs=await Files.Inventory(root,ct);
            job=Begin("storage-compact",artifact,root,root,JsonSerializer.Serialize(new{artifact,root,proofs}));string tool=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),"compact.exe");string output=await Files.Run(tool,["/C","/S:"+root,"/A","/Q"],ct);Boundary?.Invoke("compact-finished");using var protection=Files.ProtectManifest(root,proofs,ct);await Files.Verify(root,proofs,ct);
            using var t=c.BeginTransaction();Tags.Audit(c,t,"ntfs-compact",artifact,new{root,output,files=proofs.Length});Store.Exec(c,"UPDATE Job SET state='complete',phase='compact-verified',error=NULL,updatedUtc=$now WHERE id=$id",t,("$id",job),("$now",Store.Now()));t.Commit();
        }
        catch(Exception e){if(job!=null)Fail(job,e);throw;}finally{store.Mutation.Release();publication.Dispose();}
    }
    public async Task Recover(CancellationToken ct=default)
    {
        using var publication=await store.ProtectPublication(ct);await store.Mutation.WaitAsync(ct);try{await RecoverCore(ct);}finally{store.Mutation.Release();publication.Dispose();}
        using var c=store.Open();var pending=Store.Read(c,"SELECT id,manifest FROM Job WHERE kind='storage-reexpand' AND state NOT IN('complete','cancelled') AND phase IN('reexpand-base-verified','reexpand-saves')",r=>(Id:r.GetString(0),Journal:JsonSerializer.Deserialize<ReexpandJournal>(r.GetString(1))!));
        foreach(var job in pending){try{await RestoreDeletedSaves(job.Id,job.Journal,ct);}catch(Exception e){Fail(job.Id,e);}}
    }
    async Task RecoverCore(CancellationToken ct)
    {
        using var c=store.Open();var jobs=Store.Read(c,"SELECT id,phase,manifest FROM Job WHERE kind='storage-delete' AND state NOT IN('complete','cancelled') AND phase IN('delete-verified','delete-quarantined','delete-files-removed')",r=>(Id:r.GetString(0),Phase:r.GetString(1),Journal:JsonSerializer.Deserialize<DeleteJournal>(r.GetString(2))!));
        foreach(var j in jobs){try{using var artifactUse=await store.ProtectArtifact(j.Journal.Artifact,ct);if(j.Phase is "delete-quarantined" or "delete-files-removed"&&!Directory.Exists(j.Journal.Root)&&!Directory.Exists(j.Journal.Quarantine)){using var protection=await ProtectDeletionEvidence(j.Journal,ct);Boundary?.Invoke("delete-absent-protected");CommitDelete(j.Id,j.Journal);}else await PublishDelete(j.Id,j.Journal,ct);}catch(Exception e){Fail(j.Id,e);}}
        Store.Exec(c,"UPDATE Job SET state='interrupted',error='ストレージ操作が中断しました。保全用アーカイブ・セーブ世代・作業領域を保持しています。',updatedUtc=$now WHERE kind IN('storage-delete','storage-compact') AND state='running'",null,("$now",Store.Now()));
    }
    public async Task Retry(string jobId,CancellationToken ct=default)
    {
        using var c=store.Open();var job=Store.Read(c,"SELECT kind,target,state,phase,manifest FROM Job WHERE id=$id",r=>(Kind:r.GetString(0),Target:r.GetString(1),State:r.GetString(2),Phase:r.GetString(3),Json:r.GetString(4)),null,("$id",jobId)).Single();if(job.State=="complete")return;
        if(job.Phase=="restore-review")throw new InvalidDataException("全体復旧前の途中操作です。旧管理領域には再試行しません。復旧先で保管物を展開し、保存済み世代から対象を確認して復元してください。");
        if(job.Kind=="storage-compact"){using var doc=JsonDocument.Parse(job.Json);await Compact(job.Target,doc.RootElement.GetProperty("root").GetString()!,ct);return;}
        if(job.Kind=="storage-reexpand"){if(job.Phase is "reexpand-base-verified" or "reexpand-saves")await RestoreDeletedSaves(jobId,JsonSerializer.Deserialize<ReexpandJournal>(job.Json)!,ct);else await Reexpand(job.Target,ct:ct);return;}
        if(job.Kind!="storage-delete")throw new ArgumentException("ストレージのジョブを指定してください。");var journal=JsonSerializer.Deserialize<DeleteJournal>(job.Json)!;
        using var publication=await store.ProtectPublication(ct);await store.Mutation.WaitAsync(ct);try{using var artifactUse=await store.ProtectArtifact(journal.Artifact,ct);Store.Exec(c,"UPDATE Job SET state='running',error=NULL,updatedUtc=$now WHERE id=$id",null,("$id",jobId),("$now",Store.Now()));if(job.Phase is "delete-quarantined" or "delete-files-removed"&&!Directory.Exists(journal.Root)&&!Directory.Exists(journal.Quarantine)){using var protection=await ProtectDeletionEvidence(journal,ct);Boundary?.Invoke("delete-absent-protected");CommitDelete(jobId,journal);}else await PublishDelete(jobId,journal,ct);}catch(Exception e){Fail(jobId,e);throw;}finally{store.Mutation.Release();publication.Dispose();}
    }
    string Begin(string kind,string target,string stage,string output,string json)
    {
        using var c=store.Open();using var t=c.BeginTransaction();string id=Store.Scalar(c,"SELECT id FROM Job WHERE kind=$k AND target=$target",t,("$k",kind),("$target",target)) as string??Store.Id();
        var previous=Store.Read(c,"SELECT state,phase,stagePath,outputPath,manifest,error FROM Job WHERE id=$id",r=>new{State=r.GetString(0),Phase=r.GetString(1),Stage=r.IsDBNull(2)?null:r.GetString(2),Output=r.IsDBNull(3)?null:r.GetString(3),Manifest=r.IsDBNull(4)?null:r.GetString(4),Error=r.IsDBNull(5)?null:r.GetString(5)},t,("$id",id)).SingleOrDefault();if(previous!=null)Tags.Audit(c,t,"job-retry",id,previous);
        Store.Exec(c,"INSERT INTO Job(id,kind,target,state,phase,stagePath,outputPath,manifest,updatedUtc) VALUES($id,$k,$target,'running','checking',$stage,$output,$json,$now) ON CONFLICT(kind,target) DO UPDATE SET state='running',phase='checking',stagePath=excluded.stagePath,outputPath=excluded.outputPath,manifest=excluded.manifest,error=NULL,updatedUtc=excluded.updatedUtc",t,("$id",id),("$k",kind),("$target",target),("$stage",stage),("$output",output),("$json",json),("$now",Store.Now()));t.Commit();return id;
    }
    void Phase(string id,string phase){using var c=store.Open();Store.Exec(c,"UPDATE Job SET phase=$p,updatedUtc=$now WHERE id=$id AND state!='complete'",null,("$id",id),("$p",phase),("$now",Store.Now()));}
    void Fail(string id,Exception e){using var c=store.Open();Store.Exec(c,"UPDATE Job SET state=$s,error=$e,updatedUtc=$now WHERE id=$id AND state!='complete'",null,("$id",id),("$s",e is OperationCanceledException?"cancelled":"failed"),("$e",e.Message),("$now",Store.Now()));}
}
