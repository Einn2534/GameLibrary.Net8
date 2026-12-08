using Microsoft.Data.Sqlite;

namespace Library.Core;

public sealed partial class Catalog
{
    static bool IsTrigram(string text)=>text.EnumerateRunes().Take(3).Count()==3;
    static string WorkTextHits(string text)=>"""
        WITH RECURSIVE Hits(id) AS (
        """+(IsTrigram(text)?"SELECT workId FROM WorkSearch WHERE WorkSearch MATCH $fts UNION SELECT workId FROM AliasSearch WHERE AliasSearch MATCH $fts":"SELECT id FROM Work WHERE title LIKE $text ESCAPE '\\' OR description LIKE $text ESCAPE '\\' UNION SELECT workId FROM WorkAlias WHERE name LIKE $text ESCAPE '\\'")+"""
        ), Roots(id,mergedInto) AS (
        SELECT w.id,w.mergedInto FROM Work w JOIN Hits h ON h.id=w.id
        UNION SELECT w.id,w.mergedInto FROM Work w JOIN Roots r ON w.id=r.mergedInto)
        SELECT id FROM Roots WHERE mergedInto IS NULL
        """;
    static string MediaTextClause(string text)=>IsTrigram(text)
        ?"(m.rowid IN(SELECT rowid FROM MediaSearch WHERE MediaSearch MATCH $fts) OR m.id IN(SELECT mediaId FROM MediaPathSearch WHERE MediaPathSearch MATCH $fts))"
        :"(m.title LIKE $text ESCAPE '\\' OR EXISTS(SELECT 1 FROM MediaSource ms JOIN ArchiveMember am ON am.id=ms.memberId WHERE ms.mediaId=m.id AND am.path LIKE $text ESCAPE '\\'))";
    public string[] MatchingMediaIds(string workId,string text)
    {
        if(text.Length==0)return [];using var c=store.Open();using var snapshot=c.BeginTransaction(deferred:true);workId=Store.WorkId(c,workId,snapshot);
        string key=IsTrigram(text)?"$fts":"$text";string value=IsTrigram(text)?"\""+text.Replace("\"","\"\"")+"\"":Like(text);
        return Store.Read(c,"SELECT m.id FROM MediaItem m WHERE m.workId=$work AND "+MediaTextClause(text)+" ORDER BY m.ordinal,m.id",r=>r.GetString(0),snapshot,("$work",workId),(key,value)).ToArray();
    }
    static Dictionary<string,int> MatchingMediaCounts(SqliteConnection c,IEnumerable<string> workIds,string text,SqliteTransaction snapshot)
    {
        var works=workIds.Distinct().ToArray();if(text.Length==0||works.Length==0)return [];
        var rows=Store.Read(c,"SELECT m.workId,COUNT(*) FROM MediaItem m WHERE m.workId IN(SELECT value FROM json_each($ids)) AND "+MediaTextClause(text)+" GROUP BY m.workId",r=>(Work:r.GetString(0),Count:r.GetInt32(1)),snapshot,("$ids",System.Text.Json.JsonSerializer.Serialize(works)),(IsTrigram(text)?"$fts":"$text",IsTrigram(text)?"\""+text.Replace("\"","\"\"")+"\"":Like(text)));return rows.ToDictionary(r=>r.Work,r=>r.Count);
    }
    static void AddTagFilters(SearchRequest request, string targetPredicate, List<string> where, List<(string,object?)> args)
    {
        int index = 0;
        string MatchesTag(string name)
        {
            string parameter = "$tag" + index++;
            args.Add((parameter, NormalizeTag(name)));
            return $"""
                EXISTS (
                    SELECT 1 FROM EffectiveTag et JOIN Tag t ON t.id=et.tagId
                    WHERE {targetPredicate} AND (t.normalized={parameter} OR t.id IN (
                        SELECT canonicalId FROM CanonicalTag WHERE id IN (
                            SELECT id FROM Tag WHERE normalized={parameter}
                            UNION SELECT tagId FROM TagAlias WHERE normalized={parameter}
                        )
                    ))
                )
                """;
        }

        if (request.Tags is { Length: > 0 } included)
        {
            string matchMode = request.TagMode == "or" ? " OR " : " AND ";
            where.Add("(" + string.Join(matchMode, included.Select(MatchesTag)) + ")");
        }
        foreach (string tag in request.ExcludeTags ?? [])
            where.Add("NOT " + MatchesTag(tag));
    }

