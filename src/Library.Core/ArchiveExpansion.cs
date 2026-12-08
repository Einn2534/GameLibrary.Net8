using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Library.Core;

internal sealed class ArchiveExpansion(Store store, ImportJobJournal jobs)
{
    const string PendingPublication = "kind='expand' AND phase IN('verified','published') AND state!='complete'";

    public async Task<string> Expand(string artifact, string password, CancellationToken ct, Action<string> boundary)
    {
        using var publication = await store.ProtectPublication(ct);
        await store.Mutation.WaitAsync(ct);
        string? job = null;
        ExpansionReporter? progress = null;
        try
        {
            progress = new(store, artifact);
            progress.Report("preparing");
            await RecoverLocked(ct);
            using var artifactUse = await store.ProtectArtifact(artifact, ct);
            CheckPendingJobs(artifact);
            job = jobs.Begin("expand", artifact, "waiting");

            using var c = store.Open();
            var a = Store.Read(c, "SELECT sha256,bytes,format FROM Artifact WHERE id=$id",
                r => (Hash: r.GetString(0), Bytes: r.GetInt64(1), Format: r.GetString(2)), null, ("$id", artifact)).Single();
            var current = Store.Read(c, "SELECT root,manifest FROM Materialization WHERE artifactId=$id",
                r => (Root: r.GetString(0), Manifest: r.GetString(1)), null, ("$id", artifact)).SingleOrDefault();
            if (current.Root != null && Directory.Exists(current.Root) &&
                await TryUseExisting(c, artifact, job, current.Root, current.Manifest, ct, progress, boundary))
                return current.Root;
            if (a.Format == "folder" || Files.MediaExtensions.Contains(a.Format))
                throw new FileNotFoundException("参照ファイルが不在です。所在を選択して再登録してください。");

            string source = await FindSource(c, artifact, a.Bytes, a.Hash, ct, progress);
            var settings = store.GetSettings();
            string root = Path.GetFullPath(settings.ExpandedRoot);
            Files.RejectLinkAncestors(root);
            Directory.CreateDirectory(root);
            Files.RejectLinks(root);
            string container = Path.Combine(root, ".staging", job + "-" + Store.Id());
            string stage = Path.Combine(container, "files");
            string input = Path.Combine(container, "input" + a.Format);
            string output = current.Root ?? Path.Combine(root, artifact);
            if (Directory.Exists(output) && current.Root == null)
                throw new IOException("登録されていない公開先が既にあります。保持して確認を求めます: " + output);
            Files.RejectLinkAncestors(stage);
            Directory.CreateDirectory(stage);
            Files.RejectLinks(container);

            jobs.Phase(job, "copying", stage, output);
            progress.Report("copying", 0, a.Bytes);
            boundary("copying");
            await CopyArchive(source, input, a.Bytes, ct, progress, boundary);
            progress.Report("verifying-archive", 0, a.Bytes);
            if (new FileInfo(input).Length != a.Bytes || await Files.Hash(input, ct, progress.Hash("verifying-archive", a.Bytes)) != a.Hash)
                throw new InvalidDataException("保管物の内容が登録時と異なります。元ファイルは保持しています。");

            progress.Report("inspecting");
            password = ArchivePasswords.Resolve(store, password);
            var tool = new ArchiveTool(settings);
            var entries = await tool.List(input, password, ct);
            long required = entries.Sum(e => e.Bytes);
            int fileCount = entries.Count(e => !e.Directory);
            if (required > new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace)
                throw new IOException("展開先の空き容量が不足しています。");
            jobs.Phase(job, "extracting", stage, output);
            progress.Report("extracting", 0, required, 0, fileCount, 0);
            boundary("extracting");
            await tool.Extract(input, stage, password, ct, progress.Enabled
                ? p => progress.Report("extracting", p.Bytes, required, p.Files, fileCount, p.Percent, p.File)
                : null, entries);
            jobs.Phase(job, "verifying", stage, output);
            progress.Report("verifying-content", 0, required, 0, fileCount);
            var manifest = await Files.Inventory(stage, ct, progress.Scan("verifying-content", required));
            var expected = entries.Where(e => !e.Directory).OrderBy(e => e.Path, StringComparer.Ordinal).Select(e => (e.Path, e.Bytes));
            if (!expected.SequenceEqual(manifest.OrderBy(f => f.Path, StringComparer.Ordinal).Select(f => (f.Path, f.Bytes))))
                throw new InvalidDataException("展開結果が内部構成と一致しません。");
            string json = JsonSerializer.Serialize(manifest);
            jobs.Phase(job, "verified", stage, output, json);
            boundary("verified");
            ct.ThrowIfCancellationRequested();
            var result = new ExpansionPublication(store, artifact, output, manifest);
            await result.PublishAndCommit(stage, job, ct, progress,
                onPublished: () =>
                {
                    jobs.Phase(job, "published", stage, output, json);
                    boundary("published");
                },
                onCommitted: () =>
                {
                    boundary("db-committed");
                    File.Delete(input);
                    if (Directory.Exists(container) && !Directory.EnumerateFileSystemEntries(container).Any())
                        Directory.Delete(container);
                    progress.End("complete");
                });
            return output;
        }
        catch (Exception e)
        {
            string state = e is OperationCanceledException ? "cancelled" : "failed";
            if (job != null)
            {
                using var c = store.Open();
                Store.Exec(c, "UPDATE Job SET state=$state,error=$e,updatedUtc=$now WHERE id=$id",
                    null, ("$state", state), ("$e", e.Message), ("$now", Store.Now()), ("$id", job));
            }
            progress?.End(state);
            throw;
        }
        finally { store.Mutation.Release(); }
    }

