using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace Library.Core;

public sealed class Store
{
 public const int CurrentSchemaVersion=15;
 static readonly System.Collections.Concurrent.ConcurrentDictionary<string,SemaphoreSlim> Gates=new(StringComparer.OrdinalIgnoreCase);
 static readonly System.Collections.Concurrent.ConcurrentDictionary<string,SemaphoreSlim> PublicationGates=new(StringComparer.OrdinalIgnoreCase);
 public string Root { get; }
 public Func<byte[],WorkImageInfo>? WorkImageDecoder {get;set;}
 public Func<byte[],byte[]>? WorkImageNormalizer {get;set;}
 public Func<string,CancellationToken,Task<MetadataDocument>>? OfficialTagReader {get;set;}
 public IProgress<ExpansionProgress>? ExpansionProgress {get;set;}
 public SemaphoreSlim Mutation=>Gates.GetOrAdd(Root,_=>new SemaphoreSlim(1,1));
 public SemaphoreSlim DownloadMutation=>Gates.GetOrAdd(Root+"|downloads",_=>new SemaphoreSlim(1,1));
 public async Task<IDisposable> ProtectDownloadPublication(CancellationToken ct=default){var gate=PublicationGates.GetOrAdd(Root+"|downloads",_=>new(1,1));await gate.WaitAsync(ct);return new PublicationLease(gate);}
 public async Task<IDisposable> ProtectArtifact(string artifact,CancellationToken ct=default){var gate=PublicationGates.GetOrAdd(Root+"|artifact|"+artifact,_=>new(1,1));await gate.WaitAsync(ct);return new PublicationLease(gate);}
 public async Task<IDisposable> PauseDownloads(CancellationToken ct=default)
 {
  var publication=await ProtectDownloadPublication(ct);try{await DownloadMutation.WaitAsync(ct);return new DownloadPause(publication,DownloadMutation);}catch{publication.Dispose();throw;}
 }
 sealed class DownloadPause(IDisposable publication,SemaphoreSlim mutation):IDisposable{int released;public void Dispose(){if(Interlocked.Exchange(ref released,1)==0){mutation.Release();publication.Dispose();}}}
 public async Task<IDisposable> ProtectPublication(CancellationToken ct=default){var gate=PublicationGates.GetOrAdd(Root,_=>new(1,1));await gate.WaitAsync(ct);return new PublicationLease(gate);}
 sealed class PublicationLease(SemaphoreSlim gate):IDisposable{int released;public void Dispose(){if(Interlocked.Exchange(ref released,1)==0)gate.Release();}}
 public string DatabasePath => Path.Combine(Root, "library.sqlite");
 public Store(string root)
 {
  Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)); Files.RejectLinkAncestors(Root);Directory.CreateDirectory(Root);Files.RejectLinkAncestors(DatabasePath);
  using var c = Open();
  Exec(c, "PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL;");
  using var t = c.BeginTransaction();
  bool initialized=Convert.ToInt32(Scalar(c,"SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='SchemaVersion'",t))!=0;
  int version=initialized?Convert.ToInt32(Scalar(c,"SELECT COALESCE(MAX(version),0) FROM SchemaVersion",t)):0;
  if(version>CurrentSchemaVersion)throw new InvalidDataException("このアプリより新しいDBです。対応する版で開いてください。");
  if(version==0)Exec(c, Schema, t);
  if(version<2)Exec(c,SearchMigration,t);
  if(version<3)Exec(c,OrganizationMigration,t);
  if(version<4)Exec(c,FolderMigration,t);
  if(version<5)Exec(c,SaveMigration,t);
  if(version<6)Exec(c,InspectionMigration,t);
  if(version<7)Exec(c,BrowseMigration,t);
  if(version<8)Exec(c,AvailabilityMigration,t);
  if(version<9)Exec(c,MediaAssetMigration,t);
  if(version<10)Exec(c,MetadataMigration,t);
  if(version<11)Exec(c,SourceSummaryMigration,t);
  if(version<12)Exec(c,DownloadMigration,t);
  if(version<13)Exec(c,PipelineMigration,t);
  if(version<14)Exec(c,ReleasePreferenceMigration,t);
  if(version<15)Exec(c,DownloadMergeMigration,t);
  t.Commit();
 }
 public SqliteConnection Open()
 {
  var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Files.NativePath(DatabasePath), ForeignKeys = true, DefaultTimeout = 10, Pooling = true,Vfs=OperatingSystem.IsWindows()?"win32-longpath":"" }.ToString()); c.Open(); return c;
 }
 public static int Exec(SqliteConnection c, string sql, SqliteTransaction? t = null, params (string,object?)[] args)
 {
  using var cmd = Command(c,sql,t,args); return cmd.ExecuteNonQuery();
 }
 public static SqliteCommand Command(SqliteConnection c, string sql, SqliteTransaction? t = null, params (string,object?)[] args)
 {
  var cmd=c.CreateCommand();cmd.CommandText=sql;cmd.Transaction=t;foreach(var (k,v) in args)cmd.Parameters.AddWithValue(k,v??DBNull.Value);return cmd;
 }
 public static object? Scalar(SqliteConnection c,string sql,SqliteTransaction? t=null,params (string,object?)[] args)
 { using var cmd=Command(c,sql,t,args);return cmd.ExecuteScalar(); }
 public static List<T> Read<T>(SqliteConnection c,string sql,Func<SqliteDataReader,T> f,SqliteTransaction? t=null,params (string,object?)[] args)
 { using var cmd=Command(c,sql,t,args);using var r=cmd.ExecuteReader();var a=new List<T>();while(r.Read())a.Add(f(r));return a; }
 public static string Id()=>Guid.NewGuid().ToString();
 public static string Now()=>DateTimeOffset.UtcNow.ToString("O");
 public static string WorkId(SqliteConnection c,string id,SqliteTransaction? t=null)=>Scalar(c,"SELECT canonicalId FROM CanonicalWork WHERE id=$id",t,("$id",id)) as string??throw new KeyNotFoundException("作品がありません。");
 public LibrarySettings GetSettings()
 {
  using var c=Open();var s=Scalar(c,"SELECT value FROM Setting WHERE key='settings'") as string;
  return s==null ? new LibrarySettings {DataRoot=Root,ExpandedRoot=Path.Combine(Root,"expanded"),ArchiveRoot=Path.Combine(Root,"archives")} : JsonSerializer.Deserialize<LibrarySettings>(s)!;
 }
 public void SaveSettings(LibrarySettings settings)
 {
  if(settings.AutoOrganize||settings.AutoDeleteOld)throw new InvalidOperationException("自動整理と旧版の自動削除は、この版では有効化できません。");
  settings.DataRoot=Root;using var c=Open();Exec(c,"INSERT INTO Setting VALUES('settings',$s) ON CONFLICT(key) DO UPDATE SET value=excluded.value",null,("$s",JsonSerializer.Serialize(settings)));
 }
 const string DownloadMergeMigration="""
 CREATE TABLE DownloadMergedDiscovery(batchId TEXT NOT NULL REFERENCES DownloadBatch(id),url TEXT NOT NULL,articleDate TEXT NOT NULL,title TEXT NOT NULL,PRIMARY KEY(batchId,url,articleDate));
 INSERT INTO SchemaVersion VALUES(15,strftime('%Y-%m-%dT%H:%M:%fZ','now'));
 """;
 const string ReleasePreferenceMigration="""
 CREATE TABLE ReleasePreference(workId TEXT PRIMARY KEY REFERENCES Work(id),releaseId TEXT NOT NULL REFERENCES Release(id),evidence TEXT NOT NULL,updatedUtc TEXT NOT NULL);
 INSERT INTO SchemaVersion VALUES(14,strftime('%Y-%m-%dT%H:%M:%fZ','now'));
 """;
 const string PipelineMigration="""
 CREATE TABLE DownloadBatch(id TEXT PRIMARY KEY,indexUrl TEXT NOT NULL,dateFrom TEXT NOT NULL,dateTo TEXT NOT NULL,cursorUrl TEXT,crawlComplete INTEGER NOT NULL DEFAULT 0,state TEXT NOT NULL,error TEXT,createdUtc TEXT NOT NULL,updatedUtc TEXT NOT NULL);
 CREATE TABLE DownloadPage(id TEXT PRIMARY KEY,batchId TEXT NOT NULL REFERENCES DownloadBatch(id),url TEXT NOT NULL,responseUrl TEXT NOT NULL,raw TEXT NOT NULL,fetchedUtc TEXT NOT NULL,UNIQUE(batchId,url));
 CREATE TABLE DownloadDiscovery(id TEXT PRIMARY KEY,batchId TEXT NOT NULL REFERENCES DownloadBatch(id),pageId TEXT NOT NULL REFERENCES DownloadPage(id),url TEXT NOT NULL,articleDate TEXT,title TEXT NOT NULL,UNIQUE(pageId,url));
 CREATE TABLE DownloadEntry(id TEXT PRIMARY KEY,batchId TEXT NOT NULL REFERENCES DownloadBatch(id),articleUrl TEXT NOT NULL,articleDate TEXT,title TEXT NOT NULL,sourceId TEXT REFERENCES SourceRecord(id),primaryUrl TEXT,mirrorUrl TEXT,primaryManual INTEGER NOT NULL DEFAULT 0,mirrorManual INTEGER NOT NULL DEFAULT 0,primaryResolved TEXT,mirrorResolved TEXT,primaryTransfer TEXT REFERENCES DownloadTransfer(id),mirrorTransfer TEXT REFERENCES DownloadTransfer(id),state TEXT NOT NULL,error TEXT,createdUtc TEXT NOT NULL,updatedUtc TEXT NOT NULL,UNIQUE(batchId,articleUrl));
 CREATE TABLE DownloadLink(id TEXT PRIMARY KEY,entryId TEXT NOT NULL REFERENCES DownloadEntry(id),channel TEXT NOT NULL CHECK(channel IN('primary','mirror')),platform TEXT NOT NULL,url TEXT NOT NULL,label TEXT NOT NULL,current INTEGER NOT NULL DEFAULT 1,UNIQUE(entryId,channel,platform,url));
 CREATE TABLE DownloadStage(entryId TEXT NOT NULL REFERENCES DownloadEntry(id),stage INTEGER NOT NULL CHECK(stage BETWEEN 2 AND 7),state TEXT NOT NULL,error TEXT,updatedUtc TEXT NOT NULL,PRIMARY KEY(entryId,stage));
 CREATE TABLE DownloadAttempt(entryId TEXT NOT NULL REFERENCES DownloadEntry(id),channel TEXT NOT NULL CHECK(channel IN('primary','mirror')),transferId TEXT NOT NULL REFERENCES DownloadTransfer(id),createdUtc TEXT NOT NULL,PRIMARY KEY(entryId,channel,transferId));
 CREATE TABLE DownloadReservation(transferId TEXT PRIMARY KEY REFERENCES DownloadTransfer(id),expandRequested INTEGER NOT NULL DEFAULT 0,state TEXT NOT NULL,artifactId TEXT REFERENCES Artifact(id),workId TEXT REFERENCES Work(id),error TEXT,updatedUtc TEXT NOT NULL);
 CREATE INDEX IX_DownloadEntry_batch ON DownloadEntry(batchId,createdUtc);
 CREATE INDEX IX_DownloadStage_retry ON DownloadStage(stage,state,entryId);
 INSERT INTO SchemaVersion VALUES(13,strftime('%Y-%m-%dT%H:%M:%fZ','now'));
 """;
 const string DownloadMigration="""
 CREATE TABLE DownloadTransfer(id TEXT PRIMARY KEY,requestUrl TEXT NOT NULL,responseUrl TEXT,fileName TEXT,state TEXT NOT NULL,phase TEXT NOT NULL,stagePath TEXT,outputPath TEXT,etag TEXT,totalBytes INTEGER,receivedBytes INTEGER NOT NULL DEFAULT 0,prefixHash TEXT,sha256 TEXT,error TEXT,createdUtc TEXT NOT NULL,updatedUtc TEXT NOT NULL,outputRoot TEXT NOT NULL);
 INSERT INTO SchemaVersion VALUES(12,strftime('%Y-%m-%dT%H:%M:%fZ','now'));
 """;
 const string SourceSummaryMigration="""
 ALTER TABLE SourceRecord ADD COLUMN summary TEXT NOT NULL DEFAULT '';
 UPDATE SourceRecord SET summary=CASE WHEN json_valid(raw) THEN json_remove(raw,'$.Raw') ELSE '' END;
 INSERT INTO SchemaVersion VALUES(11,strftime('%Y-%m-%dT%H:%M:%fZ','now'));
 """;
 const string MetadataMigration="""
 CREATE TABLE WorkFieldManual(workId TEXT NOT NULL REFERENCES Work(id),field TEXT NOT NULL,PRIMARY KEY(workId,field));
 INSERT INTO WorkFieldManual SELECT id,'title' FROM Work WHERE manual=1;
 INSERT INTO WorkFieldManual SELECT id,'description' FROM Work WHERE manual=1;
 INSERT INTO WorkFieldManual SELECT id,'kind' FROM Work WHERE manual=1;
 CREATE TABLE WorkMetadata(workId TEXT PRIMARY KEY REFERENCES Work(id),articleUrl TEXT NOT NULL DEFAULT '',storeUrl TEXT NOT NULL DEFAULT '',thumbnailPath TEXT,thumbnailHash TEXT,thumbnailManual INTEGER NOT NULL DEFAULT 0,sourceId TEXT REFERENCES SourceRecord(id),fetchedUtc TEXT,error TEXT);
 INSERT INTO SchemaVersion VALUES(10,strftime('%Y-%m-%dT%H:%M:%fZ','now'));
 """;
 const string MediaAssetMigration="""
 CREATE TABLE MediaAsset(mediaId TEXT PRIMARY KEY REFERENCES MediaItem(id),sourceHash TEXT,rawJson TEXT NOT NULL DEFAULT '',fetchedUtc TEXT NOT NULL,thumbnailPath TEXT,thumbnailHash TEXT,thumbnailManual INTEGER NOT NULL DEFAULT 0,error TEXT);
 INSERT INTO SchemaVersion VALUES(9,strftime('%Y-%m-%dT%H:%M:%fZ','now'));
 """;
 const string AvailabilityMigration="""
 DROP VIEW WorkAvailability;
 CREATE VIEW WorkAvailability AS SELECT w.id,COALESCE(p.state,CASE WHEN EXISTS(SELECT 1 FROM WorkArtifact wa JOIN Materialization mat ON mat.artifactId=wa.artifactId WHERE wa.workId=w.id AND mat.state='complete') THEN 'available' WHEN EXISTS(SELECT 1 FROM WorkArtifact wa JOIN ArtifactInspection ai ON ai.artifactId=wa.artifactId WHERE wa.workId=w.id AND ai.state='unverified') THEN 'unverified' ELSE 'stored' END) state,p.checkedUtc,p.error FROM Work w LEFT JOIN WorkPresence p ON p.workId=w.id;
 INSERT INTO SchemaVersion VALUES(8,strftime('%Y-%m-%dT%H:%M:%fZ','now'));
 """;
 const string BrowseMigration="""
 CREATE TABLE WorkPresence(workId TEXT PRIMARY KEY REFERENCES Work(id),state TEXT NOT NULL,checkedUtc TEXT NOT NULL,error TEXT);
 CREATE TABLE MediaPresence(mediaId TEXT PRIMARY KEY REFERENCES MediaItem(id),state TEXT NOT NULL,path TEXT,checkedUtc TEXT NOT NULL,error TEXT);
 CREATE INDEX IX_WorkPresence_state ON WorkPresence(state,workId);
 CREATE INDEX IX_MediaPresence_state ON MediaPresence(state,mediaId);
 CREATE INDEX IX_MediaSource_artifact ON MediaSource(artifactId,mediaId);
 CREATE VIRTUAL TABLE MediaPathSearch USING fts5(mediaId UNINDEXED,path,tokenize='trigram');
 INSERT INTO MediaPathSearch(mediaId,path) SELECT ms.mediaId,am.path FROM MediaSource ms JOIN ArchiveMember am ON am.id=ms.memberId;
 CREATE TRIGGER MediaPathInsert AFTER INSERT ON MediaSource BEGIN INSERT INTO MediaPathSearch(mediaId,path) SELECT new.mediaId,path FROM ArchiveMember WHERE id=new.memberId; DELETE FROM MediaPresence WHERE mediaId=new.mediaId; DELETE FROM WorkPresence WHERE workId IN(SELECT workId FROM MediaItem WHERE id=new.mediaId); END;
 CREATE TRIGGER MediaPathDelete AFTER DELETE ON MediaSource BEGIN DELETE FROM MediaPathSearch WHERE mediaId=old.mediaId; INSERT INTO MediaPathSearch(mediaId,path) SELECT ms.mediaId,am.path FROM MediaSource ms JOIN ArchiveMember am ON am.id=ms.memberId WHERE ms.mediaId=old.mediaId; DELETE FROM MediaPresence WHERE mediaId=old.mediaId; DELETE FROM WorkPresence WHERE workId IN(SELECT workId FROM MediaItem WHERE id=old.mediaId); END;
 CREATE TRIGGER MediaPathUpdate AFTER UPDATE ON MediaSource BEGIN DELETE FROM MediaPathSearch WHERE mediaId IN(old.mediaId,new.mediaId); INSERT INTO MediaPathSearch(mediaId,path) SELECT ms.mediaId,am.path FROM MediaSource ms JOIN ArchiveMember am ON am.id=ms.memberId WHERE ms.mediaId IN(old.mediaId,new.mediaId); DELETE FROM MediaPresence WHERE mediaId IN(old.mediaId,new.mediaId); DELETE FROM WorkPresence WHERE workId IN(SELECT workId FROM MediaItem WHERE id IN(old.mediaId,new.mediaId)); END;
 CREATE TRIGGER MemberPathUpdate AFTER UPDATE OF path ON ArchiveMember BEGIN DELETE FROM MediaPathSearch WHERE mediaId IN(SELECT mediaId FROM MediaSource WHERE memberId=new.id); INSERT INTO MediaPathSearch(mediaId,path) SELECT ms.mediaId,am.path FROM MediaSource ms JOIN ArchiveMember am ON am.id=ms.memberId WHERE ms.mediaId IN(SELECT mediaId FROM MediaSource WHERE memberId=new.id); END;
 CREATE VIEW WorkAvailability AS SELECT w.id,COALESCE(p.state,CASE WHEN EXISTS(SELECT 1 FROM WorkArtifact wa JOIN Materialization mat ON mat.artifactId=wa.artifactId WHERE wa.workId=w.id AND mat.state='complete') THEN 'available' ELSE 'stored' END) state,p.checkedUtc,p.error FROM Work w LEFT JOIN WorkPresence p ON p.workId=w.id;
 CREATE VIEW MediaAvailability AS SELECT m.id,COALESCE(p.state,CASE WHEN EXISTS(SELECT 1 FROM MediaSource ms JOIN Materialization mat ON mat.artifactId=ms.artifactId WHERE ms.mediaId=m.id AND mat.state='complete') OR EXISTS(SELECT 1 FROM MediaSource ms JOIN Artifact a ON a.id=ms.artifactId WHERE ms.mediaId=m.id AND a.format IN('.mp4','.mkv','.mov','.avi','.wmv','.webm','.m4v')) THEN 'available' ELSE 'stored' END) state,p.path,p.checkedUtc,p.error FROM MediaItem m LEFT JOIN MediaPresence p ON p.mediaId=m.id;
 CREATE TRIGGER PresenceWorkArtifactInsert AFTER INSERT ON WorkArtifact BEGIN DELETE FROM WorkPresence WHERE workId=new.workId; END;
 CREATE TRIGGER PresenceWorkArtifactUpdate AFTER UPDATE ON WorkArtifact BEGIN DELETE FROM WorkPresence WHERE workId IN(old.workId,new.workId); END;
 CREATE TRIGGER PresenceWorkArtifactDelete AFTER DELETE ON WorkArtifact BEGIN DELETE FROM WorkPresence WHERE workId=old.workId; END;
 CREATE TRIGGER PresenceMediaMove AFTER UPDATE OF workId ON MediaItem BEGIN DELETE FROM WorkPresence WHERE workId IN(old.workId,new.workId); END;
 CREATE TRIGGER PresenceKind AFTER UPDATE OF kind ON Work BEGIN DELETE FROM WorkPresence WHERE workId=new.id; END;
 CREATE TRIGGER PresenceMatInsert AFTER INSERT ON Materialization BEGIN DELETE FROM WorkPresence WHERE workId IN(SELECT workId FROM WorkArtifact WHERE artifactId=new.artifactId); DELETE FROM MediaPresence WHERE mediaId IN(SELECT mediaId FROM MediaSource WHERE artifactId=new.artifactId); END;
 CREATE TRIGGER PresenceMatUpdate AFTER UPDATE ON Materialization BEGIN DELETE FROM WorkPresence WHERE workId IN(SELECT workId FROM WorkArtifact WHERE artifactId=new.artifactId); DELETE FROM MediaPresence WHERE mediaId IN(SELECT mediaId FROM MediaSource WHERE artifactId=new.artifactId); END;
 CREATE TRIGGER PresenceMatDelete AFTER DELETE ON Materialization BEGIN DELETE FROM WorkPresence WHERE workId IN(SELECT workId FROM WorkArtifact WHERE artifactId=old.artifactId); DELETE FROM MediaPresence WHERE mediaId IN(SELECT mediaId FROM MediaSource WHERE artifactId=old.artifactId); END;
 CREATE TRIGGER PresenceLocationInsert AFTER INSERT ON FileLocation BEGIN DELETE FROM WorkPresence WHERE workId IN(SELECT workId FROM WorkArtifact WHERE artifactId=new.artifactId); DELETE FROM MediaPresence WHERE mediaId IN(SELECT mediaId FROM MediaSource WHERE artifactId=new.artifactId); END;
 CREATE TRIGGER PresenceLocationUpdate AFTER UPDATE ON FileLocation BEGIN DELETE FROM WorkPresence WHERE workId IN(SELECT workId FROM WorkArtifact WHERE artifactId IN(old.artifactId,new.artifactId)); DELETE FROM MediaPresence WHERE mediaId IN(SELECT mediaId FROM MediaSource WHERE artifactId IN(old.artifactId,new.artifactId)); END;
 CREATE TRIGGER PresenceLocationDelete AFTER DELETE ON FileLocation BEGIN DELETE FROM WorkPresence WHERE workId IN(SELECT workId FROM WorkArtifact WHERE artifactId=old.artifactId); DELETE FROM MediaPresence WHERE mediaId IN(SELECT mediaId FROM MediaSource WHERE artifactId=old.artifactId); END;
 INSERT INTO SchemaVersion VALUES(7,strftime('%Y-%m-%dT%H:%M:%fZ','now'));
 """;
 const string InspectionMigration="""
 CREATE TABLE ArtifactInspection(artifactId TEXT PRIMARY KEY REFERENCES Artifact(id),state TEXT NOT NULL CHECK(state IN('known','unverified')),error TEXT,inspectedUtc TEXT NOT NULL);
 INSERT INTO SchemaVersion VALUES(6,strftime('%Y-%m-%dT%H:%M:%fZ','now'));
 """;
 const string SaveMigration="""
 ALTER TABLE SaveGeneration ADD COLUMN payloadHash TEXT NOT NULL DEFAULT '';
 ALTER TABLE SaveGeneration ADD COLUMN profilePaths TEXT NOT NULL DEFAULT '[]';
 CREATE TABLE SaveCompatibility(sourceProfileId TEXT NOT NULL REFERENCES SaveProfile(id),targetProfileId TEXT NOT NULL REFERENCES SaveProfile(id),targetPayloadHash TEXT NOT NULL,evidence TEXT NOT NULL,createdUtc TEXT NOT NULL,PRIMARY KEY(sourceProfileId,targetProfileId,targetPayloadHash));
 INSERT INTO SchemaVersion VALUES(5,strftime('%Y-%m-%dT%H:%M:%fZ','now'));
 """;
 const string FolderMigration="""
 CREATE TABLE FolderBinding(id TEXT PRIMARY KEY,directoryKey TEXT NOT NULL,workId TEXT NOT NULL REFERENCES Work(id),installationId TEXT REFERENCES Installation(id),artifactId TEXT NOT NULL REFERENCES Artifact(id),root TEXT NOT NULL,mutablePaths TEXT NOT NULL DEFAULT '[]',observedUtc TEXT NOT NULL,UNIQUE(directoryKey,artifactId));
 CREATE INDEX IX_Folder_key ON FolderBinding(directoryKey,observedUtc DESC);
 INSERT INTO SchemaVersion VALUES(4,strftime('%Y-%m-%dT%H:%M:%fZ','now'));
 """;
 const string Schema="""
 CREATE TABLE IF NOT EXISTS SchemaVersion(version INTEGER PRIMARY KEY,appliedUtc TEXT NOT NULL);
 INSERT OR IGNORE INTO SchemaVersion VALUES(1,strftime('%Y-%m-%dT%H:%M:%fZ','now'));
 CREATE TABLE IF NOT EXISTS Setting(key TEXT PRIMARY KEY,value TEXT NOT NULL);
 CREATE TABLE IF NOT EXISTS Work(id TEXT PRIMARY KEY,title TEXT NOT NULL,kind TEXT NOT NULL,description TEXT NOT NULL DEFAULT '',createdUtc TEXT NOT NULL,updatedUtc TEXT NOT NULL,manual INTEGER NOT NULL DEFAULT 0,mergedInto TEXT REFERENCES Work(id));
 CREATE TABLE IF NOT EXISTS Release(id TEXT PRIMARY KEY,workId TEXT NOT NULL REFERENCES Work(id),version TEXT NOT NULL DEFAULT '',platform TEXT NOT NULL DEFAULT 'Windows',language TEXT NOT NULL DEFAULT '',edition TEXT NOT NULL DEFAULT '',role TEXT NOT NULL DEFAULT 'base');
 CREATE TABLE IF NOT EXISTS Artifact(id TEXT PRIMARY KEY,sha256 TEXT NOT NULL,bytes INTEGER NOT NULL,format TEXT NOT NULL,UNIQUE(sha256,bytes));
 CREATE TABLE IF NOT EXISTS FileLocation(id TEXT PRIMARY KEY,artifactId TEXT NOT NULL REFERENCES Artifact(id),path TEXT NOT NULL COLLATE NOCASE,state TEXT NOT NULL DEFAULT 'present',verifiedUtc TEXT NOT NULL,UNIQUE(artifactId,path));
 CREATE TABLE IF NOT EXISTS WorkArtifact(workId TEXT NOT NULL REFERENCES Work(id),artifactId TEXT NOT NULL REFERENCES Artifact(id),releaseId TEXT REFERENCES Release(id),PRIMARY KEY(workId,artifactId));
 CREATE TABLE IF NOT EXISTS ArchiveMember(id TEXT PRIMARY KEY,artifactId TEXT NOT NULL REFERENCES Artifact(id),path TEXT NOT NULL,kind TEXT NOT NULL,bytes INTEGER NOT NULL,sha256 TEXT,UNIQUE(artifactId,path));
 CREATE TABLE IF NOT EXISTS MediaItem(id TEXT PRIMARY KEY,workId TEXT NOT NULL REFERENCES Work(id),title TEXT NOT NULL,ordinal INTEGER NOT NULL,duration REAL,width INTEGER,height INTEGER,probeError TEXT);
 CREATE TABLE IF NOT EXISTS MediaSource(mediaId TEXT NOT NULL REFERENCES MediaItem(id),memberId TEXT REFERENCES ArchiveMember(id),artifactId TEXT NOT NULL REFERENCES Artifact(id),PRIMARY KEY(mediaId,artifactId),UNIQUE(memberId));
 CREATE TABLE IF NOT EXISTS Installation(id TEXT PRIMARY KEY,releaseId TEXT NOT NULL REFERENCES Release(id),artifactId TEXT NOT NULL REFERENCES Artifact(id),root TEXT NOT NULL,executable TEXT,state TEXT NOT NULL,managed INTEGER NOT NULL DEFAULT 1,UNIQUE(artifactId,root));
 CREATE TABLE IF NOT EXISTS Materialization(artifactId TEXT PRIMARY KEY REFERENCES Artifact(id),root TEXT NOT NULL,state TEXT NOT NULL,manifest TEXT NOT NULL DEFAULT '[]');
 CREATE TABLE IF NOT EXISTS Tag(id TEXT PRIMARY KEY,name TEXT NOT NULL,normalized TEXT NOT NULL UNIQUE);
 CREATE TABLE IF NOT EXISTS TagAlias(normalized TEXT PRIMARY KEY,tagId TEXT NOT NULL REFERENCES Tag(id));
 CREATE TABLE IF NOT EXISTS TagAssignment(targetType TEXT NOT NULL,targetId TEXT NOT NULL,tagId TEXT NOT NULL REFERENCES Tag(id),origin TEXT NOT NULL,source TEXT NOT NULL DEFAULT '',PRIMARY KEY(targetType,targetId,tagId,origin,source));
 CREATE TABLE IF NOT EXISTS TagOverride(targetType TEXT NOT NULL,targetId TEXT NOT NULL,tagId TEXT NOT NULL REFERENCES Tag(id),action TEXT NOT NULL CHECK(action IN ('add','exclude')),PRIMARY KEY(targetType,targetId,tagId));
 CREATE TABLE IF NOT EXISTS IdentityDecision(id TEXT PRIMARY KEY,leftId TEXT NOT NULL REFERENCES Work(id),rightId TEXT NOT NULL REFERENCES Work(id),decision TEXT NOT NULL,evidence TEXT NOT NULL,beforeJson TEXT,active INTEGER NOT NULL DEFAULT 1,createdUtc TEXT NOT NULL);
 CREATE TABLE IF NOT EXISTS ExternalIdentity(id TEXT PRIMARY KEY,workId TEXT NOT NULL REFERENCES Work(id),provider TEXT NOT NULL,externalId TEXT NOT NULL,productType TEXT NOT NULL,verified INTEGER NOT NULL DEFAULT 0,UNIQUE(workId,provider,externalId,productType));
 CREATE TABLE IF NOT EXISTS SourceRecord(id TEXT PRIMARY KEY,workId TEXT REFERENCES Work(id),provider TEXT NOT NULL,url TEXT NOT NULL,fetchedUtc TEXT NOT NULL,raw TEXT NOT NULL,error TEXT,UNIQUE(workId,provider,url));
 CREATE TABLE IF NOT EXISTS Job(id TEXT PRIMARY KEY,kind TEXT NOT NULL,target TEXT NOT NULL,state TEXT NOT NULL,phase TEXT NOT NULL,stagePath TEXT,outputPath TEXT,manifest TEXT,error TEXT,updatedUtc TEXT NOT NULL,UNIQUE(kind,target));
 CREATE TABLE IF NOT EXISTS SaveProfile(id TEXT PRIMARY KEY,releaseId TEXT NOT NULL REFERENCES Release(id),installationId TEXT NOT NULL REFERENCES Installation(id),relativePaths TEXT NOT NULL,compatibilityConfirmed INTEGER NOT NULL DEFAULT 0);
 CREATE TABLE IF NOT EXISTS SaveGeneration(id TEXT PRIMARY KEY,profileId TEXT NOT NULL REFERENCES SaveProfile(id),root TEXT NOT NULL,manifest TEXT NOT NULL,state TEXT NOT NULL,createdUtc TEXT NOT NULL);
 CREATE INDEX IF NOT EXISTS IX_Work_kind ON Work(kind,mergedInto,title);
 CREATE INDEX IF NOT EXISTS IX_Media_work ON MediaItem(workId,title);
 CREATE INDEX IF NOT EXISTS IX_Tag_target ON TagAssignment(targetType,targetId);
 CREATE INDEX IF NOT EXISTS IX_Override_target ON TagOverride(targetType,targetId);
 CREATE INDEX IF NOT EXISTS IX_Override_tag ON TagOverride(tagId,action,targetType,targetId);
 CREATE INDEX IF NOT EXISTS IX_Member_artifact ON ArchiveMember(artifactId);
 CREATE INDEX IF NOT EXISTS IX_WorkArtifact_artifact ON WorkArtifact(artifactId);
 CREATE VIEW IF NOT EXISTS EffectiveTag AS
 WITH Direct AS (
 SELECT targetType,targetId,tagId FROM TagAssignment
 UNION SELECT targetType,targetId,tagId FROM TagOverride WHERE action='add'
 ), Visible AS (
 SELECT d.* FROM Direct d WHERE NOT EXISTS(SELECT 1 FROM TagOverride o WHERE o.targetType=d.targetType AND o.targetId=d.targetId AND o.tagId=d.tagId AND o.action='exclude')
 )
 SELECT * FROM Visible
 UNION SELECT 'media',m.id,v.tagId FROM MediaItem m JOIN Visible v ON v.targetType='work' AND v.targetId=m.workId
 WHERE NOT EXISTS(SELECT 1 FROM TagOverride o WHERE o.targetType='media' AND o.targetId=m.id AND o.tagId=v.tagId AND o.action='exclude');
 """;
 const string SearchMigration="""
 CREATE VIRTUAL TABLE WorkSearch USING fts5(workId UNINDEXED,title,description,tokenize='trigram');
 CREATE VIRTUAL TABLE MediaSearch USING fts5(workId UNINDEXED,title,tokenize='trigram');
 INSERT INTO WorkSearch(rowid,workId,title,description) SELECT rowid,id,title,description FROM Work;
 INSERT INTO MediaSearch(rowid,workId,title) SELECT rowid,workId,title FROM MediaItem;
 CREATE TRIGGER WorkSearchInsert AFTER INSERT ON Work BEGIN INSERT INTO WorkSearch(rowid,workId,title,description) VALUES(new.rowid,new.id,new.title,new.description); END;
 CREATE TRIGGER WorkSearchUpdate AFTER UPDATE OF title,description ON Work BEGIN UPDATE WorkSearch SET title=new.title,description=new.description WHERE rowid=new.rowid; END;
 CREATE TRIGGER WorkSearchDelete AFTER DELETE ON Work BEGIN DELETE FROM WorkSearch WHERE rowid=old.rowid; END;
 CREATE TRIGGER MediaSearchInsert AFTER INSERT ON MediaItem BEGIN INSERT INTO MediaSearch(rowid,workId,title) VALUES(new.rowid,new.workId,new.title); END;
 CREATE TRIGGER MediaSearchUpdate AFTER UPDATE OF title,workId ON MediaItem BEGIN UPDATE MediaSearch SET title=new.title,workId=new.workId WHERE rowid=new.rowid; END;
 CREATE TRIGGER MediaSearchDelete AFTER DELETE ON MediaItem BEGIN DELETE FROM MediaSearch WHERE rowid=old.rowid; END;
 INSERT INTO SchemaVersion VALUES(2,strftime('%Y-%m-%dT%H:%M:%fZ','now'));
 """;
 const string OrganizationMigration="""
 ALTER TABLE Tag ADD COLUMN mergedInto TEXT REFERENCES Tag(id);
 CREATE VIEW CanonicalTag AS
 WITH RECURSIVE Map(id,canonicalId) AS (
 SELECT id,id FROM Tag WHERE mergedInto IS NULL
 UNION ALL SELECT t.id,m.canonicalId FROM Tag t JOIN Map m ON t.mergedInto=m.id)
 SELECT * FROM Map;
 CREATE VIEW CanonicalWork AS
 WITH RECURSIVE Map(id,canonicalId) AS (
 SELECT id,id FROM Work WHERE mergedInto IS NULL
 UNION ALL SELECT w.id,m.canonicalId FROM Work w JOIN Map m ON w.mergedInto=m.id)
 SELECT * FROM Map;
 DROP VIEW EffectiveTag;
 CREATE VIEW EffectiveTag AS
 WITH Direct AS (
 SELECT a.targetType,a.targetId,m.canonicalId tagId FROM TagAssignment a JOIN CanonicalTag m ON m.id=a.tagId
 UNION SELECT o.targetType,o.targetId,m.canonicalId FROM TagOverride o JOIN CanonicalTag m ON m.id=o.tagId WHERE o.action='add'
 ), Excluded AS (
 SELECT o.targetType,o.targetId,m.canonicalId tagId FROM TagOverride o JOIN CanonicalTag m ON m.id=o.tagId WHERE o.action='exclude'
 ), Visible AS (
 SELECT d.* FROM Direct d WHERE NOT EXISTS(SELECT 1 FROM Excluded o WHERE o.targetType=d.targetType AND o.targetId=d.targetId AND o.tagId=d.tagId)
 )
 SELECT * FROM Visible
 UNION SELECT 'media',m.id,v.tagId FROM MediaItem m JOIN Visible v ON v.targetType='work' AND v.targetId=m.workId
 WHERE NOT EXISTS(SELECT 1 FROM Excluded o WHERE o.targetType='media' AND o.targetId=m.id AND o.tagId=v.tagId);
 CREATE TABLE ReleaseArtifact(releaseId TEXT NOT NULL REFERENCES Release(id),artifactId TEXT NOT NULL REFERENCES Artifact(id),PRIMARY KEY(releaseId,artifactId));
 INSERT INTO ReleaseArtifact SELECT releaseId,artifactId FROM WorkArtifact WHERE releaseId IS NOT NULL;
 CREATE TRIGGER WorkArtifactReleaseInsert AFTER INSERT ON WorkArtifact WHEN new.releaseId IS NOT NULL BEGIN INSERT OR IGNORE INTO ReleaseArtifact VALUES(new.releaseId,new.artifactId); END;
 CREATE TRIGGER WorkArtifactReleaseUpdate AFTER UPDATE OF releaseId ON WorkArtifact WHEN new.releaseId IS NOT NULL BEGIN INSERT OR IGNORE INTO ReleaseArtifact VALUES(new.releaseId,new.artifactId); END;
 CREATE TABLE WorkAlias(workId TEXT NOT NULL REFERENCES Work(id),name TEXT NOT NULL,PRIMARY KEY(workId,name));
 CREATE VIRTUAL TABLE AliasSearch USING fts5(workId UNINDEXED,name,tokenize='trigram');
 CREATE TRIGGER AliasSearchInsert AFTER INSERT ON WorkAlias BEGIN INSERT INTO AliasSearch(rowid,workId,name) VALUES(new.rowid,new.workId,new.name); END;
 CREATE TRIGGER AliasSearchDelete AFTER DELETE ON WorkAlias BEGIN DELETE FROM AliasSearch WHERE rowid=old.rowid; END;
 CREATE TABLE AuditEvent(id TEXT PRIMARY KEY,kind TEXT NOT NULL,targetId TEXT NOT NULL,detail TEXT NOT NULL,createdUtc TEXT NOT NULL);
 CREATE INDEX IX_IdentityPair ON IdentityDecision(leftId,rightId,active);
 CREATE INDEX IX_ExternalIdentity ON ExternalIdentity(provider,externalId,productType,verified);
 CREATE INDEX IX_Member_hash ON ArchiveMember(sha256,bytes);
 INSERT INTO SchemaVersion VALUES(3,strftime('%Y-%m-%dT%H:%M:%fZ','now'));
 """;
}
