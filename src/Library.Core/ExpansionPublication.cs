using System.Text.Json;

namespace Library.Core;

// The verified manifest is sufficient to finish publication, even if the archive is now offline.
internal sealed class ExpansionPublication(Store store, string artifact, string output, FileProof[] manifest)
{
    public FileProof[] ImmutableFiles()
    {
        using var c = store.Open();
        var mutable = Store.Read(c, """
            SELECT p.relativePaths FROM SaveProfile p JOIN Installation i ON i.id=p.installationId
            WHERE i.artifactId=$a AND i.root=$root
            """, r => JsonSerializer.Deserialize<string[]>(r.GetString(0))!, null, ("$a", artifact), ("$root", output))
            .SelectMany(paths => paths).Select(Files.SafeRelative).ToArray();
        return manifest.Where(f => !mutable.Any(path =>
            f.Path.Equals(path, StringComparison.OrdinalIgnoreCase) ||
            f.Path.StartsWith(path + "/", StringComparison.OrdinalIgnoreCase))).ToArray();
    }

    // Keep every verified file read-locked while the caller records completion in SQLite.
    public async Task VerifyAndRecord(FileProof[] files, CancellationToken ct, ExpansionReporter? progress, Action record)
    {
        long total = progress == null ? 0 : files.Sum(f => f.Bytes);
        progress?.Report("verifying-output", 0, total, 0, files.Length);
        using var protection = Files.ProtectManifest(output, files, ct);
        await Files.Verify(output, files, ct, progress?.Scan("verifying-output", total));
        record();
    }

    public async Task PublishAndCommit(string stage, string job, CancellationToken ct,
        ExpansionReporter? progress = null, Action? onPublished = null, Action? onCommitted = null)
    {
        await PublishFiles(stage, ct, progress);
        onPublished?.Invoke();
        var files = ImmutableFiles();
        await VerifyAndRecord(files, ct, progress, () =>
        {
            if (progress != null)
            {
                long total = files.Sum(f => f.Bytes);
                progress.Report("committing", total, total, files.Length, files.Length);
            }
            Commit(job);
            onCommitted?.Invoke();
        });
    }

    async Task PublishFiles(string stage, CancellationToken ct, ExpansionReporter? progress)
    {
        Files.RejectLinkAncestors(output);
        if (Directory.Exists(output)) Files.RejectLinks(output);
        if (Directory.Exists(stage)) Files.RejectLinks(stage);
        if (!Directory.Exists(output))
        {
            progress?.Report("verifying-stage", 0, manifest.Sum(f => f.Bytes), 0, manifest.Length);
            await Files.Verify(stage, manifest, ct, progress?.Scan("verifying-stage", manifest.Sum(f => f.Bytes)));
            progress?.Report("publishing");
            Directory.Move(stage, output);
            return;
        }

        // Check the entire destination before moving anything. Recheck each file at repair time.
        var files = ImmutableFiles();
        long total = files.Sum(f => f.Bytes);
        async Task CheckPass(string phase, bool repairMissing)
        {
            long done = 0;
            int count = 0;
            progress?.Report(phase, 0, total, 0, files.Length);
            foreach (var f in files)
            {
                ct.ThrowIfCancellationRequested();
                string destination = Path.Combine(output, Files.SafeRelative(f.Path));
                Action<long>? report = progress?.Enabled == true
                    ? part => progress.Report(phase, done + part, total, count, files.Length, file: f.Path)
                    : null;
                if (File.Exists(destination))
                {
                    if (new FileInfo(destination).Length != f.Bytes || await Files.Hash(destination, ct, report) != f.Sha256)
                        throw new InvalidDataException("公開先の既存内容が異なります。上書きせず保留しました: " + f.Path);
                }
                else if (repairMissing)
                {
                    string source = Path.Combine(stage, f.Path);
                    if (!File.Exists(source) || new FileInfo(source).Length != f.Bytes || await Files.Hash(source, ct, report) != f.Sha256)
                        throw new InvalidDataException("復旧元の検証に失敗しました: " + f.Path);
                    Files.RejectLinkAncestors(destination);
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    File.Move(source, destination);
                }
                done += f.Bytes;
                progress?.Report(phase, done, total, ++count, files.Length, file: f.Path);
            }
        }

        await CheckPass("verifying-destination", repairMissing: false);
        await CheckPass("repairing", repairMissing: true);
    }

    void Commit(string job)
    {
        using var c = store.Open();
        using var t = c.BeginTransaction();
        Store.Exec(c, "INSERT INTO Materialization VALUES($a,$root,'complete',$manifest) ON CONFLICT(artifactId) DO UPDATE SET root=excluded.root,state='complete',manifest=excluded.manifest",
            t, ("$a", artifact), ("$root", output), ("$manifest", JsonSerializer.Serialize(manifest)));
        foreach (var f in manifest)
            Store.Exec(c, "UPDATE ArchiveMember SET sha256=$hash WHERE artifactId=$a AND path=$path",
                t, ("$hash", f.Sha256), ("$a", artifact), ("$path", f.Path));
        var releases = Store.Read(c, "SELECT ra.releaseId FROM ReleaseArtifact ra JOIN Release r ON r.id=ra.releaseId JOIN Work w ON w.id=r.workId WHERE ra.artifactId=$a AND w.kind IN('game','mixed') ORDER BY ra.releaseId",
            r => r.GetString(0), t, ("$a", artifact));
        string? existing = Store.Scalar(c, "SELECT id FROM Installation WHERE artifactId=$a AND root=$root", t, ("$a", artifact), ("$root", output)) as string;
        if (existing != null)
            Store.Exec(c, "UPDATE Installation SET state='available' WHERE id=$id", t, ("$id", existing));
        else if (releases.Count == 1)
            Store.Exec(c, "INSERT INTO Installation VALUES($id,$r,$a,$root,NULL,'available',1)", t,
                ("$id", Store.Id()), ("$r", releases.Single()), ("$a", artifact), ("$root", output));
        MediaAnalysis.EnqueueReady(c, t, artifact);
        Store.Exec(c, "UPDATE Job SET state='complete',phase='committed',error=NULL,updatedUtc=$now WHERE id=$id",
            t, ("$now", Store.Now()), ("$id", job));
        t.Commit();
    }
}
