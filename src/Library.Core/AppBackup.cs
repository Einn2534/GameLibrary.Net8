using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace Library.Core;

public record BackupPackage(int Format, string GenerationId, string SourceRoot, string CreatedUtc, FileProof[] Files);

public sealed class AppBackup(Store store)
{
    public Action<string>? Boundary { get; set; }
    public async Task<string> Create(string destinationDirectory, CancellationToken ct = default)
    {
        using var publication=await store.ProtectPublication(ct);await store.Mutation.WaitAsync(ct);
        string? job = null;
        try
        {
            using var downloadsPaused=await store.PauseDownloads(ct);
            string baseRoot = Path.GetFullPath(destinationDirectory); Files.RejectLinkAncestors(baseRoot);
            var forbidden = new List<string> { Path.Combine(store.Root, "cache"), Path.Combine(store.Root, "saves"), Path.Combine(store.Root,"recovery") };
            using (var c = store.Open()) forbidden.AddRange(Store.Read(c, "SELECT root FROM SaveGeneration WHERE state='complete'", r => r.GetString(0)));
            if (forbidden.Any(p => baseRoot.Equals(Path.GetFullPath(p), StringComparison.OrdinalIgnoreCase) || baseRoot.StartsWith(Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))) throw new InvalidOperationException("バックアップ先は、キャッシュ・セーブ世代の外を指定してください。");
            var saves=new Saves(store);
            using(var current=store.Open())
            {
                foreach(var profile in Store.Read(current,"SELECT p.id,i.root FROM SaveProfile p JOIN Installation i ON i.id=p.installationId",r=>(Id:r.GetString(0),Root:r.GetString(1))))
                    if(Directory.Exists(profile.Root)&&await saves.HasFilesLocked(profile.Id,ct))await saves.BackupLocked(profile.Id,ct);
            }
            Directory.CreateDirectory(baseRoot);
            string id = Store.Id(); string output = Path.Combine(baseRoot, "GameLibrary-backup-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + id);
            string stage = Path.Combine(baseRoot, ".staging", id); Files.RejectLinkAncestors(stage); Directory.CreateDirectory(stage); Files.RejectLinkAncestors(stage);
            job = Begin("app-backup", output, stage, new { destinationDirectory = baseRoot }); Boundary?.Invoke("backup-started");
            using (var source = store.Open())
            using (var destination = Connection(Path.Combine(stage, "library.sqlite"), SqliteOpenMode.ReadWriteCreate))
            {
                ct.ThrowIfCancellationRequested(); source.BackupDatabase(destination);
                Store.Exec(destination, "PRAGMA wal_checkpoint(TRUNCATE); PRAGMA journal_mode=DELETE"); ValidateDatabase(destination);
                await WriteJson(Path.Combine(stage, "references.json"), new { generationId = id, sourceRoot = store.Root, capturedUtc = Store.Now(), tables = References(destination) }, ct);
                foreach (var generation in Store.Read(destination, "SELECT id,root,manifest FROM SaveGeneration WHERE state='complete'", r => (Id: r.GetString(0), Root: r.GetString(1), Manifest: r.GetString(2))))
                {
                    if (!Guid.TryParse(generation.Id, out _)) throw new InvalidDataException("セーブ世代IDが不正です。");
                    var proofs = JsonSerializer.Deserialize<FileProof[]>(generation.Manifest)!; await Files.Verify(generation.Root, proofs, ct);
                    foreach (var proof in proofs) await CopyProof(generation.Root, stage, proof, "assets/saves/" + generation.Id + "/" + proof.Path, ct);
                }
                foreach(var proof in ProtectedArchives(destination,store.Root))await CopyProof(store.Root,stage,proof,"assets/"+proof.Path,ct);
            }
            string cache = Path.Combine(store.Root, "cache");
            if (Directory.Exists(cache)) foreach (var proof in await Files.Inventory(cache, ct)) await CopyProof(cache, stage, proof, "assets/cache/" + proof.Path, ct);
            var package = new BackupPackage(1, id, store.Root, Store.Now(), await Files.Inventory(stage, ct));
            await WriteJson(Path.Combine(stage, "package.json"), package, ct);
            await ValidatePackage(stage,ct);
            var manifest = await Files.Inventory(stage, ct); await Files.Verify(stage, manifest, ct); Phase(job, "backup-verified", manifest); Boundary?.Invoke("backup-verified");
            await Files.Verify(stage,manifest,ct);Files.RejectLinkAncestors(stage);Files.RejectLinkAncestors(output);Directory.Move(stage, output); Phase(job, "backup-published", manifest); Boundary?.Invoke("backup-published");
            using var protection=Files.ProtectManifest(output,manifest,ct);await Files.Verify(output,manifest,ct);
            await ValidatePackage(output,ct);Finish(job, "complete", null); return output;
        }
        catch (Exception e) { if (job != null) Finish(job, e is OperationCanceledException ? "cancelled" : "failed", e.Message); throw; }
        finally { store.Mutation.Release();publication.Dispose(); }
    }

    public async Task<string> Restore(string packageDirectory, string destinationRoot, CancellationToken ct = default)
    {
        using var publication=await store.ProtectPublication(ct);await store.Mutation.WaitAsync(ct); string? job = null;
        try
        {
            using var downloadsPaused=await store.PauseDownloads(ct);
            var package = await ValidatePackage(packageDirectory, ct); string output = Path.GetFullPath(destinationRoot);
            Files.RejectLinkAncestors(output);
            if (string.Equals(output, store.Root, StringComparison.OrdinalIgnoreCase) || File.Exists(output) || Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output).Any()) throw new InvalidOperationException("復旧先は現在の管理領域と別の、空のフォルダーを指定してください。既存DB・ファイルは上書きしません。");
            // Publishing into an empty, pre-created directory is handled by moving that empty directory aside.
            string stage = Path.Combine(Path.GetDirectoryName(output)!, ".GameLibrary-restore-" + Store.Id()); Files.RejectLinkAncestors(stage); Directory.CreateDirectory(stage); Files.RejectLinkAncestors(stage);
            job = Begin("app-restore", output, stage, new { packageDirectory = Path.GetFullPath(packageDirectory), package.GenerationId }); Boundary?.Invoke("restore-started");
            foreach (var proof in package.Files)
            {
                string relative = proof.Path == "library.sqlite" ? "library.sqlite" : proof.Path == "references.json" ? "backup-references.json" : proof.Path.StartsWith("assets/", StringComparison.Ordinal) ? proof.Path[7..] : throw new InvalidDataException("不明なバックアップ項目: " + proof.Path);
                await CopyProof(packageDirectory, stage, proof, relative, ct);
            }
            using (var database = Connection(Path.Combine(stage, "library.sqlite"), SqliteOpenMode.ReadWrite))
            {
                Store.Exec(database, "PRAGMA journal_mode=DELETE"); ValidateDatabase(database);
                using var transaction = database.BeginTransaction(); Rebase(database, transaction, output, package);
                Tags.Audit(database, transaction, "app-restore", package.GenerationId, new { package.SourceRoot, destinationRoot = output, package.CreatedUtc }); transaction.Commit();
                ValidateDatabase(database);
            }
            using (var database = Connection(Path.Combine(stage, "library.sqlite"), SqliteOpenMode.ReadOnly))
            {
                await VerifySaveAssets(database, stage, false, null, ct);
                await Files.Verify(stage,ProtectedArchives(database,output),ct);
            }
            await WriteJson(Path.Combine(stage, "restored-generation.json"), new { package.GenerationId, package.SourceRoot, destinationRoot = output, restoredUtc = Store.Now(), sourcePackage = Path.GetFullPath(packageDirectory) }, ct);
            var manifest = await Files.Inventory(stage, ct); Phase(job, "restore-verified", manifest); Boundary?.Invoke("restore-verified");
            await PublishRestore(stage, output, manifest, ct); Phase(job, "restore-published", manifest); Boundary?.Invoke("restore-published");
            using var protection=Files.ProtectManifest(output,manifest,ct);await Files.Verify(output,manifest,ct); Finish(job, "complete", null); return output;
        }
        catch (Exception e) { if (job != null) Finish(job, e is OperationCanceledException ? "cancelled" : "failed", e.Message); throw; }
        finally { store.Mutation.Release();publication.Dispose(); }
    }