    void CheckPendingJobs(string artifact)
    {
        using var c = store.Open();
        if (Convert.ToInt32(Store.Scalar(c, "SELECT COUNT(*) FROM Job WHERE kind='storage-delete' AND target=$a AND state!='complete' AND phase IN('delete-verified','delete-quarantined','delete-files-removed')",
            null, ("$a", artifact))) > 0)
            throw new InvalidDataException("配置の削除途中です。ストレージジョブの復旧・再試行を完了してから再展開してください。");
        var pending = Store.Read(c, "SELECT stagePath,outputPath FROM Job WHERE " + PendingPublication + " AND target=$a",
            r => (Stage: r.GetString(0), Output: r.GetString(1)), null, ("$a", artifact)).SingleOrDefault();
        if (pending.Stage != null && (Directory.Exists(pending.Stage) || Directory.Exists(pending.Output)))
            throw new InvalidDataException("検証済み展開の復旧が保留されています。ジョブの失敗理由と公開先を確認してください。既存内容と復旧記録を保持しています。");
    }

    async Task<bool> TryUseExisting(SqliteConnection c, string artifact, string job, string root, string manifest,
        CancellationToken ct, ExpansionReporter progress, Action<string> boundary)
    {
        var previous = JsonSerializer.Deserialize<FileProof[]>(manifest)!;
        Files.RejectLinks(root);
        var output = new ExpansionPublication(store, artifact, root, previous);
        var files = output.ImmutableFiles();
        long done = 0, total = files.Sum(f => f.Bytes);
        int count = 0;
        bool missing = false;
        progress.Report("verifying-existing", 0, total, 0, files.Length);
        foreach (var f in files)
        {
            string path = Path.Combine(root, Files.SafeRelative(f.Path));
            if (!File.Exists(path)) { missing = true; continue; }
            if (new FileInfo(path).Length != f.Bytes || await Files.Hash(path, ct, progress.Enabled
                ? part => progress.Report("verifying-existing", done + part, total, count, files.Length, file: f.Path)
                : null) != f.Sha256)
                throw new InvalidDataException("既存ファイルが変更されています。保持したまま再展開を保留します: " + f.Path);
            done += f.Bytes;
            progress.Report("verifying-existing", done, total, ++count, files.Length, file: f.Path);
        }
        if (missing) return false;
        var immutable = output.ImmutableFiles();
        boundary("cached-verified");
        await output.VerifyAndRecord(immutable, ct, progress, () =>
        {
            using var t = c.BeginTransaction();
            MediaAnalysis.EnqueueReady(c, t, artifact);
            t.Commit();
            jobs.Finish(job, "complete", "committed", null);
            progress.End("complete");
        });
        return true;
    }

