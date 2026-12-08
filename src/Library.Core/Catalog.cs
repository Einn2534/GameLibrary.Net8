using System.Text;
using Microsoft.Data.Sqlite;

namespace Library.Core;

public sealed partial class Catalog(Store store)
{
 public static string NormalizeTag(string s)=>s.Normalize(NormalizationForm.FormKC).Trim().ToUpperInvariant();
 public SearchResult Search(SearchRequest q,Action<string,double>? measured=null)
 {
  var clock=measured==null?null:System.Diagnostics.Stopwatch.StartNew();
  void Measure(string stage){if(clock!=null){measured!(stage,clock.Elapsed.TotalMilliseconds);clock.Restart();}}
  using var c=store.Open();using var snapshot=c.BeginTransaction(deferred:true);var args=new List<(string,object?)>();var where=new List<string>{"w.mergedInto IS NULL"};
  if(IsTrigram(q.Text)){where.Add("w.id IN("+WorkTextHits(q.Text)+" UNION ALL SELECT workId FROM MediaSearch WHERE MediaSearch MATCH $fts UNION ALL SELECT m.workId FROM MediaItem m WHERE m.id IN(SELECT mediaId FROM MediaPathSearch WHERE MediaPathSearch MATCH $fts))");args.Add(("$fts","\""+q.Text.Replace("\"","\"\"")+"\""));}
  else if(q.Text.Length>0){where.Add("(w.id IN("+WorkTextHits(q.Text)+") OR EXISTS(SELECT 1 FROM MediaItem m WHERE m.workId=w.id AND "+MediaTextClause(q.Text)+"))");args.Add(("$text",Like(q.Text)));}
  if(q.Kind.Length>0){where.Add("w.kind=$kind");args.Add(("$kind",q.Kind));}
  if(q.State.Length>0){where.Add("w.id IN(SELECT id FROM WorkAvailability WHERE state=$state)");args.Add(("$state",q.State));}
  AddTagFilters(q, "et.targetType='work' AND et.targetId=w.id", where, args);
  Measure("prepare");var filter=string.Join(" AND ",where);
  var sort=q.Sort switch {"added"=>"w.createdUtc DESC","updated"=>"w.updatedUtc DESC",_=>"w.title COLLATE NOCASE"};
  args.Add(("$limit",Math.Clamp(q.PageSize,1,100)));args.Add(("$offset",Math.Max(q.Page,0)*Math.Clamp(q.PageSize,1,100)));
  var pageRows=Store.Read(c,$"""
   WITH Matches AS MATERIALIZED(SELECT w.id FROM Work w WHERE {filter}),
   Total AS(SELECT COUNT(*) total FROM Matches),
   PageIds AS MATERIALIZED(SELECT w.id FROM Work w JOIN Matches h ON h.id=w.id ORDER BY {sort},w.id LIMIT $limit OFFSET $offset),
   Page AS(SELECT w.id,w.title,w.kind,w.description,w.createdUtc,w.updatedUtc,
    (SELECT COUNT(*) FROM MediaItem m WHERE m.workId=w.id) mediaCount,
    (SELECT state FROM WorkAvailability WHERE id=w.id) state
    FROM Work w JOIN PageIds h ON h.id=w.id)
   SELECT p.id,p.title,p.kind,p.description,p.createdUtc,p.updatedUtc,p.mediaCount,p.state,t.total
   FROM Total t LEFT JOIN Page p ON 1=1 ORDER BY {sort.Replace("w.","p.")},p.id
   """,r=>(Work:r.IsDBNull(0)?null:new WorkRow(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetInt32(6),0,r.GetString(7),[],r.GetString(4),r.GetString(5)),Total:r.GetInt32(8)),snapshot,args.ToArray());
  int total=pageRows[0].Total;var rows=pageRows.Where(p=>p.Work!=null).Select(p=>p.Work!).ToArray();
  Measure("page");var preferred=ReleaseManagement.PreferredLabels(c,rows.Select(w=>w.Id),snapshot);Measure("preferred");
  var matched=MatchingMediaCounts(c,rows.Select(w=>w.Id),q.Text,snapshot);Measure("matches");
  var tags=WorkTags(c,rows.Select(w=>w.Id),snapshot);var result=new SearchResult(rows.Select(w=>w with {Tags=tags.GetValueOrDefault(w.Id,[]),MatchCount=matched.GetValueOrDefault(w.Id,0),PreferredReleaseLabel=preferred.GetValueOrDefault(w.Id).Label??"",PreferredReleaseNeedsReview=preferred.GetValueOrDefault(w.Id).NeedsReview}).ToArray(),total);snapshot.Commit();Measure("tags-state");return result;
 }
 static Dictionary<string,string[]> WorkTags(SqliteConnection c,IEnumerable<string> workIds,SqliteTransaction snapshot)
 {
  string[] ids=workIds.Distinct().ToArray();if(ids.Length==0)return [];
  var rows=Store.Read(c,"""
   WITH Targets(id) AS(SELECT value FROM json_each($ids)),
   Candidate(id,tagId) AS(
    SELECT a.targetId,m.canonicalId FROM Targets x JOIN TagAssignment a ON a.targetType='work' AND a.targetId=x.id JOIN CanonicalTag m ON m.id=a.tagId
    UNION SELECT a.targetId,m.canonicalId FROM Targets x JOIN TagOverride a ON a.targetType='work' AND a.targetId=x.id JOIN CanonicalTag m ON m.id=a.tagId WHERE a.action='add'),
   Excluded(id,tagId) AS(
    SELECT a.targetId,m.canonicalId FROM Targets x JOIN TagOverride a ON a.targetType='work' AND a.targetId=x.id JOIN CanonicalTag m ON m.id=a.tagId WHERE a.action='exclude')
   SELECT DISTINCT a.id,t.name,t.normalized FROM Candidate a JOIN Tag t ON t.id=a.tagId
   WHERE NOT EXISTS(SELECT 1 FROM Excluded e WHERE e.id=a.id AND e.tagId=a.tagId) ORDER BY t.normalized
   """,r=>(Id:r.GetString(0),Name:r.GetString(1)),snapshot,("$ids",System.Text.Json.JsonSerializer.Serialize(ids)));
  return rows.GroupBy(r=>r.Id).ToDictionary(g=>g.Key,g=>g.Select(r=>r.Name).ToArray());
 }
 public WorkDetail Detail(string id)
 {
  using var c=store.Open();id=Store.Scalar(c,"SELECT canonicalId FROM CanonicalWork WHERE id=$id",null,("$id",id)) as string??id;var w=Store.Read(c,"SELECT id,title,kind,description,createdUtc,updatedUtc FROM Work WHERE id=$id",r=>new WorkRow(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3),0,0,"",[],r.GetString(4),r.GetString(5)),null,("$id",id)).SingleOrDefault()??throw new KeyNotFoundException("作品がありません。");
  var sources=Store.Read(c,"SELECT m.id,m.workId,m.title,am.path,mat.root,am.sha256,am.bytes,m.duration,m.width,m.height,a.format,(SELECT path FROM FileLocation fl WHERE fl.artifactId=a.id AND fl.state='present' ORDER BY fl.verifiedUtc DESC LIMIT 1) FROM MediaItem m JOIN MediaSource ms ON ms.mediaId=m.id JOIN ArchiveMember am ON am.id=ms.memberId JOIN Artifact a ON a.id=ms.artifactId LEFT JOIN Materialization mat ON mat.artifactId=ms.artifactId AND mat.state='complete' WHERE m.workId=$id ORDER BY m.ordinal,m.id,(SELECT MAX(verifiedUtc) FROM FileLocation fl WHERE fl.artifactId=a.id) DESC",r=>new MediaRow(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3),Files.MediaExtensions.Contains(r.GetString(10))?(r.IsDBNull(11)?null:r.GetString(11)):r.IsDBNull(4)?null:Path.Combine(r.GetString(4),r.GetString(3)),[],r.IsDBNull(5)?null:r.GetString(5),r.GetInt64(6),r.IsDBNull(7)?null:r.GetDouble(7),r.IsDBNull(8)?null:r.GetInt32(8),r.IsDBNull(9)?null:r.GetInt32(9)),null,("$id",id));
  var media=sources.GroupBy(m=>m.Id).Select(g=>g.FirstOrDefault(m=>m.Path!=null&&File.Exists(m.Path))??g.First()).ToList();
  var artifacts=Store.Read(c,"SELECT a.id,a.sha256,a.bytes,a.format,COALESCE(ai.state,'known'),ai.error FROM Artifact a JOIN WorkArtifact wa ON wa.artifactId=a.id LEFT JOIN ArtifactInspection ai ON ai.artifactId=a.id WHERE wa.workId=$id",r=>new ArtifactRow(r.GetString(0),r.GetString(1),r.GetInt64(2),r.GetString(3),[],r.GetString(4),r.IsDBNull(5)?null:r.GetString(5)),null,("$id",id)).Select(a=>a with {Locations=Store.Read(c,"SELECT path FROM FileLocation WHERE artifactId=$a",r=>r.GetString(0),null,("$a",a.Id)).ToArray()}).ToArray();
  var releases=Store.Read(c,"SELECT id,workId,version,platform,language,edition,role FROM Release WHERE workId=$id",r=>new ReleaseRow(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetString(4),r.GetString(5),r.GetString(6)),null,("$id",id)).ToArray();
  var installs=Store.Read(c,"SELECT i.id,i.releaseId,i.artifactId,i.root,i.executable,i.state,i.managed FROM Installation i JOIN Release r ON r.id=i.releaseId WHERE r.workId=$id",r=>new InstallationRow(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3),r.IsDBNull(4)?null:r.GetString(4),r.GetString(5),r.GetBoolean(6)),null,("$id",id)).ToArray();
  return new(w with {MediaCount=media.Count,Tags=Tags(c,"work",id),State=Store.Scalar(c,"SELECT state FROM WorkAvailability WHERE id=$id",null,("$id",id)) as string??"stored"},media.Select(m=>m with {Tags=Tags(c,"media",m.Id)}).ToArray(),artifacts,releases,installs);
 }
 public static string[] Tags(SqliteConnection c,string type,string id,SqliteTransaction? snapshot=null)=>Store.Read(c,"""
 WITH Targets(type,id) AS (
 SELECT $type,$id UNION SELECT 'work',workId FROM MediaItem WHERE $type='media' AND id=$id
 ), Candidate(type,id,tagId) AS (
 SELECT a.targetType,a.targetId,m.canonicalId FROM Targets x JOIN TagAssignment a ON a.targetType=x.type AND a.targetId=x.id JOIN CanonicalTag m ON m.id=a.tagId
 UNION SELECT a.targetType,a.targetId,m.canonicalId FROM Targets x JOIN TagOverride a ON a.targetType=x.type AND a.targetId=x.id JOIN CanonicalTag m ON m.id=a.tagId WHERE a.action='add'
 ), Excluded(type,id,tagId) AS (
 SELECT a.targetType,a.targetId,m.canonicalId FROM Targets x JOIN TagOverride a ON a.targetType=x.type AND a.targetId=x.id JOIN CanonicalTag m ON m.id=a.tagId WHERE a.action='exclude'
 )
 SELECT DISTINCT t.name FROM Candidate a JOIN Tag t ON t.id=a.tagId
 WHERE NOT EXISTS(SELECT 1 FROM Excluded e WHERE e.type=a.type AND e.id=a.id AND e.tagId=a.tagId)
 AND NOT EXISTS(SELECT 1 FROM Excluded e WHERE e.type=$type AND e.id=$id AND e.tagId=a.tagId)
 ORDER BY t.normalized
 """,r=>r.GetString(0),snapshot,("$type",type),("$id",id)).ToArray();
 public TagRow[] TagDictionary(){using var c=store.Open();return Store.Read(c,"SELECT t.id,t.name,(SELECT COUNT(*) FROM EffectiveTag et WHERE et.tagId=t.id) FROM Tag t WHERE t.mergedInto IS NULL ORDER BY t.normalized",r=>new TagRow(r.GetString(0),r.GetString(1),r.GetInt32(2))).ToArray();}
 public void SetTag(string type,string[] ids,string name,string action)
 {
  if(type!="work"&&type!="media")throw new ArgumentException("タグ対象が不正です。");if(action!="add"&&action!="exclude"&&action!="clear")throw new ArgumentException("タグ操作が不正です。");
  name=name.Trim();if(name.Length==0||name.Length>100)throw new ArgumentException("タグ名は1〜100文字です。");
  using var c=store.Open();using var t=c.BeginTransaction();string normalized=NormalizeTag(name);
  var tag=Store.Scalar(c,"SELECT canonicalId FROM CanonicalTag WHERE id IN(SELECT id FROM Tag WHERE normalized=$n UNION SELECT tagId FROM TagAlias WHERE normalized=$n)",t,("$n",normalized)) as string;
  if(tag==null){tag=Store.Id();Store.Exec(c,"INSERT INTO Tag(id,name,normalized) VALUES($id,$name,$n)",t,("$id",tag),("$name",name),("$n",normalized));}
  foreach(var id in ids.Select(id=>type=="work"?Store.WorkId(c,id,t):id).Distinct())
  {
   if(Store.Scalar(c,$"SELECT id FROM {(type=="work"?"Work":"MediaItem")} WHERE id=$id",t,("$id",id))==null)throw new KeyNotFoundException("対象がありません。");
   Store.Exec(c,"DELETE FROM TagOverride WHERE targetType=$type AND targetId=$id AND tagId IN(SELECT id FROM CanonicalTag WHERE canonicalId=$tag)",t,("$type",type),("$id",id),("$tag",tag));
   if(action!="clear")Store.Exec(c,"INSERT INTO TagOverride VALUES($type,$id,$tag,$action) ON CONFLICT(targetType,targetId,tagId) DO UPDATE SET action=excluded.action",t,("$type",type),("$id",id),("$tag",tag),("$action",action));
  }t.Commit();
 }
 public void EditWork(string id,string title,string kind,string description,bool confirmKind=true)
 {
  if(!new[]{"video","game","mixed","unknown"}.Contains(kind)||string.IsNullOrWhiteSpace(title))throw new ArgumentException("名称と種類を確認してください。");
  using var c=store.Open();using var t=c.BeginTransaction();id=Store.WorkId(c,id,t);Store.Exec(c,"INSERT OR IGNORE INTO WorkAlias SELECT id,title FROM Work WHERE id=$id AND title<>$title;UPDATE Work SET title=$title,kind=CASE WHEN $confirmKind THEN $kind ELSE kind END,description=$description,manual=1,updatedUtc=$now WHERE id=$id",t,("$title",title.Trim()),("$kind",kind),("$description",description),("$now",Store.Now()),("$id",id),("$confirmKind",confirmKind));Store.Exec(c,"INSERT OR IGNORE INTO WorkFieldManual VALUES($id,'title');INSERT OR IGNORE INTO WorkFieldManual VALUES($id,'description')",t,("$id",id));if(confirmKind)Store.Exec(c,"INSERT OR IGNORE INTO WorkFieldManual VALUES($id,'kind')",t,("$id",id));t.Commit();
 }
 public JobRow[] Jobs(){using var c=store.Open();return Store.Read(c,"SELECT id,kind,target,state,phase,error,updatedUtc FROM Job ORDER BY updatedUtc DESC LIMIT 100",r=>new JobRow(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetString(4),r.IsDBNull(5)?null:r.GetString(5),r.GetString(6))).ToArray();}
}
