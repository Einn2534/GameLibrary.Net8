using Library.Core;
using System.Text;
using System.Text.Json;

internal static class ArticleGatewaySuite
{
    const string Article="https://kimochi.info/%E3%83%96%E3%83%AC%E3%82%A4%E3%83%B3%E3%82%AF%E3%83%AA%E3%82%B9%E3%82%BF%E3%83%AB-braincrystal";
    public static async Task Run(string parent,bool completeDownload=false)
    {
        parent=Path.GetFullPath(parent);if(!parent.StartsWith(Path.GetFullPath("artifacts")+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Owned artifacts required.");
        string root=Path.Combine(parent,"run-"+DateTime.UtcNow.ToString("yyyyMMdd-HHmmss")+"-"+Store.Id()[..8]);Directory.CreateDirectory(root);
        var store=new Store(Path.Combine(root,"db"));var pipeline=new DownloadPipeline(store);var settings=store.GetSettings();settings.SevenZip=Environment.GetEnvironmentVariable("GAMELIBRARY_TEST_SEVENZIP")??@"C:\Users\einn\scoop\apps\7zip\current\7z.exe";store.SaveSettings(settings);
        if(completeDownload&&new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace<16L*1024*1024*1024)throw new IOException("The owned test drive needs 16 GiB free for this representative archive.");
        string batch=await pipeline.Create("https://kimochi.info/browse/",new(2010,1,1),DateOnly.FromDateTime(DateTime.UtcNow)),entry=Store.Id();
        using(var c=store.Open())Store.Exec(c,"INSERT INTO DownloadEntry(id,batchId,articleUrl,title,state,createdUtc,updatedUtc) VALUES($id,$batch,$url,'BrainCrystal public article','queued',$now,$now)",null,("$id",entry),("$batch",batch),("$url",Article),("$now",Store.Now()));
        var observations=new List<object>();
        async Task Record(bool final=false)
        {
            using var c=store.Open();var transfers=new Downloads(store).List();var files=new List<object>();
            foreach(var transfer in transfers)
            {
                bool exists=transfer.OutputPath!=null&&File.Exists(transfer.OutputPath);string? sha=exists?await Files.Hash(transfer.OutputPath!):null;
                bool correspondence=transfer.State!="complete"||exists&&sha==transfer.Sha256&&new FileInfo(transfer.OutputPath!).Length==transfer.ReceivedBytes;
                bool html=false;if(exists){using var stream=File.OpenRead(transfer.OutputPath!);byte[] head=new byte[512];int n=stream.Read(head);string text=Encoding.UTF8.GetString(head,0,n).TrimStart('\uFEFF',' ','\t','\r','\n');html=text.StartsWith("<!doctype html",StringComparison.OrdinalIgnoreCase)||text.StartsWith("<html",StringComparison.OrdinalIgnoreCase);}
                if(!correspondence||html)throw new InvalidDataException("Invalid receipt or HTML was published.");files.Add(new{transfer.Id,exists,sha,correspondence,html});
            }
            var stages=pipeline.Stages(entry);bool success=stages.Any(s=>s.Stage is 4 or 7&&s.State=="complete")&&transfers.Any(t=>t.State=="complete");
            await File.WriteAllTextAsync(Path.Combine(root,"results.json"),JsonSerializer.Serialize(new{scope="Actual anonymous BrainCrystal article and its public primary/mirror routing, stages 2 through 7 only. Article URL explicitly seeded from the previously inspected source; index collection/date selection 0/1 are not tested here. Explicit PC candidate selection. No browser credentials, human-check solving, asset execution or original-library writes. Diagnostic budgets/cancellation are not a natural-service-failure claim.",completeDownload,budgetBytes=completeDownload?4L*1024*1024*1024:64L*1024*1024,budgetSeconds=completeDownload?600:90,article=Article,batch,entry,coreSha256=await Files.Hash(typeof(Store).Assembly.Location),final,articleDownloadSucceeded=success,mandatoryArticleSuccess=final&&success,observations,entryRow=pipeline.GetEntry(entry),stages,links=pipeline.Links(entry),transfers,files,reservations=pipeline.Reservations(),integrity=Store.Scalar(c,"PRAGMA integrity_check"),foreignKeys=Store.Read(c,"PRAGMA foreign_key_check",r=>r.GetValue(0)),works=Store.Scalar(c,"SELECT COUNT(*) FROM Work"),sources=Store.Read(c,"SELECT id,url,fetchedUtc,length(raw) FROM SourceRecord",r=>new{id=r.GetString(0),url=r.GetString(1),fetchedUtc=r.GetString(2),rawCharacters=r.GetInt32(3)})},new JsonSerializerOptions{WriteIndented=true}));
        }
        for(int stage=2;stage<=7;stage++)
        {
            if(stage==3)
            {
                // Explicit diagnostic choice of the source-labelled PC group, never a first-link fallback.
                foreach(string channel in new[]{"primary","mirror"})
                {
                    var choices=pipeline.Links(entry).Where(l=>l.Channel==channel&&l.Platform=="pc").ToArray();
                    if(choices.Length!=1)throw new InvalidDataException("The actual article does not identify one PC candidate for "+channel+". Do not guess.");
                    await pipeline.SelectLink(entry,channel,choices[0].Url);observations.Add(new{manualSelection=channel,sourceLabel=choices[0].Label,url=choices[0].Url});
                }
            }
            using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(completeDownload?600:90));var progress=new DirectProgress(p=>{if(p.Transfer?.Received>=(completeDownload?4L*1024*1024*1024:64L*1024*1024))limit.Cancel();});string? error=null;
            try{await pipeline.Run(batch,stage,stage,progress:progress,ct:limit.Token);}catch(Exception e){error=e.ToString();}
            observations.Add(new{stage,atUtc=DateTimeOffset.UtcNow,callError=error});await Record();Console.WriteLine("Observed actual article stage "+stage+": "+pipeline.Stages(entry).SingleOrDefault(s=>s.Stage==stage)?.State);
        }
        if(completeDownload)
        {
            foreach(var transfer in new Downloads(store).List().Where(t=>t.State=="complete"))
            {
                await pipeline.Reserve(transfer.Id,true);var reservation=await pipeline.ProcessReservation(transfer.Id,"kimochi.info");
                var second=await new DownloadPipeline(new Store(store.Root)).ProcessReservation(transfer.Id,"kimochi.info");
                if(second.WorkId!=reservation.WorkId||second.ArtifactId!=reservation.ArtifactId)throw new InvalidDataException("Restart changed registered identity.");
                using var c=store.Open();var materializations=Store.Read(c,"SELECT root,manifest FROM Materialization WHERE artifactId=$id AND state='complete'",r=>new{root=r.GetString(0),proofs=JsonSerializer.Deserialize<FileProof[]>(r.GetString(1))!},null,("$id",reservation.ArtifactId));
                foreach(var materialization in materializations)await Files.Verify(materialization.root,materialization.proofs);
                observations.Add(new{registered=reservation,restarted=second,materializations,assetExecuted=false});
            }
        }
        await new Downloads(store).Recover();await Record(true);Console.WriteLine("Evidence: "+Path.Combine(root,"results.json"));
    }
    sealed class DirectProgress(Action<PipelineProgress> action):IProgress<PipelineProgress>{public void Report(PipelineProgress value)=>action(value);}
}
