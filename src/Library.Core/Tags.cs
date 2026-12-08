using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace Library.Core;

public sealed class Tags(Store store)
{
    public void Rename(string id, string name)
    {
        name = Validate(name);
        using var c = store.Open();
        using var t = c.BeginTransaction();
        id = Canonical(c, id, t);
        var normalized = Catalog.NormalizeTag(name);
        var existing = Lookup(c, normalized, t);
        if (existing != null && existing != id) throw new InvalidOperationException("その名称・別名は別のタグに使用されています。統合対象を確認してください。");
        var prior = Store.Scalar(c, "SELECT normalized FROM Tag WHERE id=$id", t, ("$id", id)) as string;
        Store.Exec(c, "INSERT OR IGNORE INTO TagAlias VALUES($name,$id);UPDATE Tag SET name=$display,normalized=$normalized WHERE id=$id", t, ("$name", prior), ("$id", id), ("$display", name), ("$normalized", normalized));
        Audit(c, t, "tag-rename", id, new { name, prior });
        t.Commit();
    }

    public void AddAlias(string id, string alias)
    {
        alias = Validate(alias);
        using var c = store.Open();
        using var t = c.BeginTransaction();
        id = Canonical(c, id, t);
        string normalized = Catalog.NormalizeTag(alias);
        var existing = Lookup(c, normalized, t);
        if (existing != null && existing != id) throw new InvalidOperationException("その別名は別のタグに使用されています。");
        Store.Exec(c, "INSERT OR IGNORE INTO TagAlias VALUES($name,$id)", t, ("$name", normalized), ("$id", id));
        Audit(c, t, "tag-alias", id, new { alias });
        t.Commit();
    }

    public int Merge(string source, string destination)
    {
        using var c = store.Open();
        using var t = c.BeginTransaction();
        source = Canonical(c, source, t);
        destination = Canonical(c, destination, t);
        if (source == destination) throw new InvalidOperationException("同じタグです。");
        string name = (string)Store.Scalar(c, "SELECT normalized FROM Tag WHERE id=$id", t, ("$id", source))!;
        int count = Convert.ToInt32(Store.Scalar(c, "SELECT COUNT(*) FROM EffectiveTag WHERE tagId=$id", t, ("$id", source)));
        // Existing references retain their original UUID; the display view resolves the explicit merge.
        Store.Exec(c, "INSERT OR IGNORE INTO TagAlias VALUES($name,$id);UPDATE Tag SET mergedInto=$target,normalized=$retired WHERE id=$id", t, ("$name", name), ("$id", source), ("$target", destination), ("$retired", name + "|MERGED:" + source));
        Audit(c, t, "tag-merge", source, new { destination, count });
        t.Commit();
        return count;
    }

    public void SetAutomatic(string type, string target, string provider, IEnumerable<string> names)
    {
        if (type is not ("work" or "media") || string.IsNullOrWhiteSpace(provider)) throw new ArgumentException("タグ対象と取得元を指定してください。");
        using var c = store.Open();
        using var t = c.BeginTransaction();
        SetAutomatic(c, t, type, target, provider, names);
        t.Commit();
    }

    internal static void SetAutomatic(SqliteConnection c, SqliteTransaction t, string type, string target, string provider, IEnumerable<string> names)
    {
        if (type is not ("work" or "media") || string.IsNullOrWhiteSpace(provider)) throw new ArgumentException("タグ対象と取得元を指定してください。");
        if (type == "work") target = Store.WorkId(c, target, t);
        if (Store.Scalar(c, $"SELECT id FROM {(type == "work" ? "Work" : "MediaItem")} WHERE id=$id", t, ("$id", target)) == null) throw new KeyNotFoundException("対象がありません。");
        Store.Exec(c, "DELETE FROM TagAssignment WHERE targetType=$type AND targetId=$target AND origin='source' AND source=$provider", t, ("$type", type), ("$target", target), ("$provider", provider));
        foreach (var name in names.Select(Validate).DistinctBy(Catalog.NormalizeTag))
        {
            string normalized = Catalog.NormalizeTag(name);
            string? id = Lookup(c, normalized, t);
            if (id == null)
            {
                id = Store.Id();
                Store.Exec(c, "INSERT INTO Tag(id,name,normalized) VALUES($id,$name,$normalized)", t, ("$id", id), ("$name", name), ("$normalized", normalized));
            }
            Store.Exec(c, "INSERT OR IGNORE INTO TagAssignment VALUES($type,$target,$id,'source',$provider)", t, ("$type", type), ("$target", target), ("$id", id), ("$provider", provider));
        }
    }

    public TagOrigin[] Origins(string type, string target)
    {
        using var c = store.Open();
        if (type == "work") target = Store.WorkId(c, target);
        return Store.Read(c, """
            SELECT t.id,t.name,a.origin,a.source FROM TagAssignment a JOIN CanonicalTag m ON m.id=a.tagId JOIN Tag t ON t.id=m.canonicalId WHERE a.targetType=$type AND a.targetId=$id
            UNION SELECT t.id,t.name,'manual-'||o.action,'' FROM TagOverride o JOIN CanonicalTag m ON m.id=o.tagId JOIN Tag t ON t.id=m.canonicalId WHERE o.targetType=$type AND o.targetId=$id
            UNION SELECT t.id,t.name,'inherited',mi.workId FROM MediaItem mi JOIN EffectiveTag et ON et.targetType='work' AND et.targetId=mi.workId JOIN Tag t ON t.id=et.tagId WHERE $type='media' AND mi.id=$id
            ORDER BY 2,3
            """, r => new TagOrigin(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3)), null, ("$type", type), ("$id", target)).ToArray();
    }

    static string Validate(string name)
    {
        name = name.Trim();
        if (name.Length is < 1 or > 100) throw new ArgumentException("タグ名・別名は1〜100文字です。");
        return name;
    }
    static string Canonical(SqliteConnection c, string id, SqliteTransaction t) => Store.Scalar(c, "SELECT canonicalId FROM CanonicalTag WHERE id=$id", t, ("$id", id)) as string ?? throw new KeyNotFoundException("タグがありません。");
    static string? Lookup(SqliteConnection c, string name, SqliteTransaction t) => Store.Scalar(c, "SELECT canonicalId FROM CanonicalTag WHERE id IN(SELECT id FROM Tag WHERE normalized=$name UNION SELECT tagId FROM TagAlias WHERE normalized=$name)", t, ("$name", name)) as string;
    internal static void Audit(SqliteConnection c, SqliteTransaction t, string kind, string target, object detail) => Store.Exec(c, "INSERT INTO AuditEvent VALUES($id,$kind,$target,$detail,$now)", t, ("$id", Store.Id()), ("$kind", kind), ("$target", target), ("$detail", JsonSerializer.Serialize(detail)), ("$now", Store.Now()));
}

public record TagOrigin(string Id, string Name, string Origin, string Source);
