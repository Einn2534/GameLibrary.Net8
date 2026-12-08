using Library.Core;
using System.Reflection;

internal static class DownloadStagingSuite
{
    public static async Task Run(string parent)
    {
        parent=Path.GetFullPath(parent);
        if(!parent.StartsWith(Path.GetFullPath("artifacts")+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Owned test root required.");
        string root=Path.Combine(parent,Store.Id());
        string locked=Path.Combine(root,"rename-lock");Directory.CreateDirectory(locked);
        string source=Path.Combine(locked,"part"),target=Path.Combine(locked,"complete");await File.WriteAllTextAsync(source,"verified bytes");
        var move=typeof(Store).Assembly.GetType("Library.Core.WindowsFileRename")!.GetMethod("Move",BindingFlags.Static|BindingFlags.NonPublic)!;
        move.Invoke(null,[source,target,(Action)(()=>
        {
            bool blocked=false;try{Directory.Move(locked,locked+"-moved");}catch(IOException){blocked=true;}
            Check(blocked,"rename handle prevents parent replacement");
            blocked=false;try{File.WriteAllText(source,"changed");}catch(IOException){blocked=true;}
            Check(blocked,"rename handle prevents concurrent content change");
        })]);
        Check(await File.ReadAllTextAsync(target)=="verified bytes","handle rename preserves bytes");
        await File.WriteAllTextAsync(source,"second file");bool overwriteBlocked=false;
        try{move.Invoke(null,[source,target,(Action)(()=>{})]);}catch(TargetInvocationException e)when(e.InnerException is System.ComponentModel.Win32Exception){overwriteBlocked=true;}
        Check(overwriteBlocked&&await File.ReadAllTextAsync(target)=="verified bytes"&&File.Exists(source),"existing destination never overwritten");
        Console.WriteLine("PASS rename-lock-and-no-overwrite");
        foreach(string mode in new[]{"rename","restart-after-rename","tamper-after-rename","legacy","settings-change","foreign-stage"})
        {
            var store=new Store(Path.Combine(root,mode,"db"));var settings=store.GetSettings();
            settings.ArchiveRoot=Path.Combine(root,mode,"destination");store.SaveSettings(settings);
            var service=new Downloads(store);string id=await service.Create("https://example.com/fixture.bin");
            string stage=(string)typeof(Downloads).GetMethod("Stage",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(service,[id])!;
            Check(stage.StartsWith(settings.ArchiveRoot+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase),"stage uses captured archive destination");
            Check(!stage.StartsWith(store.Root+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase),"no staging in management root");
            if(mode=="legacy")stage=Path.Combine(store.Root,"downloads",id,Store.Id()+".part");
            if(mode=="foreign-stage")stage=Path.Combine(root,"unowned",Store.Id()+".part");
            Directory.CreateDirectory(Path.GetDirectoryName(stage)!);await File.WriteAllBytesAsync(stage,new byte[]{1,2,3,4,5});string hash=await Files.Hash(stage);
            using(var c=store.Open())Store.Exec(c,"UPDATE DownloadTransfer SET fileName='fixture.bin',state='interrupted',phase='body-verified',stagePath=$path,receivedBytes=5,totalBytes=5,prefixHash=$hash,sha256=$hash WHERE id=$id",null,("$path",stage),("$hash",hash),("$id",id));
            if(mode=="settings-change"){settings.ArchiveRoot=Path.Combine(root,mode,"new-destination");store.SaveSettings(settings);}
            using var stop=new CancellationTokenSource();
            service.Boundary=b=>{if(b!="output-published")return;if(mode=="restart-after-rename")stop.Cancel();if(mode=="tamper-after-rename")File.AppendAllText(service.Get(id).OutputPath!,"changed");};
            bool rejected=false;
            try{await service.Receive(id,ct:stop.Token);}catch(OperationCanceledException)when(mode=="restart-after-rename"){rejected=true;}catch(InvalidDataException)when(mode is "tamper-after-rename" or "foreign-stage"){rejected=true;}
            if(mode=="restart-after-rename")
            {
                Check(rejected&&!File.Exists(stage),"interruption occurs after rename");
                var recovered=new Downloads(new Store(store.Root));await recovered.Recover();await recovered.Receive(id);
            }
            var row=service.Get(id);
            if(mode is "tamper-after-rename" or "foreign-stage")Check(rejected&&row.State=="needs-review","invalid content/path never accepted");
            else
            {
                Check(row.State=="complete"&&await Files.Hash(row.OutputPath!)==hash,"verified output and completed receipt");
                Check(File.Exists(stage)==(mode=="legacy"),"new staging leaves no duplicate; legacy retained");
                await service.Receive(id);Check(service.Get(id).State=="complete","completed receipt reusable without stage");
            }
            Console.WriteLine("PASS "+mode);
        }
    }
    static void Check(bool value,string message){if(!value)throw new InvalidDataException(message);}
}
