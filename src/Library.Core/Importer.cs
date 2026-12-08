using System.Text.Json;

namespace Library.Core;

public sealed class Importer
{
 readonly Store store;
 readonly SemaphoreSlim mutation;
 readonly ImportJobJournal jobs;
 readonly ArchiveExpansion expansion;

 public Importer(Store store)
 {
  this.store = store;
  mutation = store.Mutation;
  jobs = new(store);
  expansion = new(store, jobs);
 }
 public Action<string>? Boundary { get; set; }
 public async Task<ImportResult> Import(string path,string password="",CancellationToken ct=default,string? preferredWorkId=null,string? preferredReleaseId=null)
 {
  path=Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));using var publication=await store.ProtectPublication(ct);await mutation.WaitAsync(ct);
  string? job=null;
  try
  {
   job=jobs.Begin("import",path,"checking");
   if(!File.Exists(path)&&!Directory.Exists(path))throw new FileNotFoundException("入力が見つかりません。ドライブ/所在を確認して再試行してください。",path);
   Files.RejectLinks(path);bool folder=Directory.Exists(path);string format=folder?"folder":Path.GetExtension(path).ToLowerInvariant();
   bool archive=new[]{".zip",".rar",".7z"}.Contains(format);
   if(!archive&&!folder&&!Files.MediaExtensions.Contains(format))throw new InvalidDataException("ZIP/RAR/7z、動画、ゲーム/動画フォルダーを選択してください。");
   string[] inputs=folder?Directory.EnumerateFiles(path,"*",SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToArray():[path];
   if(folder&&inputs.Length>store.GetSettings().MaxFiles)throw new InvalidDataException("フォルダーのファイル数が登録上限を超えています。");
   using var inputProtection=new Files.ReadProtection(inputs,ct);
   string? directoryKey=folder?FolderIdentity.Key(path):null;
   FileProof[] inventory=folder?await Files.Inventory(path,ct):[];
   string hash=folder?Files.InventoryHash(inventory):await Files.Hash(path,ct);long bytes=folder?inventory.Sum(f=>f.Bytes):new FileInfo(path).Length;
   ArchiveInspection? inspection=archive?await new ArchiveTool(store.GetSettings()).Inspect(path,ArchivePasswords.Resolve(store,password),ct):null;
   ArchiveEntry[] entries=inspection?.Entries??(folder?inventory.Select(f=>new ArchiveEntry(f.Path,f.Bytes,false,Files.Kind(f.Path))).ToArray():[new(Path.GetFileName(path),bytes,false,"video")]);
   string kind=ImportClassification.From(entries).Kind;
   Boundary?.Invoke("import-inspected");ct.ThrowIfCancellationRequested();
   if(folder&&(FolderIdentity.Key(path)!=directoryKey||!inputs.SequenceEqual(Directory.EnumerateFiles(path,"*",SearchOption.AllDirectories).Order(StringComparer.Ordinal))))throw new IOException("検査中にフォルダー構成が変更されました。再試行してください。");
   using var c=store.Open();using var t=c.BeginTransaction();string? artifact=Store.Scalar(c,"SELECT id FROM Artifact WHERE sha256=$hash AND bytes=$bytes",t,("$hash",hash),("$bytes",bytes)) as string;
   bool reused=artifact!=null;artifact??=Store.Id();
   if(!reused)Store.Exec(c,"INSERT INTO Artifact VALUES($id,$hash,$bytes,$format)",t,("$id",artifact),("$hash",hash),("$bytes",bytes),("$format",format));
   if(inspection!=null)Store.Exec(c,"INSERT INTO ArtifactInspection VALUES($a,$state,$error,$now) ON CONFLICT(artifactId) DO UPDATE SET state=CASE WHEN ArtifactInspection.state='known' THEN 'known' ELSE excluded.state END,error=excluded.error,inspectedUtc=excluded.inspectedUtc",t,("$a",artifact),("$state",inspection.Known?"known":"unverified"),("$error",inspection.Error),("$now",Store.Now()));
   Store.Exec(c,"INSERT INTO FileLocation VALUES($id,$a,$path,'present',$now) ON CONFLICT(artifactId,path) DO UPDATE SET state='present',verifiedUtc=excluded.verifiedUtc",t,("$id",Store.Id()),("$a",artifact),("$path",path),("$now",Store.Now()));
   string? work=null,priorArtifact=null,matchedInstallation=null;string mutablePaths="[]";
   if(folder)
   {
    var known=Store.Read(c,"SELECT b.workId,b.artifactId,b.installationId,b.mutablePaths,mat.manifest,COALESCE(r.workId,b.workId),w.kind FROM FolderBinding b JOIN Materialization mat ON mat.artifactId=b.artifactId LEFT JOIN Installation i ON i.id=b.installationId LEFT JOIN Release r ON r.id=i.releaseId JOIN CanonicalWork cw ON cw.id=COALESCE(r.workId,b.workId) JOIN Work w ON w.id=cw.canonicalId WHERE b.directoryKey=$key ORDER BY b.observedUtc DESC",r=>new {Work=r.GetString(5),Artifact=r.GetString(1),Installation=r.IsDBNull(2)?null:r.GetString(2),Mutable=r.GetString(3),Manifest=r.GetString(4),Kind=r.GetString(6)},t,("$key",directoryKey));
    var proven=known.Where(b=>FolderIdentity.Compatible(JsonSerializer.Deserialize<FileProof[]>(b.Manifest)!,inventory,b.Kind,FolderIdentity.Mutable(c,t,b.Mutable,b.Installation))).ToArray();
    if(proven.Select(b=>(Work:Store.WorkId(c,b.Work,t),b.Installation)).Distinct().Count()==1)
    {
     var match=proven[0];work=Store.WorkId(c,match.Work,t);priorArtifact=match.Artifact;matchedInstallation=match.Installation;mutablePaths=match.Mutable;
     string? release=matchedInstallation==null?null:Store.Scalar(c,"SELECT releaseId FROM Installation WHERE id=$id",t,("$id",matchedInstallation)) as string;
     Store.Exec(c,"INSERT OR IGNORE INTO WorkArtifact VALUES($w,$a,$r)",t,("$w",work),("$a",artifact),("$r",release));
     if(release!=null)Store.Exec(c,"INSERT OR IGNORE INTO ReleaseArtifact VALUES($r,$a)",t,("$r",release),("$a",artifact));
     if(matchedInstallation!=null)
     {
      var previous=Store.Read(c,"SELECT root,executable FROM Installation WHERE id=$id",r=>(Root:r.GetString(0),Exe:r.IsDBNull(1)?null:r.GetString(1)),t,("$id",matchedInstallation)).Single();
      string? executable=previous.Exe==null?null:Path.Combine(path,Files.SafeRelative(Path.GetRelativePath(previous.Root,previous.Exe)));
      Store.Exec(c,"UPDATE Installation SET artifactId=$a,root=$root,executable=$exe,state='available' WHERE id=$id",t,("$a",artifact),("$root",path),("$exe",executable),("$id",matchedInstallation));
     }
     Tags.Audit(c,t,"folder-continuity",work,new {directoryKey,priorArtifact,artifact,path,matchedInstallation,rule="directory-and-immutable-content-v1"});
    }
    else if(known.Count>0)Tags.Audit(c,t,"folder-needs-review",directoryKey!,new {path,artifact,prior=known.Select(b=>new{b.Work,b.Artifact,b.Installation}),reason="内容または確定対応が競合。旧作品とセーブ互換性を再利用しません。"});
   }
   var parents=Store.Read(c,"SELECT DISTINCT cw.canonicalId,w.title,w.kind FROM WorkArtifact wa JOIN CanonicalWork cw ON cw.id=wa.workId JOIN Work w ON w.id=cw.canonicalId WHERE wa.artifactId=$a ORDER BY w.title,cw.canonicalId",r=>new ImportParentChoice(r.GetString(0),r.GetString(1),r.GetString(2)),t,("$a",artifact)).ToArray();
   if(preferredWorkId!=null){string preferred=Store.WorkId(c,preferredWorkId,t);if(!parents.Any(p=>p.Id==preferred)||work!=null&&work!=preferred)throw new InvalidOperationException("選択した作品と、この保管物の確定対応が一致しません。候補を再確認してください。");work=preferred;}
   if(work==null&&parents.Length>1)throw new ImportAssociationRequiredException(parents,path);
   if(work==null&&parents.Length==1)work=parents[0].Id;
   if(preferredReleaseId!=null)
   {
    if(!folder)throw new InvalidOperationException("版の選択はフォルダー配置の登録に使用します。アーカイブは展開後に版を指定して配置を登録してください。");
    if(Store.Scalar(c,"SELECT ra.releaseId FROM ReleaseArtifact ra JOIN Release r ON r.id=ra.releaseId JOIN CanonicalWork cw ON cw.id=r.workId WHERE ra.releaseId=$r AND ra.artifactId=$a AND cw.canonicalId=$w",t,("$r",preferredReleaseId),("$a",artifact),("$w",work))==null)throw new InvalidOperationException("選択した版は、この作品と保管物の確定対応にありません。");
    string? bound=Store.Scalar(c,"SELECT releaseId FROM Installation WHERE artifactId=$a AND root=$root COLLATE NOCASE",t,("$a",artifact),("$root",path)) as string;
    if(bound!=null&&bound!=preferredReleaseId)throw new InvalidOperationException("この所在は別の版へ登録済みです。既存の配置・セーブ対応を保持して選択の不一致を保留しました。");
   }
   if(work==null)
   {
    work=Store.Id();string title=folder?Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar)):Path.GetFileNameWithoutExtension(path);
    Store.Exec(c,"INSERT INTO Work(id,title,kind,createdUtc,updatedUtc) VALUES($id,$title,$kind,$now,$now)",t,("$id",work),("$title",title),("$kind",kind),("$now",Store.Now()));
    string? release=null;if(kind is "game" or "mixed") {release=Store.Id();Store.Exec(c,"INSERT INTO Release(id,workId) VALUES($id,$w)",t,("$id",release),("$w",work));}
    Store.Exec(c,"INSERT INTO WorkArtifact VALUES($w,$a,$r)",t,("$w",work),("$a",artifact),("$r",release));
    if(folder&&release!=null)Store.Exec(c,"INSERT INTO Installation VALUES($id,$r,$a,$root,NULL,'available',0)",t,("$id",Store.Id()),("$r",release),("$a",artifact),("$root",path));
   }
   else if(folder)
   {
    var installs=Store.Read(c,"SELECT i.id,i.root,i.executable,i.releaseId FROM Installation i JOIN Release r ON r.id=i.releaseId WHERE i.artifactId=$a AND i.managed=0 AND r.workId=$w",r=>(Id:r.GetString(0),Root:r.GetString(1),Executable:r.IsDBNull(2)?null:r.GetString(2),Release:r.GetString(3)),t,("$a",artifact),("$w",work));
    if(!installs.Any(i=>string.Equals(i.Root,path,StringComparison.OrdinalIgnoreCase)))
    {
     var releaseChoices=Store.Read(c,"SELECT r.id,r.workId,r.version,r.platform,r.language,r.edition,r.role FROM Release r JOIN ReleaseArtifact ra ON ra.releaseId=r.id JOIN CanonicalWork cw ON cw.id=r.workId WHERE ra.artifactId=$a AND cw.canonicalId=$w",r=>new ReleaseRow(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetString(4),r.GetString(5),r.GetString(6)),t,("$a",artifact),("$w",work)).ToArray();
     if(preferredReleaseId!=null&&!releaseChoices.Any(r=>r.Id==preferredReleaseId))throw new InvalidOperationException("選択した版は、この作品と保管物の対応にありません。");
     if(releaseChoices.Length>1&&preferredReleaseId==null)throw new ReleaseAssociationRequiredException(releaseChoices,path,work);
     string? selectedRelease=preferredReleaseId??releaseChoices.SingleOrDefault()?.Id;
     var eligible=installs.Where(i=>i.Release==selectedRelease).ToArray();
     var absent=eligible.Where(i=>!Directory.Exists(i.Root)).ToArray();
     if(absent.Length==1){var prior=absent[0];string? executable=prior.Executable==null?null:Path.Combine(path,Files.SafeRelative(Path.GetRelativePath(prior.Root,prior.Executable)));Store.Exec(c,"UPDATE Installation SET root=$root,executable=$exe,state='available' WHERE id=$id",t,("$root",path),("$exe",executable),("$id",prior.Id));}
     else if(selectedRelease!=null)Store.Exec(c,"INSERT INTO Installation VALUES($id,$r,$a,$root,NULL,'available',0)",t,("$id",Store.Id()),("$r",selectedRelease),("$a",artifact),("$root",path));
    }
   }
   if(inspection?.Known==true)Store.Exec(c,"UPDATE Work SET kind=$kind,updatedUtc=$now WHERE id=$w AND NOT EXISTS(SELECT 1 FROM WorkFieldManual WHERE workId=$w AND field='kind') AND kind<>$kind",t,("$w",work),("$kind",kind),("$now",Store.Now()));
   string registrationKind=Store.Scalar(c,"SELECT kind FROM Work WHERE id=$w",t,("$w",work)) as string??kind;int ordinal=0;
   // Header-encrypted archives can first be registered without a known kind or release.
   // Once their contents are confirmed, establish the same release link as a new game import.
   if(inspection?.Known==true&&(registrationKind is "game" or "mixed")&&Store.Scalar(c,"SELECT ra.releaseId FROM ReleaseArtifact ra JOIN Release r ON r.id=ra.releaseId WHERE ra.artifactId=$a AND r.workId=$w LIMIT 1",t,("$a",artifact),("$w",work))==null)
   {
    string release=Store.Id();Store.Exec(c,"INSERT INTO Release(id,workId) VALUES($r,$w);UPDATE WorkArtifact SET releaseId=$r WHERE workId=$w AND artifactId=$a",t,("$r",release),("$w",work),("$a",artifact));
   }
   var matchedPaths=folder&&priorArtifact!=null?FolderIdentity.Match(JsonSerializer.Deserialize<FileProof[]>(Store.Scalar(c,"SELECT manifest FROM Materialization WHERE artifactId=$a",t,("$a",priorArtifact)) as string??"[]")!,inventory):new Dictionary<string,string>();
   foreach(var entry in entries.Where(e=>!e.Directory))
   {
    var e=entry;
    if(!archive&&!folder&&reused){var original=Store.Scalar(c,"SELECT path FROM ArchiveMember WHERE artifactId=$a LIMIT 1",t,("$a",artifact)) as string;if(original!=null)e=entry with {Path=original};}
    string? member=Store.Scalar(c,"SELECT id FROM ArchiveMember WHERE artifactId=$a AND path=$path",t,("$a",artifact),("$path",e.Path)) as string;
    if(member==null){member=Store.Id();Store.Exec(c,"INSERT INTO ArchiveMember VALUES($id,$a,$path,$kind,$bytes,$hash)",t,("$id",member),("$a",artifact),("$path",e.Path),("$kind",e.Kind),("$bytes",e.Bytes),("$hash",folder?inventory.Single(f=>f.Path==e.Path).Sha256:!archive?hash:null));}
    // A mixed/game archive is kept as game components until the user explicitly classifies it.
    if(registrationKind=="video"&&e.Kind=="video"&&Store.Scalar(c,"SELECT mediaId FROM MediaSource WHERE memberId=$m",t,("$m",member))==null)
    {
     string? media=null;
     if(folder&&priorArtifact!=null)
     {
      var proof=inventory.Single(f=>f.Path==e.Path);
      if(matchedPaths.TryGetValue(e.Path,out var oldPath))media=Store.Scalar(c,"SELECT ms.mediaId FROM MediaSource ms JOIN ArchiveMember am ON am.id=ms.memberId WHERE ms.artifactId=$a AND am.path=$path AND am.sha256=$hash AND am.bytes=$bytes AND NOT EXISTS(SELECT 1 FROM MediaSource now WHERE now.mediaId=ms.mediaId AND now.artifactId=$new)",t,("$a",priorArtifact),("$path",oldPath),("$hash",proof.Sha256),("$bytes",proof.Bytes),("$new",artifact)) as string;
     }
     if(media==null){media=Store.Id();Store.Exec(c,"INSERT INTO MediaItem(id,workId,title,ordinal) VALUES($id,$w,$title,$ordinal)",t,("$id",media),("$w",work),("$title",Path.GetFileName(e.Path)),("$ordinal",ordinal));}
     Store.Exec(c,"INSERT INTO MediaSource VALUES($m,$member,$a)",t,("$m",media),("$member",member),("$a",artifact));
     // A split child keeps its current parent and receives the new verified source there.
     Store.Exec(c,"INSERT OR IGNORE INTO WorkArtifact SELECT workId,$a,NULL FROM MediaItem WHERE id=$id",t,("$a",artifact),("$id",media));
    }ordinal++;
   }
   if(folder)
   {
    if(FolderIdentity.Key(path)!=directoryKey)throw new IOException("検査中にフォルダーが置き換わりました。再試行してください。");
    if(!inputs.SequenceEqual(Directory.EnumerateFiles(path,"*",SearchOption.AllDirectories).Order(StringComparer.Ordinal)))throw new IOException("DB保存前にフォルダー構成が変更されました。再試行してください。");
    string? installation=matchedInstallation??Store.Scalar(c,"SELECT id FROM Installation WHERE artifactId=$a AND root=$root AND managed=0",t,("$a",artifact),("$root",path)) as string;
    Store.Exec(c,"INSERT INTO FolderBinding VALUES($id,$key,$w,$i,$a,$root,$mutable,$now) ON CONFLICT(directoryKey,artifactId) DO UPDATE SET root=excluded.root,observedUtc=excluded.observedUtc",t,("$id",Store.Id()),("$key",directoryKey),("$w",work),("$i",installation),("$a",artifact),("$root",path),("$mutable",mutablePaths),("$now",Store.Now()));
    Store.Exec(c,"UPDATE FileLocation SET state='changed',verifiedUtc=$now WHERE path=$path AND artifactId<>$a;UPDATE Installation SET state='changed' WHERE root=$path AND artifactId<>$a AND managed=0;UPDATE Materialization SET state='changed' WHERE root=$path AND artifactId<>$a AND artifactId IN(SELECT id FROM Artifact WHERE format='folder')",t,("$now",Store.Now()),("$path",path),("$a",artifact));
   }
   if(!archive)
   {
    string root=folder?path:Path.GetDirectoryName(path)!;var proofs=folder?inventory:[new FileProof(Path.GetFileName(path),bytes,hash)];
    Store.Exec(c,"INSERT INTO Materialization VALUES($a,$root,'complete',$manifest) ON CONFLICT(artifactId) DO UPDATE SET root=excluded.root,state='complete',manifest=excluded.manifest",t,("$a",artifact),("$root",root),("$manifest",JsonSerializer.Serialize(proofs)));
   }
   if(!archive)MediaAnalysis.EnqueueReady(c,t,artifact);
   Boundary?.Invoke("import-before-db");t.Commit();Boundary?.Invoke("import-after-db");jobs.Finish(job,"complete","committed",null);
   var detail=new Catalog(store).Detail(work);return new(work,artifact,detail.Media.Length,reused,detail.Work.Kind);
  }
  catch(Exception e){if(job!=null)jobs.Finish(job,e is ImportAssociationRequiredException or ReleaseAssociationRequiredException?"needs-review":e is OperationCanceledException?"cancelled":"failed","checking",e.Message);throw;}
  finally{mutation.Release();publication.Dispose();}
 }
 public Task<string> Expand(string artifact,string password="",CancellationToken ct=default)
     => expansion.Expand(artifact, password, ct, name => Boundary?.Invoke(name));
 public Task Recover(CancellationToken ct=default) => expansion.Recover(ct);
 public async Task Classify(string work,string kind,CancellationToken ct=default)
 {
  if(!new[]{"video","game","mixed","unknown"}.Contains(kind))throw new ArgumentException("種類が不正です。");
  using var publication=await store.ProtectPublication(ct);await mutation.WaitAsync(ct);try
  {
   using var c=store.Open();using var t=c.BeginTransaction();work=Store.WorkId(c,work,t);Store.Exec(c,"UPDATE Work SET kind=$kind,manual=1,updatedUtc=$now WHERE id=$w;INSERT OR IGNORE INTO WorkFieldManual VALUES($w,'kind')",t,("$kind",kind),("$now",Store.Now()),("$w",work));
   if(kind is "game" or "mixed")
   {
    foreach(var artifact in Store.Read(c,"SELECT wa.artifactId,mat.root,mat.state FROM WorkArtifact wa LEFT JOIN Materialization mat ON mat.artifactId=wa.artifactId WHERE wa.workId=$w AND NOT EXISTS(SELECT 1 FROM ReleaseArtifact ra JOIN Release r ON r.id=ra.releaseId WHERE ra.artifactId=wa.artifactId AND r.workId=$w)",r=>(Id:r.GetString(0),Root:r.IsDBNull(1)?null:r.GetString(1),State:r.IsDBNull(2)?null:r.GetString(2)),t,("$w",work)))
    {
     string release=Store.Id();Store.Exec(c,"INSERT INTO Release(id,workId) VALUES($id,$w);INSERT INTO ReleaseArtifact VALUES($id,$a);UPDATE WorkArtifact SET releaseId=$id WHERE workId=$w AND artifactId=$a",t,("$id",release),("$w",work),("$a",artifact.Id));
     if(artifact.Root!=null&&artifact.State=="complete")
     {
      bool folder=(Store.Scalar(c,"SELECT format FROM Artifact WHERE id=$a",t,("$a",artifact.Id)) as string)=="folder";Store.Exec(c,"INSERT INTO Installation VALUES($id,$r,$a,$root,NULL,'available',$managed) ON CONFLICT(artifactId,root) DO NOTHING",t,("$id",Store.Id()),("$r",release),("$a",artifact.Id),("$root",artifact.Root),("$managed",folder?0:1));
      if(folder)Store.Exec(c,"UPDATE FolderBinding SET installationId=(SELECT id FROM Installation WHERE artifactId=$a AND root=$root AND releaseId=$r) WHERE artifactId=$a AND root=$root AND workId=$w",t,("$a",artifact.Id),("$root",artifact.Root),("$r",release),("$w",work));
     }
    }
   }
   if(kind=="video")
   {
    var members=Store.Read(c,"SELECT am.id,am.artifactId,am.path FROM ArchiveMember am JOIN WorkArtifact wa ON wa.artifactId=am.artifactId WHERE wa.workId=$w AND am.kind='video' AND NOT EXISTS(SELECT 1 FROM MediaSource ms WHERE ms.memberId=am.id)",r=>(Id:r.GetString(0),Artifact:r.GetString(1),Path:r.GetString(2)),t,("$w",work));int ordinal=0;
    foreach(var m in members){string id=Store.Id();Store.Exec(c,"INSERT INTO MediaItem(id,workId,title,ordinal) VALUES($id,$w,$title,$n)",t,("$id",id),("$w",work),("$title",Path.GetFileName(m.Path)),("$n",ordinal++));Store.Exec(c,"INSERT INTO MediaSource VALUES($id,$member,$a)",t,("$id",id),("$member",m.Id),("$a",m.Artifact));}
   }if(kind=="video")foreach(var artifact in Store.Read(c,"SELECT artifactId FROM WorkArtifact WHERE workId=$w",r=>r.GetString(0),t,("$w",work)))MediaAnalysis.EnqueueReady(c,t,artifact);t.Commit();
  }finally{mutation.Release();publication.Dispose();}
 }
 public async Task<string> MediaPath(string id,string password="",CancellationToken ct=default)
 {
  using var c=store.Open();var sources=Store.Read(c,"SELECT ms.artifactId,am.path,am.sha256,a.format,a.sha256,am.bytes FROM MediaSource ms JOIN ArchiveMember am ON am.id=ms.memberId JOIN Artifact a ON a.id=ms.artifactId WHERE ms.mediaId=$id ORDER BY (SELECT MAX(verifiedUtc) FROM FileLocation WHERE artifactId=a.id) DESC",r=>(Artifact:r.GetString(0),Path:r.GetString(1),Hash:r.IsDBNull(2)?null:r.GetString(2),Format:r.GetString(3),ArtifactHash:r.GetString(4),Bytes:r.GetInt64(5)),null,("$id",id));
  var failures=new List<string>();
  foreach(var source in sources)
  {
   try
   {
    if(Files.MediaExtensions.Contains(source.Format)||source.Format=="folder")
    {
     foreach(var location in Store.Read(c,"SELECT path FROM FileLocation WHERE artifactId=$a ORDER BY verifiedUtc DESC",r=>r.GetString(0),null,("$a",source.Artifact)))
     {try{string file=source.Format=="folder"?Path.Combine(location,Files.SafeRelative(source.Path)):location;if(!File.Exists(file))continue;Files.RejectLinkAncestors(file);if(new FileInfo(file).Length==source.Bytes&&await Files.Hash(file,ct)==(source.Hash??source.ArtifactHash))return file;}catch(Exception e) when(e is IOException or UnauthorizedAccessException){failures.Add(e.Message);}}
     throw new FileNotFoundException("同一内容の動画が不在です。");
    }
    string root=await Expand(source.Artifact,password,ct);string expanded=Path.Combine(root,Files.SafeRelative(source.Path));
    if(!File.Exists(expanded)||new FileInfo(expanded).Length!=source.Bytes||source.Hash!=null&&await Files.Hash(expanded,ct)!=source.Hash)throw new InvalidDataException("動画の内容が登録時と異なります。");return expanded;
   }
   catch(Exception e) when(e is IOException or InvalidDataException){failures.Add(e.Message);}
  }
  throw new FileNotFoundException("登録済み動画の検証に失敗しました。所在を選択して再登録してください。 "+string.Join(" / ",failures));
 }
}
