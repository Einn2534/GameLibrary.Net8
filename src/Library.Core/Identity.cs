using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace Library.Core;

public record IdentityCandidate(string LeftId, string RightId, string LeftTitle, string RightTitle, string Reason, bool Conflict);
public record DecisionRow(string Id, string LeftId, string RightId, string Decision, string Evidence, bool Active, string CreatedUtc);

public sealed class Identity(Store store)
{
    record Assignment(string Type, string Target, string Tag, string Origin, string Source);
    record Override(string Type, string Target, string Tag, string Action);
    record Link(string Artifact, string? Release);
    record MergeSnapshot(string[] Media, string[] Releases, Link[] CopiedLinks, Assignment[] BeforeAssignments, Override[] BeforeOverrides, Assignment[] AfterAssignments, Override[] AfterOverrides, Link[]? BeforeLinks=null);

    public string Resolve(string id)
    {
        using var c = store.Open();
        return Canonical(c, id);
    }

    public IdentityCandidate[] Candidates()
    {
        using var c = store.Open();
        return Store.Read(c, """
            WITH Pairs AS (
              SELECT a.id leftId,b.id rightId,'タイトル一致（候補のみ）' reason,0 conflict FROM Work a JOIN Work b ON a.id<b.id AND a.title=b.title COLLATE NOCASE WHERE a.mergedInto IS NULL AND b.mergedInto IS NULL
              UNION
              SELECT ca.canonicalId,cb.canonicalId,'同じ名前空間・商品種別の外部IDが複数作品に対応',1 FROM ExternalIdentity a JOIN ExternalIdentity b ON a.provider=b.provider AND a.externalId=b.externalId AND a.productType=b.productType JOIN CanonicalWork ca ON ca.id=a.workId JOIN CanonicalWork cb ON cb.id=b.workId WHERE ca.canonicalId<cb.canonicalId
              UNION
              SELECT ai.workId,bi.workId,'内部動画の内容ハッシュが一致（作品候補のみ）',0 FROM MediaSource ms1 JOIN ArchiveMember am ON am.id=ms1.memberId JOIN ArchiveMember bm ON am.sha256=bm.sha256 AND am.bytes=bm.bytes JOIN MediaSource ms2 ON ms2.memberId=bm.id JOIN MediaItem ai ON ai.id=ms1.mediaId JOIN MediaItem bi ON bi.id=ms2.mediaId JOIN Work aw ON aw.id=ai.workId JOIN Work bw ON bw.id=bi.workId WHERE am.sha256 IS NOT NULL AND aw.id<bw.id AND aw.mergedInto IS NULL AND bw.mergedInto IS NULL
            )
            SELECT p.leftId,p.rightId,a.title,b.title,group_concat(DISTINCT p.reason),MAX(p.conflict) FROM Pairs p JOIN Work a ON a.id=p.leftId JOIN Work b ON b.id=p.rightId
            WHERE NOT EXISTS(SELECT 1 FROM IdentityDecision d JOIN CanonicalWork dl ON dl.id=d.leftId JOIN CanonicalWork dr ON dr.id=d.rightId WHERE d.active=1 AND d.decision='different' AND ((dl.canonicalId=p.leftId AND dr.canonicalId=p.rightId) OR (dr.canonicalId=p.leftId AND dl.canonicalId=p.rightId)))
            GROUP BY p.leftId,p.rightId ORDER BY MAX(p.conflict) DESC,a.title,b.title LIMIT 200
            """, r => new IdentityCandidate(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetBoolean(5))).ToArray();
    }

    public string DecideDifferent(string left, string right, string evidence)
    {
        using var c = store.Open();
        using var t = c.BeginTransaction();
        left = Canonical(c, left, t); right = Canonical(c, right, t);
        if (left == right) throw new InvalidOperationException("同一作品内です。先に統合を取り消すか分割してください。");
        string id = Store.Id();
        Store.Exec(c, "INSERT INTO IdentityDecision VALUES($id,$left,$right,'different',$evidence,NULL,1,$now)", t, ("$id", id), ("$left", left), ("$right", right), ("$evidence", Evidence(evidence)), ("$now", Store.Now()));
        t.Commit(); return id;
    }