    public async Task Recover(CancellationToken ct = default)
    {
        using var publication=await store.ProtectPublication(ct);await store.Mutation.WaitAsync(ct);
        try
        {
            using var downloadsPaused=await store.PauseDownloads(ct);
            using var c = store.Open();
            var pending = Store.Read(c, "SELECT id,kind,phase,stagePath,outputPath,manifest FROM Job WHERE kind IN('app-backup','app-restore') AND state!='complete' AND phase IN('backup-verified','backup-published','restore-verified','restore-published')", r => (Id: r.GetString(0), Kind: r.GetString(1), Phase: r.GetString(2), Stage: r.GetString(3), Output: r.GetString(4), Manifest: r.GetString(5)));
            foreach (var j in pending)
            {
                try
                {
                    var proofs = JsonSerializer.Deserialize<FileProof[]>(j.Manifest)!;
                    if (Directory.Exists(j.Output) && Directory.EnumerateFileSystemEntries(j.Output).Any()) await Files.Verify(j.Output, proofs, ct);
                    else if (j.Kind == "app-restore") await PublishRestore(j.Stage, j.Output, proofs, ct);
                    else { await Files.Verify(j.Stage, proofs, ct);await ValidatePackage(j.Stage,ct); Files.RejectLinkAncestors(j.Output); Directory.Move(j.Stage, j.Output); }
                    using var protection=Files.ProtectManifest(j.Output,proofs,ct);await Files.Verify(j.Output,proofs,ct);
                    if(j.Kind=="app-backup")await ValidatePackage(j.Output,ct);
                    Finish(j.Id, "complete", null);
                }
                catch (Exception e) { Finish(j.Id, "failed", e.Message); }
            }
            Store.Exec(c, "UPDATE Job SET state='interrupted',error='バックアップ/復旧が中断しました。元のDBとステージを保持しています。',updatedUtc=$now WHERE kind IN('app-backup','app-restore') AND state='running'", null, ("$now", Store.Now()));
        }
        finally { store.Mutation.Release();publication.Dispose(); }
    }

