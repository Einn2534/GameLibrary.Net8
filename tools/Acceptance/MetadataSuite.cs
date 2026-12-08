using Library.Core;
using System.Text.Json;

internal static class MetadataSuite
{
    public static async Task Run(string parent)
    {
        parent=Path.GetFullPath(parent);if(!parent.StartsWith(Path.GetFullPath("artifacts")+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Metadata tests require isolated artifacts root.");string root=Path.Combine(parent,"run-"+DateTime.UtcNow.ToString("yyyyMMdd-HHmmss")+"-"+Store.Id()[..8]);Directory.CreateDirectory(root);string vendor=File.ReadAllText("artifacts/vendor-latest.txt").Trim();var results=new List<object>();int failures=0;
        async Task Test(string name,Func<Store,string,Task<object>> body)
        {
            string path=Path.Combine(root,name);Directory.CreateDirectory(path);var store=new Store(Path.Combine(path,"db"));var s=store.GetSettings();s.SevenZip=Path.Combine(vendor,"7zip-26.03","7z.exe");s.Ffprobe=Path.Combine(vendor,"ffmpeg-9.0.2","ffprobe.exe");s.Ffmpeg=Path.Combine(vendor,"ffmpeg-9.0.2","ffmpeg.exe");store.SaveSettings(s);
            try{var evidence=await body(store,path);using var c=store.Open();Check((string?)Store.Scalar(c,"PRAGMA integrity_check")=="ok"&&Store.Read(c,"PRAGMA foreign_key_check",r=>r.GetValue(0)).Count==0,"integrity/FK");results.Add(new{name,passed=true,evidence});Console.WriteLine("PASS "+name);}catch(Exception e){failures++;results.Add(new{name,passed=false,error=e.ToString()});Console.WriteLine("FAIL "+name+" "+e.Message);}
            await File.WriteAllTextAsync(Path.Combine(root,"results.json"),JsonSerializer.Serialize(new{scope="Real Steam store HTTP JSON + image; actual pinned ffprobe; isolated synthetic Work records for deliberate source association. No claim of actual game content, native UI, kimochi article/downloader or full offline environment.",source="https://store.steampowered.com/app/620/",vendor,results},new JsonSerializerOptions{WriteIndented=true}));
        }
        string Work(Store store){using var c=store.Open();string id=Store.Id();Store.Exec(c,"INSERT INTO Work(id,title,kind,createdUtc,updatedUtc) VALUES($id,'metadata test fixture','game',$now,$now)",null,("$id",id),("$now",Store.Now()));return id;}
        const string url="https://store.steampowered.com/app/620/";
        await Test("malformed-steam-id-is-rejected-before-any-job",async(store,path)=>
        {
            string id=Work(store);var metadata=new WorkMetadata(store);string[] urls=["https://store.steampowered.com/app/620garbage/","https://store.steampowered.com/app/620garbage","https://store.steampowered.com/app/620%20/"];
            foreach(string bad in urls){bool rejected=false;try{await metadata.Acquire(id,bad);}catch(ArgumentException){rejected=true;}Check(rejected,"malformed ID rejected by acquisition");rejected=false;try{await metadata.ReadSource(bad);}catch(ArgumentException){rejected=true;}Check(rejected,"malformed ID rejected by direct source read");}
            using var c=store.Open();Check(Convert.ToInt32(Store.Scalar(c,"SELECT COUNT(*) FROM Job"))==0&&Convert.ToInt32(Store.Scalar(c,"SELECT COUNT(*) FROM ExternalIdentity"))==0,"no request job or verified ID created");return new{urls,rejected=true};
        });
        foreach(string boundary in new[]{"metadata-committed","image-published"})
        foreach(bool fail in new[]{false,true})
        await Test("merged-owner-"+boundary+(fail?"-delayed-failure":"-late-publication"),async(store,path)=>
        {
            string a=Work(store),b=Work(store);using var held=new ManualResetEventSlim();using var resume=new ManualResetEventSlim();var service=new WorkMetadata(store){Boundary=phase=>{if(phase==boundary){held.Set();if(!resume.Wait(TimeSpan.FromSeconds(60)))throw new TimeoutException("boundary resume");if(fail)throw new IOException("delayed original owner's failure");}}};
            var old=Task.Run(async()=>{try{await service.Acquire(a,url);return (Exception?)null;}catch(Exception e){return e;}});
            WorkInformation? before=null;string? decision=null;
            try{Check(held.Wait(TimeSpan.FromSeconds(45)),"real HTTP request reaches publication boundary");decision=new Identity(store).Merge(a,b,"isolated source association concurrency test");before=await new WorkMetadata(store).Acquire(b,"https://store.steampowered.com/app/570/");}
            finally{resume.Set();}
            var error=await old;Check(error!=null,"old owner cannot report successful publication after merge");var after=new WorkMetadata(store).Get(b);Check(before!=null&&after.ThumbnailHash==before.ThumbnailHash&&after.Thumbnail==before.Thumbnail&&after.FetchedUtc==before.FetchedUtc&&after.Error==null,"completed destination image and state untouched");
            using var c=store.Open();string source=(string)Store.Scalar(c,"SELECT sourceId FROM WorkMetadata WHERE workId=$w",null,("$w",b))!;Check(Convert.ToInt32(Store.Scalar(c,"SELECT error IS NULL FROM SourceRecord WHERE id=$id",null,("$id",source)))==1,"destination SourceRecord successful");Check((string?)Store.Scalar(c,"SELECT state FROM Job WHERE kind='metadata' AND target=$target",null,("$target",a+"|"+url))=="needs-review","original fixed target recorded for review");
            string package=await new AppBackup(store).Create(Path.Combine(path,"backups"));return new{a,b,decision,boundary,fail,before,after,error=error!.Message,package,jobs=new Catalog(store).Jobs()};
        });
        await Test("merge-and-undo-still-invalidates-running-owner",async(store,path)=>
        {
            string a=Work(store),b=Work(store);var identity=new Identity(store);var service=new WorkMetadata(store){Boundary=phase=>{if(phase=="metadata-committed"){string d=identity.Merge(a,b,"isolated merge and undo during metadata retrieval");identity.Undo(d);}}};bool rejected=false;try{await service.Acquire(a,url);}catch(InvalidOperationException){rejected=true;}
            using var c=store.Open();Check(rejected&&identity.Resolve(a)==a&&Convert.ToInt32(Store.Scalar(c,"SELECT thumbnailPath IS NULL FROM WorkMetadata WHERE workId=$w",null,("$w",a)))==1,"changed identity history invalidates publication despite canonical UUID returning to original");Check((string?)Store.Scalar(c,"SELECT state FROM Job WHERE kind='metadata'",null)=="needs-review","needs review, not completed");return new{a,b,rejected,jobs=new Catalog(store).Jobs()};
        });
        await Test("backup-rejects-source-with-unrelated-canonical-owner",async(store,path)=>
        {
            string a=Work(store),b=Work(store);var metadata=new WorkMetadata(store);await metadata.Acquire(a,url);await metadata.Acquire(b,"https://store.steampowered.com/app/570/");using(var c=store.Open())Store.Exec(c,"UPDATE WorkMetadata SET sourceId=(SELECT sourceId FROM WorkMetadata WHERE workId=$b) WHERE workId=$a",null,("$a",a),("$b",b));
            bool rejected=false;try{await new AppBackup(store).Create(Path.Combine(path,"backups"));}catch(InvalidDataException){rejected=true;}Check(rejected,"FK-valid but unrelated source ownership must not become valid backup");return new{a,b,rejected};
        });
        await Test("backup-rejects-applied-source-with-no-work",async(store,path)=>
        {
            string a=Work(store);var metadata=new WorkMetadata(store);await metadata.Acquire(a,url);using(var c=store.Open())Store.Exec(c,"UPDATE SourceRecord SET workId=NULL WHERE id=(SELECT sourceId FROM WorkMetadata WHERE workId=$a)",null,("$a",a));
            bool rejected=false;try{await new AppBackup(store).Create(Path.Combine(path,"backups"));}catch(InvalidDataException){rejected=true;}Check(rejected,"FK-valid unassigned source cannot be applied Work metadata");return new{a,rejected};
        });
        await Test("real-steam-source-id-tags-manual-priority-and-restart-cache",async(store,path)=>
        {
            string id=Work(store);var metadata=new WorkMetadata(store);var first=await metadata.Acquire(id,url);using var c=store.Open();var external=Store.Read(c,"SELECT provider,externalId,productType,verified FROM ExternalIdentity WHERE workId=$w",r=>new{provider=r.GetString(0),externalId=r.GetString(1),productType=r.GetString(2),verified=r.GetBoolean(3)},null,("$w",id)).Single();Check(external.provider=="steam"&&external.externalId=="620"&&external.productType=="game"&&external.verified,"actual response verifies namespaced ID and product type");Check(first.Thumbnail!=null&&metadata.ReadThumbnail(id).Length>0&&first.Sources.Single(s=>s.Provider=="steam").Summary.Contains("Portal 2"),"actual cached image and original source response");string sourceId=first.Sources.Single(s=>s.Provider=="steam").Id;
            var catalog=new Catalog(store);string automatic=catalog.Detail(id).Work.Tags.First();catalog.SetTag("work",[id],automatic,"exclude");catalog.SetTag("work",[id],"manual metadata tag","add");catalog.EditWork(id,"手動の表示名","game","手動の説明",confirmKind:false);await metadata.SetLinks(id,"https://example.com/manually-chosen-article","https://example.com/manually-chosen-store");string image=await metadata.SetThumbnail(id,first.Thumbnail!);var next=await metadata.Acquire(id,url);var work=catalog.Detail(id).Work;
            Check(work.Title=="手動の表示名"&&work.Description=="手動の説明"&&next.ArticleUrl.Contains("manually-chosen-article")&&next.StoreUrl.Contains("manually-chosen-store")&&next.Thumbnail==image&&next.ManualThumbnail,"manual fields and image survive reacquisition");Check(work.Tags.Contains("manual metadata tag")&&!work.Tags.Contains(automatic)&&next.Sources.Single(s=>s.Provider=="steam").Id==sourceId,"source UUID and manual/excluded tags survive actual refetch");var original=metadata.SourceDocument(sourceId);Check(original.Raw.StartsWith("{\"620\"")&&original.ResponseUrl.StartsWith("https://store.steampowered.com/api/appdetails"),"actual raw HTTP JSON and response URL retained separately from lightweight summary");await File.WriteAllTextAsync(Path.Combine(path,"source-response.json"),original.Raw);var s=store.GetSettings();s.Ffprobe=Path.Combine(path,"unavailable-ffprobe.exe");s.Ffmpeg=Path.Combine(path,"unavailable-ffmpeg.exe");store.SaveSettings(s);var restarted=new WorkMetadata(new Store(store.Root));Check(restarted.ReadThumbnail(id).SequenceEqual(metadata.ReadThumbnail(id))&&restarted.Get(id).Sources.Single(s=>s.Provider=="steam").Id==sourceId,"new Store reads cached image and provenance without external tools or HTTP");return new{first,next,external,work,cached=restarted.Get(id),originalResponseUrl=original.ResponseUrl,rawEvidence="source-response.json"};
        });
        await Test("same-service-id-is-conflict-candidate-with-two-fixed-works",async(store,path)=>
        {
            string a=Work(store),b=Work(store);var metadata=new WorkMetadata(store);await metadata.Acquire(a,url);await metadata.Acquire(b,url);using var c=store.Open();Check(Convert.ToInt32(Store.Scalar(c,"SELECT COUNT(*) FROM Work WHERE mergedInto IS NULL"))==2,"verified service ID does not silently merge work or files");var candidates=new Identity(store).Candidates();Check(candidates.Any(x=>(x.LeftId==a&&x.RightId==b)||(x.LeftId==b&&x.RightId==a)),"duplicate actual external ID surfaces explicit conflict candidate");return new{a,b,candidates};
        });
        await Test("real-service-failure-and-cancel-retain-completed-data",async(store,path)=>
        {
            string id=Work(store);var service=new WorkMetadata(store);var before=await service.Acquire(id,url);bool failed=false;try{await service.Acquire(id,"https://store.steampowered.com/app/2147483647/");}catch(InvalidDataException){failed=true;}var after=service.Get(id);Check(failed&&after.Thumbnail==before.Thumbnail&&after.Error!=null&&service.ReadThumbnail(id).Length>0,"actual unavailable app result reports failure while prior cache survives");
            string other=Work(store);using var cancel=new CancellationTokenSource();var interrupted=new WorkMetadata(store){Boundary=b=>{if(b=="metadata-committed")cancel.Cancel();}};bool stopped=false;try{await interrupted.Acquire(other,url,cancel.Token);}catch(OperationCanceledException){stopped=true;}var partial=interrupted.Get(other);Check(stopped&&partial.Thumbnail==null&&partial.Sources.Single(s=>s.Provider=="steam").Summary.Contains("Portal 2")&&partial.Error!=null,"cancellation after real source commit retains completed metadata");interrupted.Boundary=null;var retry=await interrupted.Acquire(other,url);Check(retry.Error==null&&retry.Thumbnail!=null&&retry.Sources.Single(s=>s.Provider=="steam").Id==partial.Sources.Single(s=>s.Provider=="steam").Id,"retry completes image with same SourceRecord UUID");return new{before,after,partial,retry,jobs=new Catalog(store).Jobs()};
        });
        await Test("work-image-publication-tamper-and-whole-backup-boundary",async(store,path)=>
        {
            string id=Work(store);var service=new WorkMetadata(store){Boundary=b=>{if(b=="image-published")File.AppendAllText(Directory.GetFiles(Path.Combine(store.Root,"cache","work"),"*.jpg").Single(),"changed after publish");}};bool failed=false;try{await service.Acquire(id,url);}catch(InvalidDataException){failed=true;}Check(failed&&service.Get(id).Thumbnail==null&&service.Get(id).Error!=null,"changed image never becomes saved metadata");service.Boundary=null;var valid=await service.Acquire(id,url);string package=await new AppBackup(store).Create(Path.Combine(path,"backups"));string restored=await new AppBackup(store).Restore(package,Path.Combine(path,"restored"));var offline=new WorkMetadata(new Store(restored));Check(offline.Get(id).Sources.Single(s=>s.Provider=="steam").Id==valid.Sources.Single(s=>s.Provider=="steam").Id&&offline.ReadThumbnail(id).SequenceEqual(service.ReadThumbnail(id)),"backup restores cached image and same provenance under separate root");File.Delete(valid.Thumbnail!);failed=false;try{await new AppBackup(store).Create(Path.Combine(path,"missing-image-backup"));}catch(InvalidDataException){failed=true;}Check(failed,"backup rejects DB-referenced missing work image");return new{valid,package,restored,cached=offline.Get(id),missingRejected=failed};
        });
        await Test("manual-title-does-not-freeze-unknown-content-kind",async(store,path)=>
        {
            string archive=Path.Combine(path,"encrypted.7z");await Files.Run(store.GetSettings().SevenZip,["a","-t7z","-pfixture-secret-123","-mhe=on",archive,Path.GetFullPath("artifacts/fixtures/ten-videos")+Path.DirectorySeparatorChar+"*"]);
            var importer=new Importer(store);var first=await importer.Import(archive);var catalog=new Catalog(store);catalog.EditWork(first.WorkId,"手動名は保持","unknown","説明",confirmKind:false);var next=await importer.Import(archive,"fixture-secret-123");var detail=catalog.Detail(first.WorkId);Check(next.WorkId==first.WorkId&&detail.Work.Title=="手動名は保持"&&detail.Work.Kind=="video"&&detail.Media.Length==10,"title lock is separate from kind; content confirmation fills same parent");await importer.Classify(first.WorkId,"game");await importer.Import(archive,"fixture-secret-123");Check(catalog.Detail(first.WorkId).Work.Kind=="game","explicit kind confirmation survives reacquisition");return new{first,next,detail};
        });
        Console.WriteLine("Evidence: "+Path.Combine(root,"results.json"));if(failures>0)throw new Exception(failures+" metadata tests failed.");
    }
    static void Check(bool value,string reason){if(!value)throw new InvalidDataException(reason);}
}