    static async Task<string> FindSource(SqliteConnection c, string artifact, long bytes, string hash, CancellationToken ct, ExpansionReporter progress)
    {
        foreach (string path in Store.Read(c, "SELECT path FROM FileLocation WHERE artifactId=$id ORDER BY verifiedUtc DESC",
            r => r.GetString(0), null, ("$id", artifact)))
        {
            string state = "missing";
            try
            {
                if (File.Exists(path))
                {
                    Files.RejectLinks(path);
                    progress.Report("checking-archive", 0, bytes);
                    state = new FileInfo(path).Length == bytes && await Files.Hash(path, ct, progress.Hash("checking-archive", bytes)) == hash
                        ? "present" : "changed";
                }
            }
            catch (IOException) { state = "unreadable"; }
            catch (UnauthorizedAccessException) { state = "unreadable"; }
            Store.Exec(c, "UPDATE FileLocation SET state=$state,verifiedUtc=$now WHERE artifactId=$a AND path=$path",
                null, ("$state", state), ("$now", Store.Now()), ("$a", artifact), ("$path", path));
            if (state == "present") return path;
        }
        throw new FileNotFoundException("保管物が不在です。ドライブを接続するか同一保管物を再登録してください。");
    }

    static async Task CopyArchive(string source, string input, long bytes, CancellationToken ct, ExpansionReporter progress, Action<string> boundary)
    {
        await using var from = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, true);
        await using var to = new FileStream(input, FileMode.Create, FileAccess.Write, FileShare.None, 131072, true);
        var buffer = new byte[131072];
        long copied = 0;
        int n;
        while ((n = await from.ReadAsync(buffer, ct)) > 0)
        {
            await to.WriteAsync(buffer.AsMemory(0, n), ct);
            copied += n;
            progress.Report("copying", copied, bytes);
            boundary("copy-progress");
        }
        to.Flush(true);
    }

    public async Task Recover(CancellationToken ct)
    {
        using var publication = await store.ProtectPublication(ct);
        await store.Mutation.WaitAsync(ct);
        try { await RecoverLocked(ct); }
        finally { store.Mutation.Release(); }
    }

    async Task RecoverLocked(CancellationToken ct)
    {
        using var c = store.Open();
        var pending = Store.Read(c, "SELECT id,target,phase,stagePath,outputPath,manifest FROM Job WHERE " + PendingPublication,
            r => (Id: r.GetString(0), Artifact: r.GetString(1), Phase: r.GetString(2),
                  Stage: r.GetString(3), Output: r.GetString(4), Manifest: r.GetString(5)));
        foreach (var j in pending)
        {
            try
            {
                using var artifactUse = await store.ProtectArtifact(j.Artifact, ct);
                var manifest = JsonSerializer.Deserialize<FileProof[]>(j.Manifest)!;
                if (Directory.Exists(j.Output) || Directory.Exists(j.Stage))
                    await new ExpansionPublication(store, j.Artifact, j.Output, manifest).PublishAndCommit(j.Stage, j.Id, ct);
                else
                    jobs.Finish(j.Id, "failed", j.Phase, "検証済みの展開内容が不在です。再試行してください。");
            }
            catch (Exception e) { jobs.Finish(j.Id, "failed", j.Phase, e.Message); }
        }
        Store.Exec(c, "UPDATE Job SET state='interrupted',error='前回の処理が中断しました。再試行できます。',updatedUtc=$now WHERE state='running' AND kind IN('import','expand')",
            null, ("$now", Store.Now()));
    }
}