    public static async Task<BackupPackage> ValidatePackage(string directory, CancellationToken ct = default)
    {
        Files.RejectLinks(directory); string path = Path.Combine(directory, "package.json");
        if (!File.Exists(path) || new FileInfo(path).Length > 16 * 1024 * 1024) throw new InvalidDataException("バックアップの世代情報が見つからないか、上限を超えています。");
        var package = JsonSerializer.Deserialize<BackupPackage>(await File.ReadAllTextAsync(path, ct)) ?? throw new InvalidDataException("バックアップ情報を読めません。");
        if (package.Format != 1 || !Guid.TryParse(package.GenerationId, out _) || package.Files.Length > 100000 || string.IsNullOrWhiteSpace(package.SourceRoot)) throw new InvalidDataException("非対応のバックアップ情報です。");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var proof in package.Files)
        {
            string relative = Files.SafeRelative(proof.Path);
            bool allowed = relative is "library.sqlite" or "references.json" || relative.StartsWith("assets/cache/", StringComparison.Ordinal) || relative.StartsWith("assets/saves/", StringComparison.Ordinal) || relative.StartsWith("assets/recovery/archives/",StringComparison.Ordinal);
            if (!allowed || !names.Add(relative) || proof.Bytes < 0 || proof.Sha256.Length != 64 || !proof.Sha256.All(Uri.IsHexDigit)) throw new InvalidDataException("バックアップのファイル情報が不正です。");
        }
        if (!names.Contains("library.sqlite") || !names.Contains("references.json")) throw new InvalidDataException("DBと対応する参照ファイル一覧が必要です。");
        await Files.Verify(directory, package.Files, ct);
        using var c = Connection(Path.Combine(directory, "library.sqlite"), SqliteOpenMode.ReadOnly); ValidateDatabase(c);
        using var reference = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(directory, "references.json"), ct));
        if (reference.RootElement.GetProperty("generationId").GetString() != package.GenerationId || reference.RootElement.GetProperty("sourceRoot").GetString() != package.SourceRoot) throw new InvalidDataException("DB・参照一覧の世代が対応しません。");
        if (!JsonElement.DeepEquals(reference.RootElement.GetProperty("tables"), JsonSerializer.SerializeToElement(References(c)))) throw new InvalidDataException("参照ファイル一覧がバックアップDBの内容に対応しません。");
        await VerifySaveAssets(c, directory, true, package.Files, ct);
        var protectedArchives=ProtectedArchives(c,package.SourceRoot).Select(f=>f with{Path="assets/"+f.Path}).ToArray();RequireListed(protectedArchives,package.Files);await Files.Verify(directory,protectedArchives,ct);
        return package;
    }

    static async Task VerifySaveAssets(SqliteConnection c, string root, bool package, FileProof[]? listed, CancellationToken ct)
    {
        var required = new List<FileProof>();
        foreach (var generation in Store.Read(c, "SELECT id,manifest FROM SaveGeneration WHERE state='complete'", r => (Id: r.GetString(0), Manifest: r.GetString(1))))
        {
            if (!Guid.TryParse(generation.Id, out _)) throw new InvalidDataException("セーブ世代IDが不正です。");
            var files = JsonSerializer.Deserialize<FileProof[]>(generation.Manifest) ?? throw new InvalidDataException("セーブ世代の構成が不正です。");
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in files)
            {
                string relative = Files.SafeRelative(f.Path);
                if (!names.Add(relative) || f.Bytes < 0 || f.Sha256.Length != 64 || !f.Sha256.All(Uri.IsHexDigit)) throw new InvalidDataException("セーブ世代の検証情報が不正です。");
                required.Add(f with { Path = (package ? "assets/" : "") + "saves/" + generation.Id + "/" + relative });
            }
        }
        if (listed != null)
        {
            var byPath = listed.ToDictionary(f => Files.SafeRelative(f.Path), StringComparer.OrdinalIgnoreCase);
            foreach (var f in required)
                if (!byPath.TryGetValue(f.Path, out var actual) || f.Bytes != actual.Bytes || !f.Sha256.Equals(actual.Sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("DBが必要とするセーブ資産がバックアップにありません: " + f.Path);
        }
        await Files.Verify(root, required.ToArray(), ct);
        if(Convert.ToInt32(Store.Scalar(c,"SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='MediaAsset'"))>0)
        {
            foreach(var image in Store.Read(c,"SELECT thumbnailPath,thumbnailHash FROM MediaAsset WHERE thumbnailPath IS NOT NULL",r=>(Path:r.GetString(0),Hash:r.IsDBNull(1)?null:r.GetString(1))))
            {
                string relative=Files.SafeRelative(image.Path);if(!relative.StartsWith("cache/media/",StringComparison.Ordinal)||image.Hash==null||image.Hash.Length!=64||!image.Hash.All(Uri.IsHexDigit))throw new InvalidDataException("サムネイルの検証情報が不正です。");
                string asset=(package?"assets/":"")+relative;
                if(listed!=null&&!listed.Any(f=>f.Path==asset&&f.Sha256.Equals(image.Hash,StringComparison.OrdinalIgnoreCase)))throw new InvalidDataException("DBが参照するサムネイルがバックアップにありません: "+asset);
                string path=Path.Combine(root,Files.SafeRelative(asset));Files.RejectLinkAncestors(path);if(!File.Exists(path)||await Files.Hash(path,ct)!=image.Hash)throw new InvalidDataException("保存済みサムネイルが不在または変更されています: "+asset);
            }
        }
        if(Convert.ToInt32(Store.Scalar(c,"SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='WorkMetadata'"))>0)
        {
            foreach(var image in Store.Read(c,"SELECT thumbnailPath,thumbnailHash FROM WorkMetadata WHERE thumbnailPath IS NOT NULL",r=>(Path:r.GetString(0),Hash:r.IsDBNull(1)?null:r.GetString(1))))
            {
                string relative=Files.SafeRelative(image.Path);if(!relative.StartsWith("cache/work/",StringComparison.Ordinal)||image.Hash==null||image.Hash.Length!=64||!image.Hash.All(Uri.IsHexDigit))throw new InvalidDataException("作品画像の検証情報が不正です。");string asset=(package?"assets/":"")+relative;
                if(listed!=null&&!listed.Any(f=>f.Path==asset&&f.Sha256.Equals(image.Hash,StringComparison.OrdinalIgnoreCase)))throw new InvalidDataException("DBが参照する作品画像がバックアップにありません: "+asset);string path=Path.Combine(root,Files.SafeRelative(asset));Files.RejectLinkAncestors(path);if(!File.Exists(path)||await Files.Hash(path,ct)!=image.Hash)throw new InvalidDataException("保存した作品画像が不在または変更されています: "+asset);
            }
        }
    }

      static void Rebase(SqliteConnection c, SqliteTransaction t, string root, BackupPackage package)
      {
          if(Convert.ToInt32(Store.Scalar(c,"SELECT MAX(version) FROM SchemaVersion",t))>=7)Store.Exec(c,"DELETE FROM WorkPresence; DELETE FROM MediaPresence",t);
        var protectedArchives=ProtectedArchives(c,package.SourceRoot,t);
        var settings = JsonSerializer.Deserialize<LibrarySettings>(Store.Scalar(c, "SELECT value FROM Setting WHERE key='settings'", t) as string ?? "{}")!;
        settings.DataRoot = root; settings.ExpandedRoot = Path.Combine(root, "expanded"); settings.ArchiveRoot = Path.Combine(root, "archives"); settings.AutoDeleteOld = settings.AutoOrganize = false;
        settings.SevenZip = settings.Ffmpeg = settings.Ffprobe = "";
        Store.Exec(c, "INSERT INTO Setting VALUES('settings',$value) ON CONFLICT(key) DO UPDATE SET value=excluded.value", t, ("$value", JsonSerializer.Serialize(settings)));
        var materializations = Store.Read(c, "SELECT mat.artifactId,mat.root FROM Materialization mat JOIN Artifact a ON a.id=mat.artifactId WHERE a.format IN('.zip','.rar','.7z')", r => (Artifact: r.GetString(0), Root: r.GetString(1)), t);
        foreach (var m in materializations)
        {
            string output = Path.Combine(settings.ExpandedRoot, m.Artifact);
            var installs = Store.Read(c, "SELECT id,root,executable FROM Installation WHERE artifactId=$a AND managed=1", r => (Id: r.GetString(0), Root: r.GetString(1), Exe: r.IsDBNull(2) ? null : r.GetString(2)), t, ("$a", m.Artifact));
            foreach (var install in installs) Store.Exec(c, "UPDATE Installation SET root=$root,executable=$exe,state='missing' WHERE id=$id", t, ("$root", output), ("$exe", install.Exe == null ? null : Path.Combine(output, Files.SafeRelative(Path.GetRelativePath(install.Root, install.Exe)))), ("$id", install.Id));
            Store.Exec(c, "UPDATE Materialization SET root=$root,state='missing' WHERE artifactId=$a", t, ("$root", output), ("$a", m.Artifact));
        }
        foreach (var generation in Store.Read(c, "SELECT id FROM SaveGeneration WHERE state='complete'", r => r.GetString(0), t)) Store.Exec(c, "UPDATE SaveGeneration SET root=$root WHERE id=$id", t, ("$root", Path.Combine(root, "saves", generation)), ("$id", generation));
        foreach(var archive in protectedArchives)
        {
            string oldPath=Path.Combine(package.SourceRoot,archive.Path),newPath=Path.Combine(root,archive.Path),artifact=Path.GetFileNameWithoutExtension(archive.Path);
            int changed=Store.Exec(c,"UPDATE FileLocation SET path=$new,state='present',verifiedUtc=$now WHERE artifactId=$a AND path=$old",t,("$new",newPath),("$old",oldPath),("$a",artifact),("$now",Store.Now()));
            if(changed==0)Store.Exec(c,"INSERT INTO FileLocation VALUES($id,$a,$path,'present',$now)",t,("$id",Store.Id()),("$a",artifact),("$path",newPath),("$now",Store.Now()));
        }
        foreach(var job in Store.Read(c,"SELECT id,manifest FROM Job WHERE kind='storage-delete' AND state='complete' AND phase IN('delete-committed','delete-restored')",r=>(Id:r.GetString(0),Json:r.GetString(1)),t))
        {
            var prior=JsonSerializer.Deserialize<Storage.DeleteJournal>(job.Json)!;string? newRoot=Store.Scalar(c,"SELECT root FROM Materialization WHERE artifactId=$a",t,("$a",prior.Artifact)) as string;
            if(newRoot==null)throw new InvalidDataException("削除履歴の配置対応がありません。");
            var rebased=prior with{Root=newRoot,Quarantine=newRoot+".GameLibrary-delete-"+(prior.OperationId??Store.Id()),ArchiveCopy=Path.Combine(root,"recovery","archives",Path.GetFileName(prior.ArchiveCopy))};
            Tags.Audit(c,t,"restored-delete-journal",job.Id,new{original=prior,restored=rebased});Store.Exec(c,"UPDATE Job SET stagePath=$root,outputPath=$quarantine,manifest=$json WHERE id=$id",t,("$id",job.Id),("$root",rebased.Root),("$quarantine",rebased.Quarantine),("$json",JsonSerializer.Serialize(rebased)));
        }
        var interrupted = Store.Read(c, "SELECT id,kind,target,phase,stagePath,outputPath,manifest FROM Job WHERE state!='complete'", r => new { Id = r.GetString(0), Kind = r.GetString(1), Target = r.GetString(2), Phase = r.GetString(3), Stage = r.IsDBNull(4) ? null : r.GetString(4), Output = r.IsDBNull(5) ? null : r.GetString(5), Manifest = r.IsDBNull(6) ? null : r.GetString(6) }, t);
        foreach (var job in interrupted) Tags.Audit(c, t, "restored-job-journal", job.Id, job);
        if(Convert.ToInt32(Store.Scalar(c,"SELECT MAX(version) FROM SchemaVersion",t))>=12)
        {
            foreach(var transfer in Store.Read(c,"SELECT id,stagePath,outputPath,receivedBytes,prefixHash FROM DownloadTransfer WHERE state!='complete'",r=>new{Id=r.GetString(0),Stage=r.IsDBNull(1)?null:r.GetString(1),Output=r.IsDBNull(2)?null:r.GetString(2),Bytes=r.GetInt64(3),Hash=r.IsDBNull(4)?null:r.GetString(4)},t))Tags.Audit(c,t,"restored-download-journal",transfer.Id,transfer);
            Store.Exec(c,"UPDATE DownloadTransfer SET state='interrupted',phase='waiting',stagePath=NULL,outputPath=NULL,etag=NULL,totalBytes=NULL,receivedBytes=0,prefixHash=NULL,sha256=NULL,outputRoot=$root,error='別の管理領域へ復旧しました。元の途中ファイルを変更せず、新しい保存先で再取得できます。',updatedUtc=$now WHERE state!='complete';UPDATE Job SET stagePath=NULL,outputPath=NULL,phase='waiting' WHERE kind='download' AND state!='complete'",t,("$root",settings.ArchiveRoot),("$now",Store.Now()));
        }
        if(Convert.ToInt32(Store.Scalar(c,"SELECT MAX(version) FROM SchemaVersion",t))>=13)
        {
            Store.Exec(c,"UPDATE DownloadBatch SET state='interrupted',error='別の管理領域へ復旧しました。収集位置と項目を確認して再開できます。' WHERE state NOT IN('complete','range-complete');UPDATE DownloadEntry SET state='interrupted' WHERE state='running';UPDATE DownloadStage SET state='interrupted',error='別の管理領域へ復旧しました。取得ファイルを再検証して再試行してください。' WHERE state='running' OR (stage=4 AND entryId IN(SELECT e.id FROM DownloadEntry e JOIN DownloadTransfer d ON d.id=e.primaryTransfer WHERE d.state!='complete')) OR (stage=7 AND entryId IN(SELECT e.id FROM DownloadEntry e JOIN DownloadTransfer d ON d.id=e.mirrorTransfer WHERE d.state!='complete'));UPDATE DownloadReservation SET state='interrupted',error='別の管理領域へ復旧しました。取得ファイルと配置を確認して再試行できます。' WHERE state!='complete'",t);
        }
        Store.Exec(c, "UPDATE Job SET state='interrupted',phase='restore-review',error='バックアップから復旧しました。参照ファイルと保存先を確認して再試行してください。',updatedUtc=$now WHERE state!='complete'", t, ("$now", Store.Now()));
    }

    static FileProof[] ProtectedArchives(SqliteConnection c,string sourceRoot,SqliteTransaction? transaction=null)
    {
        var required=new Dictionary<string,FileProof>(StringComparer.OrdinalIgnoreCase);string prefix=Path.Combine(sourceRoot,"recovery","archives")+Path.DirectorySeparatorChar;
        foreach(var archive in Store.Read(c,"SELECT a.id,a.format,a.sha256,a.bytes,fl.path FROM Artifact a JOIN FileLocation fl ON fl.artifactId=a.id",r=>(Id:r.GetString(0),Format:r.GetString(1),Hash:r.GetString(2),Bytes:r.GetInt64(3),Path:r.GetString(4)),transaction))
        {
            if(!Path.GetFullPath(archive.Path).StartsWith(prefix,StringComparison.OrdinalIgnoreCase))continue;
            string relative="recovery/archives/"+archive.Id+archive.Format;
            if(!Guid.TryParse(archive.Id,out _)||archive.Format is not (".zip" or ".rar" or ".7z")||!Path.GetFullPath(archive.Path).Equals(Path.GetFullPath(Path.Combine(sourceRoot,relative)),StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("管理下の保全用アーカイブ対応が不正です。");
            required[relative]=new(relative,archive.Bytes,archive.Hash);
        }
        foreach(var json in Store.Read(c,"SELECT manifest FROM Job WHERE kind='storage-delete' AND phase!='restore-review' AND manifest IS NOT NULL",r=>r.GetString(0),transaction))
        {
            var journal=JsonSerializer.Deserialize<Storage.DeleteJournal>(json)!;var artifact=Store.Read(c,"SELECT format,sha256,bytes FROM Artifact WHERE id=$id",r=>(Format:r.GetString(0),Hash:r.GetString(1),Bytes:r.GetInt64(2)),transaction,("$id",journal.Artifact)).Single();
            string relative="recovery/archives/"+journal.Artifact+artifact.Format;
            if(artifact.Hash!=journal.ArchiveHash||artifact.Bytes!=journal.ArchiveBytes||!Path.GetFullPath(journal.ArchiveCopy).Equals(Path.GetFullPath(Path.Combine(sourceRoot,relative)),StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("削除履歴の保全用アーカイブが対応しません。");
            required[relative]=new(relative,artifact.Bytes,artifact.Hash);
        }
        return required.Values.ToArray();
    }
    static void RequireListed(FileProof[] required,FileProof[] listed)
    {
        var paths=listed.ToDictionary(f=>Files.SafeRelative(f.Path),StringComparer.OrdinalIgnoreCase);
        foreach(var f in required)if(!paths.TryGetValue(f.Path,out var actual)||actual.Bytes!=f.Bytes||actual.Sha256!=f.Sha256)throw new InvalidDataException("DBが必要とする保全用アーカイブ資産がありません: "+f.Path);
    }

    static Dictionary<string, object> References(SqliteConnection c)
    {
        var result = new Dictionary<string, object>();
        var tables = new List<string> { "Artifact", "FileLocation", "Materialization", "ArchiveMember", "Installation", "SaveProfile", "SaveGeneration", "WorkArtifact", "ReleaseArtifact", "MediaSource" };
        if (Convert.ToInt32(Store.Scalar(c, "SELECT MAX(version) FROM SchemaVersion")) >= 4) tables.Add("FolderBinding");
        if (Convert.ToInt32(Store.Scalar(c, "SELECT MAX(version) FROM SchemaVersion")) >= 5) tables.Add("SaveCompatibility");
        if (Convert.ToInt32(Store.Scalar(c, "SELECT MAX(version) FROM SchemaVersion")) >= 6) tables.Add("ArtifactInspection");
        if (Convert.ToInt32(Store.Scalar(c, "SELECT MAX(version) FROM SchemaVersion")) >= 9) tables.Add("MediaAsset");
        if (Convert.ToInt32(Store.Scalar(c, "SELECT MAX(version) FROM SchemaVersion")) >= 10)tables.AddRange(["WorkMetadata","WorkFieldManual","SourceRecord","ExternalIdentity"]);
        if (Convert.ToInt32(Store.Scalar(c, "SELECT MAX(version) FROM SchemaVersion")) >= 12)tables.Add("DownloadTransfer");
        if (Convert.ToInt32(Store.Scalar(c, "SELECT MAX(version) FROM SchemaVersion")) >= 13)tables.AddRange(["DownloadBatch","DownloadPage","DownloadDiscovery","DownloadEntry","DownloadLink","DownloadStage","DownloadAttempt","DownloadReservation"]);
        if (Convert.ToInt32(Store.Scalar(c, "SELECT MAX(version) FROM SchemaVersion")) >= 14)tables.Add("ReleasePreference");
        if (Convert.ToInt32(Store.Scalar(c, "SELECT MAX(version) FROM SchemaVersion")) >= 15)tables.Add("DownloadMergedDiscovery");
        foreach (string table in tables)
            result[table] = Store.Read(c, "SELECT * FROM " + table + " ORDER BY rowid", r => Enumerable.Range(0, r.FieldCount).ToDictionary(i => r.GetName(i), i => r.IsDBNull(i) ? null : r.GetValue(i)));
        return result;
    }
    static void ValidateDatabase(SqliteConnection c)
    {
        if ((string?)Store.Scalar(c, "PRAGMA integrity_check") != "ok" || Store.Read(c, "PRAGMA foreign_key_check", r => r.GetValue(0)).Count != 0) throw new InvalidDataException("管理DBの整合性検証に失敗しました。");
        int version = Convert.ToInt32(Store.Scalar(c, "SELECT MAX(version) FROM SchemaVersion")); if (version < 3 || version > Store.CurrentSchemaVersion) throw new InvalidDataException("この版に対応するバックアップDBが必要です。");
        foreach (string table in new[] { "TagAssignment", "TagOverride" })
            if (Convert.ToInt32(Store.Scalar(c, $"SELECT COUNT(*) FROM {table} a WHERE a.targetType NOT IN('work','media') OR (a.targetType='work' AND NOT EXISTS(SELECT 1 FROM Work w WHERE w.id=a.targetId)) OR (a.targetType='media' AND NOT EXISTS(SELECT 1 FROM MediaItem m WHERE m.id=a.targetId))")) != 0) throw new InvalidDataException("タグ参照が不正です。");
        if (Convert.ToInt32(Store.Scalar(c,"SELECT COUNT(*) FROM Work"))!=Convert.ToInt32(Store.Scalar(c,"SELECT COUNT(*) FROM CanonicalWork")) || Convert.ToInt32(Store.Scalar(c,"SELECT COUNT(*) FROM Tag"))!=Convert.ToInt32(Store.Scalar(c,"SELECT COUNT(*) FROM CanonicalTag"))) throw new InvalidDataException("作品・タグの統合関係に循環があります。");
        if (Convert.ToInt32(Store.Scalar(c,"SELECT COUNT(*) FROM MediaSource ms JOIN ArchiveMember am ON am.id=ms.memberId WHERE ms.artifactId<>am.artifactId"))!=0) throw new InvalidDataException("動画とアーカイブ内部項目の対応が不正です。");
        if(Convert.ToInt32(Store.Scalar(c,"SELECT COUNT(*) FROM Installation i JOIN Release r ON r.id=i.releaseId WHERE NOT EXISTS(SELECT 1 FROM ReleaseArtifact ra WHERE ra.releaseId=r.id AND ra.artifactId=i.artifactId) OR NOT EXISTS(SELECT 1 FROM WorkArtifact wa JOIN CanonicalWork cw ON cw.id=wa.workId WHERE cw.canonicalId=r.workId AND wa.artifactId=i.artifactId)"))!=0)throw new InvalidDataException("配置・版・作品の保管物対応が不正です。");
        if(Convert.ToInt32(Store.Scalar(c,"SELECT COUNT(*) FROM MediaSource ms JOIN MediaItem m ON m.id=ms.mediaId WHERE NOT EXISTS(SELECT 1 FROM WorkArtifact wa JOIN CanonicalWork cw ON cw.id=wa.workId WHERE cw.canonicalId=m.workId AND wa.artifactId=ms.artifactId)"))!=0)throw new InvalidDataException("動画の現在の親に保管物対応がありません。");
        if(Convert.ToInt32(Store.Scalar(c,"SELECT COUNT(*) FROM SaveProfile p JOIN Installation i ON i.id=p.installationId WHERE p.releaseId<>i.releaseId"))!=0)throw new InvalidDataException("セーブ対象と配置の版が一致しません。");
        if(version>=10 && Convert.ToInt32(Store.Scalar(c,"SELECT COUNT(*) FROM WorkMetadata m JOIN SourceRecord s ON s.id=m.sourceId JOIN CanonicalWork mw ON mw.id=m.workId LEFT JOIN CanonicalWork sw ON sw.id=s.workId WHERE sw.canonicalId IS NULL OR mw.canonicalId<>sw.canonicalId"))!=0)throw new InvalidDataException("作品メタデータと出典の親が一致しません。");
    }
    static SqliteConnection Connection(string path, SqliteOpenMode mode) { var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Files.NativePath(path), Mode = mode, Pooling = false, ForeignKeys = true, DefaultTimeout = 10,Vfs=OperatingSystem.IsWindows()?"win32-longpath":"" }.ToString()); c.Open(); return c; }
    static async Task CopyProof(string sourceRoot, string destinationRoot, FileProof proof, string relative, CancellationToken ct)
    {
        string source = Path.Combine(sourceRoot, Files.SafeRelative(proof.Path)); string destination = Path.Combine(destinationRoot, Files.SafeRelative(relative)); Files.RejectLinkAncestors(source); Files.RejectLinkAncestors(destination); Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        await using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, true))
        await using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, true)) { await input.CopyToAsync(output, ct); output.Flush(true); }
        if (new FileInfo(destination).Length != proof.Bytes || await Files.Hash(destination, ct) != proof.Sha256) throw new InvalidDataException("バックアップコピーの内容が一致しません: " + proof.Path);
    }
    static async Task WriteJson(string path, object value, CancellationToken ct) { await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, true); await JsonSerializer.SerializeAsync(file, value, new JsonSerializerOptions { WriteIndented = true }, ct); file.Flush(true); }
    string Begin(string kind, string output, string stage, object parameters)
    {
        using var c = store.Open(); using var t = c.BeginTransaction();
        string id = Store.Scalar(c, "SELECT id FROM Job WHERE kind=$kind AND target=$output", t, ("$kind", kind), ("$output", output)) as string ?? Store.Id();
        var prior = Store.Read(c, "SELECT state,phase,stagePath,outputPath,manifest,error FROM Job WHERE id=$id", r => new { State = r.GetString(0), Phase = r.GetString(1), Stage = r.IsDBNull(2) ? null : r.GetString(2), Output = r.IsDBNull(3) ? null : r.GetString(3), Manifest = r.IsDBNull(4) ? null : r.GetString(4), Error = r.IsDBNull(5) ? null : r.GetString(5) }, t, ("$id", id)).SingleOrDefault();
        if (prior != null) Tags.Audit(c, t, "job-retry", id, prior);
        Store.Exec(c, "INSERT INTO Job(id,kind,target,state,phase,stagePath,outputPath,updatedUtc) VALUES($id,$kind,$output,'running','copying',$stage,$output,$now) ON CONFLICT(kind,target) DO UPDATE SET state='running',phase='copying',stagePath=excluded.stagePath,outputPath=excluded.outputPath,manifest=NULL,error=NULL,updatedUtc=excluded.updatedUtc", t, ("$id", id), ("$kind", kind), ("$stage", stage), ("$output", output), ("$now", Store.Now()));
        Tags.Audit(c, t, "job-parameters", id, parameters); t.Commit(); return id;
    }

    public async Task<string> Retry(string jobId, CancellationToken ct = default)
    {
        await Recover(ct); using var c = store.Open();
        var job = Store.Read(c, "SELECT kind,target,state,phase FROM Job WHERE id=$id", r => (Kind: r.GetString(0), Target: r.GetString(1), State: r.GetString(2),Phase:r.GetString(3)), null, ("$id", jobId)).Single();
        if (job.Kind is not ("app-backup" or "app-restore")) throw new ArgumentException("バックアップ・復旧のジョブを選択してください。");
        if (job.State == "complete") return job.Target;
        if(job.Phase=="restore-review")throw new InvalidDataException("全体復旧前の途中操作です。設定画面で現在の管理領域からバックアップ先・空の復旧先を選択してください。");
        if (job.Kind == "app-backup") return await Create(Path.GetDirectoryName(job.Target)!, ct);
        string parameters = Store.Scalar(c, "SELECT detail FROM AuditEvent WHERE kind='job-parameters' AND targetId=$id ORDER BY createdUtc DESC LIMIT 1", null, ("$id", jobId)) as string ?? throw new InvalidDataException("元のバックアップを設定画面で選択し、空の復旧先を指定してください。");
        using var document = JsonDocument.Parse(parameters);
        return await Restore(document.RootElement.GetProperty("packageDirectory").GetString()!, job.Target, ct);
    }
    void Phase(string id, string phase, FileProof[] manifest) { using var c = store.Open(); Store.Exec(c, "UPDATE Job SET phase=$phase,manifest=$manifest,updatedUtc=$now WHERE id=$id", null, ("$id", id), ("$phase", phase), ("$manifest", JsonSerializer.Serialize(manifest)), ("$now", Store.Now())); }
    void Finish(string id, string state, string? error) { using var c = store.Open(); Store.Exec(c, "UPDATE Job SET state=$state,error=$error,updatedUtc=$now WHERE id=$id", null, ("$id", id), ("$state", state), ("$error", error), ("$now", Store.Now())); }
    static async Task PublishRestore(string stage, string output, FileProof[] proofs, CancellationToken ct)
    {
        await Files.Verify(stage, proofs, ct); Files.RejectLinkAncestors(output);
        if (Directory.Exists(output))
        {
            if (Directory.EnumerateFileSystemEntries(output).Any()) throw new IOException("復旧先にファイルが作成されています。上書きせず保留します。");
            // No files are deleted: retain the user's empty directory as a separate receipt.
            Directory.Move(output, output + ".empty-before-restore-" + Store.Id());
        }
        Directory.Move(stage, output);
    }
}
