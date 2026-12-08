using Library.Core;
using System.Diagnostics;
using System.Text.Json;

string mode=args.ElementAtOrDefault(0)??"verify";
string root=Path.GetFullPath(args.ElementAtOrDefault(1)??"artifacts/acceptance");
if(mode=="official-tags"){await OfficialTagSuite.Run(root);return;}
if(mode=="expansion-progress"){await ExpansionProgressSuite.Run(root);return;}
if(mode=="concurrent"){await ConcurrentSuite.Run(root);return;}
if(mode=="language-preference"){await LanguagePreferenceSuite.Run(root);return;}
if(mode=="link-refresh"){await LinkRefreshSuite.Run(root);return;}
if(mode=="gateway-retry"){await GatewayRetrySuite.Run(root);return;}
if(mode=="mirror-fallback"){await MirrorFallbackSuite.Run(root);return;}
if(mode=="browser-download"){await BrowserDownloadSuite.Run(root);return;}
if(mode=="drive-confirmation"){await DriveConfirmationSuite.Run(root,args.ElementAtOrDefault(2));return;}
if(mode=="download-staging"){await DownloadStagingSuite.Run(root);return;}
if(mode=="organization"){await OrganizationSuite.Run(root);return;}
if(mode=="releases"){await ReleaseSuite.Run(root);return;}
if(mode=="release-crash-child"){await ReleaseSuite.Child(root,args[2]);return;}
if(mode=="safety"){await SafetySuite.Run(root);return;}
if(mode=="environment"){await EnvironmentSuite.Run(root);return;}
if(mode=="completion"){await CompletionSuite.Run(root);return;}
if(mode=="saves"){await SaveSuite.Run(root);return;}
if(mode=="save-crash-child"){await SaveSuite.Child(root,args[2]);return;}
if(mode=="storage"){await StorageSuite.Run(root);return;}
if(mode=="archives"){await ArchiveSuite.Run(root);return;}
if(mode=="archive-crash-child"){await ArchiveSuite.Child(root,args[2]);return;}
if(mode=="media"){await MediaSuite.Run(root);return;}
if(mode=="metadata"){await MetadataSuite.Run(root);return;}
if(mode=="downloads"){await DownloadSuite.Run(root);return;}
if(mode=="pipeline"){await PipelineSuite.Run(root);return;}
if(mode=="routing"){await RoutingSuite.Run(root);return;}
if(mode=="article-gateway"){await ArticleGatewaySuite.Run(root);return;}
if(mode=="article-gateway-complete"){await ArticleGatewaySuite.Run(root,true);return;}
if(mode=="download-crash-child"){await DownloadSuite.Child(root,args[2],args[3]);return;}
if(mode=="browse"){await BrowseSuite.Run(root);return;}
if(mode=="storage-crash-child"){await StorageSuite.Child(root,args[2]);return;}
if(mode=="recovery"){await RecoverySuite.Run(root);return;}
if(mode=="crash-child"){await RecoverySuite.Child(root,args[2],args.ElementAtOrDefault(3));return;}
if(mode=="tool-owner"){await RecoverySuite.ToolOwner(root);return;}
if(mode is "tool-large-output" or "tool-linger"){await RecoverySuite.ToolHelper(root,mode=="tool-large-output");return;}
var store=new Store(root);var catalog=new Catalog(store);var importer=new Importer(store);var settings=store.GetSettings();settings.SevenZip=@"C:\Users\einn\scoop\apps\7zip\current\7z.exe";store.SaveSettings(settings);
if(mode=="set-language")
{
 string language=args.ElementAtOrDefault(2)??"";if(language is not ("ja" or "en")||!root.StartsWith(Path.GetFullPath("artifacts")+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Language fixture setup requires ja/en and an owned artifacts root.");
 settings.Language=language;store.SaveSettings(settings);Console.WriteLine("Persisted fixture UI language: "+language);return;
}
if(mode=="seed")
{
 using var c=store.Open();if(Convert.ToInt32(Store.Scalar(c,"SELECT COUNT(*) FROM Work"))!=0)throw new InvalidOperationException("Seed requires empty benchmark DB.");
 using var t=c.BeginTransaction();var now=Store.Now();
 for(int i=0;i<10000;i++)
 {
  var work=Store.Id();Store.Exec(c,"INSERT INTO Work(id,title,kind,description,createdUtc,updatedUtc) VALUES($id,$name,'video',$description,$now,$now)",t,("$id",work),("$name",$"作品 {i:D5}"),("$description",$"シリーズ {i%100}"),("$now",now));
  string artifact=Store.Id();string hash=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("synthetic benchmark archive "+i)));
  Store.Exec(c,"INSERT INTO Artifact VALUES($id,$hash,500000,'.zip');INSERT INTO WorkArtifact VALUES($w,$id,NULL);INSERT INTO FileLocation VALUES($location,$id,$path,'unverified',$now)",t,("$id",artifact),("$hash",hash),("$w",work),("$location",Store.Id()),("$path",Path.Combine(root,"synthetic-references",$"archive-{i:D5}.zip")),("$now",now));
  for(int m=0;m<10;m++){string media=Store.Id(),member=Store.Id();Store.Exec(c,"INSERT INTO MediaItem(id,workId,title,ordinal) VALUES($id,$w,$title,$n);INSERT INTO ArchiveMember VALUES($member,$artifact,$path,'video',45939,NULL);INSERT INTO MediaSource VALUES($id,$member,$artifact)",t,("$id",media),("$w",work),("$title",$"動画 {m:D2} 作品 {i:D5}"),("$n",m),("$member",member),("$artifact",artifact),("$path",$"{m:D2}.mp4"));}
  if(i%10==0){const string tag="benchmark-tag";Store.Exec(c,"INSERT OR IGNORE INTO Tag(id,name,normalized) VALUES($id,'お気に入り','お気に入り')",t,("$id",tag));Store.Exec(c,"INSERT INTO TagOverride VALUES('work',$work,$tag,'add')",t,("$work",work),("$tag",tag));}
 }t.Commit();Console.WriteLine("seeded 10000 works / 100000 media / 1000 tagged works");return;
}
if(mode=="matchbench")
{
 using var c=store.Open();string matchWorkIds=JsonSerializer.Serialize(catalog.Search(new()).Items.Select(w=>w.Id));
 var outputs=new List<object>();foreach(string titleClause in new[]{"m.rowid IN(SELECT rowid FROM MediaSearch WHERE MediaSearch MATCH $fts)","EXISTS(SELECT 1 FROM MediaSearch WHERE rowid=m.rowid AND MediaSearch MATCH $fts)","m.rowid IN(SELECT rowid FROM MediaSearch WHERE rowid IN(SELECT rowid FROM MediaItem WHERE workId IN(SELECT value FROM json_each($ids))) AND MediaSearch MATCH $fts)"})
 {
  string sql="SELECT m.workId,COUNT(*) FROM MediaItem m WHERE m.workId IN(SELECT value FROM json_each($ids)) AND ("+titleClause+" OR m.id IN(SELECT mediaId FROM MediaPathSearch WHERE MediaPathSearch MATCH $fts)) GROUP BY m.workId";
  var times=new List<double>();for(int i=0;i<31;i++){var watch=Stopwatch.StartNew();var rows=Store.Read(c,sql,r=>(r.GetString(0),r.GetInt32(1)),null,("$ids",matchWorkIds),("$fts","\"動画 03\""));if(rows.Count!=60||rows.Any(r=>r.Item2!=1))throw new Exception("Match benchmark count changed.");if(i>0)times.Add(watch.Elapsed.TotalMilliseconds);}
  outputs.Add(new{titleClause,median=times.Order().ElementAt(15),p95=times.Order().ElementAt(28),plan=Store.Read(c,"EXPLAIN QUERY PLAN "+sql,r=>r.GetString(3),null,("$ids",matchWorkIds),("$fts","\"動画 03\""))});
 }Console.WriteLine(JsonSerializer.Serialize(outputs,new JsonSerializerOptions{WriteIndented=true}));return;
}
if(mode=="bench")
{
 var queries=new[]{new SearchRequest(),new SearchRequest(Text:"作品 000"),new SearchRequest(Text:"動画 03"),new SearchRequest(Tags:["お気に入り"]),new SearchRequest(Text:"シリーズ 20",Tags:["お気に入り"])};
 var expected=new[]{10000,100,10000,1000,100};var result=new List<object>();int index=0;foreach(var q in queries)
 {
  _=catalog.Search(q);var stages=new Dictionary<string,List<double>>();var times=new List<double>();for(int i=0;i<30;i++){var watch=Stopwatch.StartNew();var search=catalog.Search(q,(stage,elapsed)=>{if(!stages.TryGetValue(stage,out var values))stages[stage]=values=[];values.Add(elapsed);});times.Add(watch.Elapsed.TotalMilliseconds);if(search.Items.Length!=Math.Min(60,expected[index])||search.Total!=expected[index])throw new Exception($"query {index} expected {expected[index]}, actual {search.Total}");}times.Sort();result.Add(new {q,expected=expected[index++],p95=times[(int)Math.Ceiling(times.Count*.95)-1],median=times[times.Count/2],max=times[^1],runs=times.Count,stages=stages.ToDictionary(s=>s.Key,s=>new{median=s.Value.Order().ElementAt(s.Value.Count/2),p95=s.Value.Order().ElementAt((int)Math.Ceiling(s.Value.Count*.95)-1)})});
 }
 string json=JsonSerializer.Serialize(result,new JsonSerializerOptions{WriteIndented=true});File.WriteAllText(Path.Combine(root,"query-benchmark.json"),json);Console.WriteLine(json);return;
}
if(mode=="inspect")
{
 using var c=store.Open();Console.WriteLine(JsonSerializer.Serialize(new {works=Store.Scalar(c,"SELECT COUNT(*) FROM Work"),media=Store.Scalar(c,"SELECT COUNT(*) FROM MediaItem"),artifacts=Store.Scalar(c,"SELECT COUNT(*) FROM Artifact"),sqlite=Store.Scalar(c,"SELECT sqlite_version()"),foreignKeys=Store.Read(c,"PRAGMA foreign_key_check",r=>r.GetValue(0)),integrity=Store.Scalar(c,"PRAGMA integrity_check")}));return;
}
var zip=Path.GetFullPath("artifacts/fixtures/ten-videos.zip");
var first=await importer.Import(zip);
var initial=catalog.Detail(first.WorkId);
var mediaByPath=initial.Media.OrderBy(m=>m.RelativePath,StringComparer.Ordinal).Select(m=>(m.RelativePath,m.Id)).ToArray();
string taggedMedia=initial.Media[0].Id;
catalog.SetTag("media",[taggedMedia],"お気に入り","add");
for(int i=0;i<3;i++)
{
    var next=await importer.Import(zip);
    if(first.WorkId!=next.WorkId||first.ArtifactId!=next.ArtifactId)throw new Exception("Work or artifact ID changed");
    await importer.Expand(first.ArtifactId);
    var detail=catalog.Detail(first.WorkId);
    if(!mediaByPath.SequenceEqual(detail.Media.OrderBy(m=>m.RelativePath,StringComparer.Ordinal).Select(m=>(m.RelativePath,m.Id))))
        throw new Exception("Media ID changed for an archive path");
    if(!detail.Media.Single(m=>m.Id==taggedMedia).Tags.Contains("お気に入り"))throw new Exception("Media tag lost");
}
Console.WriteLine("V02 ZIP repeated import/expand x3: passed");
Console.WriteLine(JsonSerializer.Serialize(catalog.Detail(first.WorkId),new JsonSerializerOptions{WriteIndented=true}));