    public MediaSearchResult SearchMedia(SearchRequest q,string? workId=null)
    {
        using var c=store.Open();using var snapshot=c.BeginTransaction(deferred:true);var where=new List<string>{"w.mergedInto IS NULL"};var args=new List<(string,object?)>();
        if(workId!=null){where.Add("m.workId=$work");args.Add(("$work",Store.WorkId(c,workId,snapshot)));}
        if(IsTrigram(q.Text))
        {
            where.Add("("+MediaTextClause(q.Text)+" OR m.workId IN("+WorkTextHits(q.Text)+"))");args.Add(("$fts","\""+q.Text.Replace("\"","\"\"")+"\""));
        }
        else if(q.Text.Length>0)
        {
            where.Add("("+MediaTextClause(q.Text)+" OR m.workId IN("+WorkTextHits(q.Text)+"))");args.Add(("$text",Like(q.Text)));
        }
        if(q.State.Length>0){where.Add("av.state=$state");args.Add(("$state",q.State));}
        if(q.Kind.Length>0){where.Add("w.kind=$kind");args.Add(("$kind",q.Kind));}
        AddTagFilters(q, "et.targetType='media' AND et.targetId=m.id", where, args);
        string from=" FROM MediaItem m JOIN Work w ON w.id=m.workId JOIN MediaAvailability av ON av.id=m.id WHERE "+string.Join(" AND ",where);
        int total=Convert.ToInt32(Store.Scalar(c,"SELECT COUNT(*)"+from,snapshot,args.ToArray()));
        int size=Math.Clamp(q.PageSize,1,100);args.Add(("$limit",size));args.Add(("$offset",Math.Max(0,q.Page)*size));
        string order=q.Sort switch{"added"=>"w.createdUtc DESC,m.ordinal","updated"=>"w.updatedUtc DESC,m.ordinal",_=>"m.title COLLATE NOCASE,w.title COLLATE NOCASE,m.ordinal"};
        var rows=Store.Read(c,"SELECT m.id,m.workId,w.title,m.title,COALESCE((SELECT am.path FROM MediaSource ms JOIN ArchiveMember am ON am.id=ms.memberId WHERE ms.mediaId=m.id ORDER BY ms.artifactId LIMIT 1),''),av.state,COALESCE((SELECT am.bytes FROM MediaSource ms JOIN ArchiveMember am ON am.id=ms.memberId WHERE ms.mediaId=m.id ORDER BY ms.artifactId LIMIT 1),0),m.duration,m.width,m.height,m.probeError"+from+" ORDER BY "+order+",m.id LIMIT $limit OFFSET $offset",r=>new MediaBrowseRow(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetString(4),r.GetString(5),[],r.GetInt64(6),r.IsDBNull(7)?null:r.GetDouble(7),r.IsDBNull(8)?null:r.GetInt32(8),r.IsDBNull(9)?null:r.GetInt32(9),r.IsDBNull(10)?null:r.GetString(10)),snapshot,args.ToArray());
        var result=new MediaSearchResult(rows.Select(m=>m with{Tags=Tags(c,"media",m.Id,snapshot)}).ToArray(),total);snapshot.Commit();return result;
    }
    static string Like(string text)=>"%"+text.Replace("\\","\\\\").Replace("%","\\%").Replace("_","\\_")+"%";
    public PresenceResult? Presence(string workId)
    {
        using var c=store.Open();workId=Store.WorkId(c,workId);return Store.Read(c,"SELECT state,checkedUtc,error,(SELECT COUNT(*) FROM MediaItem m JOIN MediaPresence p ON p.mediaId=m.id WHERE m.workId=$w AND p.state='available'),(SELECT COUNT(*) FROM MediaItem WHERE workId=$w) FROM WorkPresence WHERE workId=$w",r=>new PresenceResult(workId,r.GetString(0),r.GetString(1),r.IsDBNull(2)?null:r.GetString(2),r.GetInt32(3),r.GetInt32(4)),null,("$w",workId)).SingleOrDefault();
    }
}