    public string Merge(string source, string target, string evidence)
    {
        using var c = store.Open();
        using var t = c.BeginTransaction();
        source = Canonical(c, source, t); target = Canonical(c, target, t);
        if (source == target) throw new InvalidOperationException("同じ作品です。");
        if (Convert.ToInt32(Store.Scalar(c, "SELECT COUNT(*) FROM IdentityDecision d JOIN CanonicalWork dl ON dl.id=d.leftId JOIN CanonicalWork dr ON dr.id=d.rightId WHERE active=1 AND decision='different' AND ((dl.canonicalId=$a AND dr.canonicalId=$b) OR (dl.canonicalId=$b AND dr.canonicalId=$a))", t, ("$a", source), ("$b", target))) > 0) throw new InvalidOperationException("別作品として確定済みです。判断履歴から取り消した後に再検討してください。");
        var media = Store.Read(c, "SELECT id FROM MediaItem WHERE workId=$id ORDER BY id", r => r.GetString(0), t, ("$id", source)).ToArray();
        var releases = Store.Read(c, "SELECT id FROM Release WHERE workId=$id ORDER BY id", r => r.GetString(0), t, ("$id", source)).ToArray();
        var links = Store.Read(c, "SELECT artifactId,releaseId FROM WorkArtifact WHERE workId=$source AND artifactId NOT IN(SELECT artifactId FROM WorkArtifact WHERE workId=$target) ORDER BY artifactId", r => new Link(r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1)), t, ("$source", source), ("$target", target)).ToArray();
        var beforeAssignments = Assignments(c, target, t); var beforeOverrides = Overrides(c, target, t);
        var beforeLinks=Store.Read(c,"SELECT artifactId,releaseId FROM WorkArtifact WHERE workId=$id ORDER BY artifactId",r=>new Link(r.GetString(0),r.IsDBNull(1)?null:r.GetString(1)),t,("$id",target)).ToArray();
        Store.Exec(c, """
            INSERT OR IGNORE INTO WorkArtifact SELECT $target,artifactId,releaseId FROM WorkArtifact WHERE workId=$source;
            UPDATE MediaItem SET workId=$target WHERE workId=$source;
            UPDATE Release SET workId=$target WHERE workId=$source;
            INSERT OR IGNORE INTO TagAssignment SELECT targetType,$target,tagId,origin,source FROM TagAssignment WHERE targetType='work' AND targetId=$source;
            INSERT INTO TagOverride SELECT targetType,$target,tagId,action FROM TagOverride WHERE targetType='work' AND targetId=$source
              ON CONFLICT(targetType,targetId,tagId) DO UPDATE SET action=CASE WHEN TagOverride.action='exclude' OR excluded.action='exclude' THEN 'exclude' ELSE 'add' END;
            UPDATE Work SET mergedInto=$target,manual=1,updatedUtc=$now WHERE id=$source;
            UPDATE Work SET updatedUtc=$now WHERE id=$target;
            """, t, ("$source", source), ("$target", target), ("$now", Store.Now()));
        var snapshot = new MergeSnapshot(media, releases, links, beforeAssignments, beforeOverrides, Assignments(c, target, t), Overrides(c, target, t),beforeLinks);
        string id = Store.Id();
        Store.Exec(c, "INSERT INTO IdentityDecision VALUES($id,$left,$right,'same',$evidence,$before,1,$now)", t, ("$id", id), ("$left", source), ("$right", target), ("$evidence", Evidence(evidence)), ("$before", JsonSerializer.Serialize(snapshot)), ("$now", Store.Now()));
        t.Commit(); return id;
    }

    public void Undo(string decision)
    {
        using var c = store.Open();
        using var t = c.BeginTransaction();
        var row = Store.Read(c, "SELECT leftId,rightId,decision,beforeJson FROM IdentityDecision WHERE id=$id AND active=1", r => (Source: r.GetString(0), Target: r.GetString(1), Kind: r.GetString(2), Json: r.IsDBNull(3) ? null : r.GetString(3)), t, ("$id", decision)).SingleOrDefault();
        if (row.Source == null) throw new KeyNotFoundException("有効な判断履歴がありません。");
        if (row.Kind == "same")
        {
            var snapshot = JsonSerializer.Deserialize<MergeSnapshot>(row.Json!)!;
            if ((Store.Scalar(c, "SELECT mergedInto FROM Work WHERE id=$id", t, ("$id", row.Source)) as string) != row.Target || Canonical(c, row.Target, t) != row.Target) throw new InvalidOperationException("後続の統合を先に取り消してください。");
            if (!Assignments(c, row.Target, t).SequenceEqual(snapshot.AfterAssignments) || !Overrides(c, row.Target, t).SequenceEqual(snapshot.AfterOverrides)) throw new InvalidOperationException("統合後に親タグが変わっています。タグを保全するため、動画・版を選択して分割してください。");
            foreach (string id in snapshot.Media)
            {
                if ((Store.Scalar(c, "SELECT workId FROM MediaItem WHERE id=$id", t, ("$id", id)) as string) != row.Target) throw new InvalidOperationException("動画の所属が変更されています。分割内容を確認してください。");
                Store.Exec(c, "UPDATE MediaItem SET workId=$source WHERE id=$id", t, ("$source", row.Source), ("$id", id));
            }
            foreach (string id in snapshot.Releases)
            {
                if ((Store.Scalar(c, "SELECT workId FROM Release WHERE id=$id", t, ("$id", id)) as string) != row.Target) throw new InvalidOperationException("版の所属が変更されています。分割内容を確認してください。");
                Store.Exec(c, "UPDATE Release SET workId=$source WHERE id=$id", t, ("$source", row.Source), ("$id", id));
            }
            // Reimport while merged may add new artifacts. Rebuild the restored parent's
            // current release/media links, including those not present at merge time.
            Store.Exec(c,"INSERT OR IGNORE INTO WorkArtifact SELECT r.workId,ra.artifactId,r.id FROM Release r JOIN ReleaseArtifact ra ON ra.releaseId=r.id WHERE r.workId=$source;INSERT OR IGNORE INTO WorkArtifact SELECT m.workId,ms.artifactId,NULL FROM MediaItem m JOIN MediaSource ms ON ms.mediaId=m.id WHERE m.workId=$source",t,("$source",row.Source));
            var currentLinks=Store.Read(c,"SELECT artifactId,releaseId FROM WorkArtifact WHERE workId=$id",r=>new Link(r.GetString(0),r.IsDBNull(1)?null:r.GetString(1)),t,("$id",row.Source));
            foreach (var link in currentLinks.Concat(snapshot.CopiedLinks).DistinctBy(l=>l.Artifact))
            {
                bool needed = Convert.ToInt32(Store.Scalar(c, "SELECT COUNT(*) FROM MediaItem mi JOIN MediaSource ms ON ms.mediaId=mi.id WHERE mi.workId=$w AND ms.artifactId=$a", t, ("$w", row.Target), ("$a", link.Artifact))) > 0 || Convert.ToInt32(Store.Scalar(c, "SELECT COUNT(*) FROM Release r JOIN ReleaseArtifact ra ON ra.releaseId=r.id WHERE r.workId=$w AND ra.artifactId=$a", t, ("$w", row.Target), ("$a", link.Artifact))) > 0;
                if(snapshot.BeforeLinks?.Any(l=>l.Artifact==link.Artifact)==true)needed=true;
                if(snapshot.BeforeLinks==null&&!snapshot.CopiedLinks.Any(l=>l.Artifact==link.Artifact))needed=true;
                Store.Exec(c, needed ? "UPDATE WorkArtifact SET releaseId=NULL WHERE workId=$w AND artifactId=$a" : "DELETE FROM WorkArtifact WHERE workId=$w AND artifactId=$a", t, ("$w", row.Target), ("$a", link.Artifact));
            }
            Store.Exec(c, "DELETE FROM TagAssignment WHERE targetType='work' AND targetId=$id;DELETE FROM TagOverride WHERE targetType='work' AND targetId=$id", t, ("$id", row.Target));
            foreach (var a in snapshot.BeforeAssignments) Store.Exec(c, "INSERT INTO TagAssignment VALUES($type,$target,$tag,$origin,$source)", t, ("$type", a.Type), ("$target", a.Target), ("$tag", a.Tag), ("$origin", a.Origin), ("$source", a.Source));
            foreach (var o in snapshot.BeforeOverrides) Store.Exec(c, "INSERT INTO TagOverride VALUES($type,$target,$tag,$action)", t, ("$type", o.Type), ("$target", o.Target), ("$tag", o.Tag), ("$action", o.Action));
            Store.Exec(c, "UPDATE Work SET mergedInto=NULL,updatedUtc=$now WHERE id=$id", t, ("$id", row.Source), ("$now", Store.Now()));
        }
        Store.Exec(c, "UPDATE IdentityDecision SET active=0 WHERE id=$id", t, ("$id", decision));
        Tags.Audit(c, t, "identity-undo", decision, new { row.Source, row.Target });
        t.Commit();
    }

    public string SplitVideos(string source, string[] mediaIds, string title)
    {
        if (mediaIds.Length == 0 || string.IsNullOrWhiteSpace(title)) throw new ArgumentException("分割する動画と新しい動画集名を指定してください。");
        using var c = store.Open();
        using var t = c.BeginTransaction();
        source = Canonical(c, source, t);
        string target = Store.Id();
        Store.Exec(c, "INSERT INTO Work(id,title,kind,createdUtc,updatedUtc,manual) VALUES($id,$title,'video',$now,$now,1);INSERT OR IGNORE INTO WorkFieldManual VALUES($id,'title');INSERT OR IGNORE INTO WorkFieldManual VALUES($id,'kind');INSERT INTO TagAssignment SELECT targetType,$id,tagId,origin,source FROM TagAssignment WHERE targetType='work' AND targetId=$source;INSERT INTO TagOverride SELECT targetType,$id,tagId,action FROM TagOverride WHERE targetType='work' AND targetId=$source", t, ("$id", target), ("$title", title.Trim()), ("$source", source), ("$now", Store.Now()));
        foreach (string id in mediaIds.Distinct())
        {
            if ((Store.Scalar(c, "SELECT workId FROM MediaItem WHERE id=$id", t, ("$id", id)) as string) != source) throw new InvalidOperationException("選択動画の所属が変わりました。選択し直してください。");
            Store.Exec(c, "UPDATE MediaItem SET workId=$target WHERE id=$id;INSERT OR IGNORE INTO WorkArtifact SELECT $target,artifactId,NULL FROM MediaSource WHERE mediaId=$id", t, ("$target", target), ("$id", id));
        }
        Tags.Audit(c, t, "video-split", source, new { target, mediaIds });
        t.Commit(); return target;
    }

    public void EditRelease(string id, string version, string platform, string language, string edition, string role)
    {
        if (string.IsNullOrWhiteSpace(platform) || role is not ("base" or "patch" or "trial" or "dlc")) throw new ArgumentException("プラットフォームと役割を確認してください。");
        using var c = store.Open(); using var t = c.BeginTransaction();
        if (Store.Exec(c, "UPDATE Release SET version=$v,platform=$p,language=$l,edition=$e,role=$role WHERE id=$id", t, ("$v", version.Trim()), ("$p", platform.Trim()), ("$l", language.Trim()), ("$e", edition.Trim()), ("$role", role), ("$id", id)) != 1) throw new KeyNotFoundException("版がありません。");
        Tags.Audit(c, t, "release-edit", id, new { version, platform, language, edition, role });
        t.Commit();
    }

    public string SplitReleases(string source, string[] releaseIds, string title)
    {
        if (releaseIds.Length == 0 || string.IsNullOrWhiteSpace(title)) throw new ArgumentException("分割する版と新しい作品名を指定してください。");
        using var c = store.Open(); using var t = c.BeginTransaction();
        source = Canonical(c, source, t); string target = Store.Id();
        Store.Exec(c, "INSERT INTO Work(id,title,kind,createdUtc,updatedUtc,manual) VALUES($id,$title,'game',$now,$now,1);INSERT OR IGNORE INTO WorkFieldManual VALUES($id,'title');INSERT OR IGNORE INTO WorkFieldManual VALUES($id,'kind');INSERT INTO TagAssignment SELECT targetType,$id,tagId,origin,source FROM TagAssignment WHERE targetType='work' AND targetId=$source;INSERT INTO TagOverride SELECT targetType,$id,tagId,action FROM TagOverride WHERE targetType='work' AND targetId=$source", t, ("$id", target), ("$title", title.Trim()), ("$source", source), ("$now", Store.Now()));
        foreach (string id in releaseIds.Distinct())
        {
            if ((Store.Scalar(c, "SELECT workId FROM Release WHERE id=$id", t, ("$id", id)) as string) != source) throw new InvalidOperationException("選択した版の所属が変わりました。選択し直してください。");
            Store.Exec(c, "UPDATE Release SET workId=$target WHERE id=$id;INSERT OR IGNORE INTO WorkArtifact SELECT $target,artifactId,$id FROM ReleaseArtifact WHERE releaseId=$id;UPDATE WorkArtifact SET releaseId=NULL WHERE workId=$source AND releaseId=$id", t, ("$target", target), ("$source", source), ("$id", id));
        }
        Tags.Audit(c, t, "release-split", source, new { target, releaseIds });
        t.Commit(); return target;
    }

    public void SetExternalId(string work, string provider, string externalId, string productType, bool verified, string evidence)
    {
        if (new[] { provider, externalId, productType }.Any(string.IsNullOrWhiteSpace)) throw new ArgumentException("提供元・ID・商品種別が必要です。");
        using var c = store.Open(); using var t = c.BeginTransaction();
        work = Canonical(c, work, t);
        Store.Exec(c, "INSERT INTO ExternalIdentity VALUES($id,$w,$provider,$external,$type,$verified) ON CONFLICT(workId,provider,externalId,productType) DO UPDATE SET verified=excluded.verified", t, ("$id", Store.Id()), ("$w", work), ("$provider", provider.Trim()), ("$external", externalId.Trim()), ("$type", productType.Trim()), ("$verified", verified));
        Tags.Audit(c, t, "external-id", work, new { provider, externalId, productType, verified, evidence = Evidence(evidence) });
        t.Commit();
    }

    public DecisionRow[] History()
    {
        using var c = store.Open();
        return Store.Read(c, "SELECT id,leftId,rightId,decision,evidence,active,createdUtc FROM IdentityDecision ORDER BY createdUtc DESC LIMIT 200", r => new DecisionRow(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetBoolean(5), r.GetString(6))).ToArray();
    }
    static string Evidence(string text) => string.IsNullOrWhiteSpace(text) ? throw new ArgumentException("判断の根拠を入力してください。") : text.Trim();
    static string Canonical(SqliteConnection c, string id, SqliteTransaction? t = null) => Store.Scalar(c, "SELECT canonicalId FROM CanonicalWork WHERE id=$id", t, ("$id", id)) as string ?? throw new KeyNotFoundException("作品がありません。");
    static Assignment[] Assignments(SqliteConnection c, string id, SqliteTransaction t) => Store.Read(c, "SELECT targetType,targetId,tagId,origin,source FROM TagAssignment WHERE targetType='work' AND targetId=$id ORDER BY tagId,origin,source", r => new Assignment(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4)), t, ("$id", id)).ToArray();
    static Override[] Overrides(SqliteConnection c, string id, SqliteTransaction t) => Store.Read(c, "SELECT targetType,targetId,tagId,action FROM TagOverride WHERE targetType='work' AND targetId=$id ORDER BY tagId", r => new Override(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3)), t, ("$id", id)).ToArray();
}
