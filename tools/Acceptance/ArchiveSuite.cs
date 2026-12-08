using Library.Core;
using System.Text.Json;
using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Text.RegularExpressions;

internal static class ArchiveSuite
{
    static void Guard(string root){if(!Path.GetFullPath(root).StartsWith(Path.GetFullPath("artifacts")+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Archive tests require isolated artifacts root.");}
    public static async Task Child(string root,string boundary)
    {
        Guard(root);var store=new Store(root);using var c=store.Open();string artifact=(string)Store.Scalar(c,"SELECT id FROM Artifact WHERE format='.rar'")!;var importer=new Importer(store){Boundary=b=>{if(b==boundary){Console.WriteLine("Forced RAR exit at "+b);Console.Out.Flush();Process.GetCurrentProcess().Kill();Thread.Sleep(Timeout.Infinite);}}};await importer.Expand(artifact);throw new Exception("RAR crash boundary was not reached.");
    }
    public static async Task Run(string parent)
    {
        string allowed=Path.GetFullPath("artifacts")+Path.DirectorySeparatorChar;parent=Path.GetFullPath(parent);if(!parent.StartsWith(allowed,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Archive tests require isolated artifacts root.");
        string root=Path.Combine(parent,"run-"+DateTime.UtcNow.ToString("yyyyMMdd-HHmmss")+"-"+Store.Id()[..8]);Directory.CreateDirectory(root);var results=new List<object>();int failures=0;
        async Task Test(string name,Func<Store,string,Task<object>> body)
        {
            string path=Path.Combine(root,name);Directory.CreateDirectory(path);var store=new Store(Path.Combine(path,"db"));var config=store.GetSettings();string vendor=File.ReadAllText("artifacts/vendor-latest.txt").Trim();config.SevenZip=Path.Combine(vendor,"7zip-26.03","7z.exe");store.SaveSettings(config);
            try{object evidence=await body(store,path);using var c=store.Open();Check((string?)Store.Scalar(c,"PRAGMA integrity_check")=="ok"&&Store.Read(c,"PRAGMA foreign_key_check",r=>r.GetValue(0)).Count==0,"DB integrity/FK");results.Add(new{name,passed=true,evidence});Console.WriteLine("PASS "+name);}catch(Exception e){failures++;results.Add(new{name,passed=false,error=e.ToString()});Console.WriteLine("FAIL "+name+": "+e.Message);}
            await File.WriteAllTextAsync(Path.Combine(root,"results.json"),JsonSerializer.Serialize(results,new JsonSerializerOptions{WriteIndented=true}));
        }
        async Task<string> Archive(Store store,string path,string format,bool hidden)
        {
            string input=Path.Combine(path,"input");Directory.CreateDirectory(input);foreach(string file in Directory.EnumerateFiles(Path.GetFullPath("artifacts/fixtures/ten-videos"))){File.Copy(file,Path.Combine(input,Path.GetFileName(file)));}
            string archive=Path.Combine(path,"encrypted"+format);var arguments=new List<string>{"a",format==".zip"?"-tzip":"-t7z","-pfixture-secret-123"};if(hidden)arguments.Add("-mhe=on");arguments.Add(archive);arguments.Add(input+Path.DirectorySeparatorChar+"*");await Files.Run(store.GetSettings().SevenZip,arguments);return archive;
        }
        string RarInput(string path){string archive=Path.Combine(path,"ten-videos.rar");File.Copy(Path.GetFullPath("artifacts/fixtures/ten-videos.rar"),archive);return archive;}
        foreach (var (kind, videos, executables) in new[] { ("unknown", 0, 0), ("video", 2, 0), ("game", 0, 2), ("mixed", 2, 2) })
        {
            await Test("folder-preview-and-import-" + kind, async (store, path) =>
            {
                string folder = Path.Combine(path, "input");
                Directory.CreateDirectory(folder);
                await File.WriteAllTextAsync(Path.Combine(folder, "readme.txt"), "attachment");
                for (int i = 0; i < videos; i++)
                    await File.WriteAllTextAsync(Path.Combine(folder, $"clip{i}.MP4"), "fixture clip " + i);
                for (int i = 0; i < executables; i++)
                    await File.WriteAllTextAsync(Path.Combine(folder, $"game{i}.EXE"), "inert fixture " + i);

                var preview = await new ImportPreview(store).Folder(folder);
                Check(preview.ProposedKind == kind && preview.VideoCount == videos &&
                      preview.ExecutableCount == executables && preview.AttachmentCount == 1 &&
                      preview.FileCount == 1 + videos + executables, "folder preview kind and counts");
                var imported = await new Importer(store).Import(folder);
                var detail = new Catalog(store).Detail(imported.WorkId);
                Check(imported.Kind == kind && detail.Work.Kind == kind, "registered kind matches preview");
                Check(detail.Media.Length == (kind == "video" ? videos : 0) &&
                      detail.Installations.Length == (executables > 0 ? 1 : 0), "registered media and installation counts");
                return new { preview, imported, mediaCount = detail.Media.Length, installationCount = detail.Installations.Length };
            });
        }
        await Test("zip-directory-suffixes-keep-original-kind", async (store, path) =>
        {
            string zip = Path.Combine(path, "directories.zip");
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
            {
                archive.CreateEntry("runner.exe/").ExternalAttributes = (int)FileAttributes.Directory;
                archive.CreateEntry("clips.mp4/").ExternalAttributes = (int)FileAttributes.Directory;
            }
            var imported = await new Importer(store).Import(zip);
            var detail = new Catalog(store).Detail(imported.WorkId);
            Check(detail.Work.Kind == "game" && detail.Releases.Length == 1 && detail.Media.Length == 0,
                  "executable-named directory indicates a game and video-named directory contributes no video");
            return new { imported, detail.Releases };
        });
        await Test("V02-real-RAR-ten-children-repeat-repair-restart",async(store,path)=>
        {
            string archive=RarInput(path);var importer=new Importer(store);var first=await importer.Import(archive);var catalog=new Catalog(store);var before=catalog.Detail(first.WorkId);Check(first.Kind=="video"&&before.Media.Length==10&&catalog.Search(new()).Total==1,"actual RAR registers one stored video collection and ten children");var ids=before.Media.Select(m=>m.Id).Order().ToArray();string tagged=before.Media[0].Id;catalog.SetTag("media",[tagged],"RAR固定タグ","add");
            string? expanded=null;for(int i=0;i<3;i++){var repeated=await importer.Import(archive);expanded=await importer.Expand(first.ArtifactId);Check(repeated.WorkId==first.WorkId&&repeated.ArtifactId==first.ArtifactId&&catalog.Detail(first.WorkId).Media.Select(m=>m.Id).Order().SequenceEqual(ids),"real RAR repeat preserves parent/artifact/all child IDs");}
            var proofs=await Files.Inventory(Path.GetFullPath("artifacts/fixtures/ten-videos"));await Files.Verify(expanded!,proofs);string playable=await importer.MediaPath(tagged);Check(Path.GetFileName(playable)=="01.mp4","same tagged RAR child resolves actual expanded video");File.Delete(playable);await importer.Expand(first.ArtifactId);await Files.Verify(expanded!,proofs);
            var restarted=new Catalog(new Store(store.Root)).Detail(first.WorkId);Check(restarted.Media.Select(m=>m.Id).Order().SequenceEqual(ids)&&restarted.Media.Single(m=>m.Id==tagged).Tags.Contains("RAR固定タグ")&&catalog.Search(new()).Total==1,"missing expanded clip repair and restart preserve same tagged IDs");Check(await Files.Hash(archive)==await Files.Hash(Path.GetFullPath("artifacts/fixtures/ten-videos.rar")),"RAR input retained byte-for-byte");return new{archive,sha256=await Files.Hash(archive),ids,tagged,expanded,playable,proofs,restarted};
        });
        await Test("corrupt-RAR-does-not-complete-or-overwrite-valid-collection",async(store,path)=>
        {
            var importer=new Importer(store);var valid=await importer.Import(RarInput(path));string validRoot=await importer.Expand(valid.ArtifactId);var before=await Files.Inventory(validRoot);byte[] bytes=await File.ReadAllBytesAsync(Path.GetFullPath("artifacts/fixtures/ten-videos.rar"));bytes[2000]^=0xff;string broken=Path.Combine(path,"corrupt.rar");await File.WriteAllBytesAsync(broken,bytes);string hash=await Files.Hash(broken);var bad=await importer.Import(broken);Check(bad.ArtifactId!=valid.ArtifactId&&bad.WorkId!=valid.WorkId,"same displayed name cannot substitute corrupted payload for a valid artifact");await Expect(()=>importer.Expand(bad.ArtifactId));using(var c=store.Open())Check(Store.Scalar(c,"SELECT state FROM Materialization WHERE artifactId=$a",null,("$a",bad.ArtifactId)) as string!="complete","corrupt data never gets a complete materialization");await Files.Verify(validRoot,before);Check(await Files.Hash(broken)==hash,"corrupt supplied original remains intact for review");return new{valid,bad,broken,hash,before,jobs=new Catalog(store).Jobs()};
        });
        foreach(string fixture in new[]{"rar5-solid.rar","rar5-psw.rar","rar5-hpsw.rar"})await Test("real-public-"+fixture,async(store,path)=>
        {
            string source=File.ReadAllText("artifacts/rar-fixtures-latest.txt").Trim(),archive=Path.Combine(path,fixture);File.Copy(Path.Combine(source,fixture),archive);string hash=await Files.Hash(archive);bool encrypted=fixture.Contains("psw"),hidden=fixture.Contains("hpsw");var importer=new Importer(store);var first=await importer.Import(archive);var initial=new Catalog(store).Detail(first.WorkId);Check(initial.Work.Kind=="unknown"&&initial.Installations.Length==0&&initial.Media.Length==0,"text-only public RAR is unclassified, never a game or video");if(hidden)Check(initial.Artifacts.Single().InspectionState=="unverified","encrypted RAR headers remain unverified without password");
            if(encrypted){await Expect(()=>importer.Expand(first.ArtifactId,"incorrect-fixture-password"));var known=await importer.Import(archive,"password");Check(known.WorkId==first.WorkId&&known.ArtifactId==first.ArtifactId,"RAR correct password retains same parent/artifact");}
            string output=await importer.Expand(first.ArtifactId,encrypted?"password":"");var expected=Regex.Matches(await File.ReadAllTextAsync(Path.Combine(source,fixture+".exp")),@"name=(?<name>[^\r\n]+)[\s\S]*?dec=(?<bytes>\d+)[\s\S]*?crc=0x(?<crc>[0-9a-f]+)").Select(m=>new{Name=m.Groups["name"].Value,Bytes=long.Parse(m.Groups["bytes"].Value),HeaderCrc=Convert.ToUInt32(m.Groups["crc"].Value,16)}).ToArray();byte[] plain=System.Text.Encoding.ASCII.GetBytes(string.Concat(Enumerable.Range(0,512).Select(n=>n.ToString("D3")+"\n")));Check(Crc32(plain)==0xc5b7e6a2&&expected.Length==2,"independent plaintext pattern agrees with public solid-RAR expected CRC");foreach(var item in expected){byte[] data=await File.ReadAllBytesAsync(Path.Combine(output,item.Name));Check(data.LongLength==item.Bytes&&data.SequenceEqual(plain),"actual decoded RAR payload agrees with full independently constructed public test pattern");if(fixture!="rar5-psw.rar")Check(Crc32(data)==item.HeaderCrc,"untweaked header CRC agrees with decoded data");}Check(await Files.Hash(archive)==hash,"public compressed/encrypted RAR original retained");return new{source,fixture,hash,output,expected,expectedPlaintext="ASCII 000 through 511, each followed by LF; 2048 bytes; CRC32 C5B7E6A2",tweakedChecksum=fixture=="rar5-psw.rar",files=await Files.Inventory(output),initial,after=new Catalog(store).Detail(first.WorkId),provenance=JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(source,"provenance.json"))).RootElement.Clone()};
        });
        foreach(string boundary in new[]{"extracting","verified","published"})await Test("actual-RAR-kill-"+boundary,async(store,path)=>
        {
            var importer=new Importer(store);var first=await importer.Import(RarInput(path));var before=new Catalog(store).Detail(first.WorkId);var ids=before.Media.Select(m=>m.Id).Order().ToArray();new Catalog(store).SetTag("media",[before.Media[0].Id],"RAR中断保持","add");var child=await KillChild(store.Root,boundary);var restarted=new Store(store.Root);var recovery=new Importer(restarted);await recovery.Recover();string output=await recovery.Expand(first.ArtifactId);await Files.Verify(output,await Files.Inventory(Path.GetFullPath("artifacts/fixtures/ten-videos")));var after=new Catalog(restarted).Detail(first.WorkId);Check(after.Media.Select(m=>m.Id).Order().SequenceEqual(ids)&&after.Media.Single(m=>m.Id==before.Media[0].Id).Tags.Contains("RAR中断保持"),"actual RAR extraction kill/recovery retains same identities and tag");return new{boundary,child,first,ids,output,after,jobs=new Catalog(restarted).Jobs()};
        });
        foreach(string fixture in new[]{"rar5-evil-symlink-traversal.rar","rar5-hlink.rar","rar5-symlink-win.rar"})await Test("reject-real-RAR-link-"+fixture,async(store,path)=>
        {
            string source=File.ReadAllText("artifacts/rar-fixtures-latest.txt").Trim(),archive=Path.Combine(path,fixture);File.Copy(Path.Combine(source,fixture),archive);string hash=await Files.Hash(archive);await Expect(()=>new Importer(store).Import(archive));using var c=store.Open();Check(Convert.ToInt32(Store.Scalar(c,"SELECT COUNT(*) FROM Work"))==0&&Convert.ToInt32(Store.Scalar(c,"SELECT COUNT(*) FROM Materialization"))==0&&hash==await Files.Hash(archive),"actual nonempty RAR link metadata is rejected before registration/extraction with original retained");return new{fixture,source,hash,jobs=new Catalog(store).Jobs()};
        });
        await Test("encrypted-headers-unknown-to-same-parent-ten-children",async(store,path)=>
        {
            string archive=await Archive(store,path,".7z",true);var importer=new Importer(store);var first=await importer.Import(archive);var before=new Catalog(store).Detail(first.WorkId);Check(before.Work.Kind=="unknown"&&before.Work.State=="unverified"&&before.Media.Length==0&&before.Artifacts.Single().InspectionState=="unverified","unreadable headers remain unclassified and unverified before any presence refresh with fixed IDs");new Catalog(store).SetTag("work",[first.WorkId],"未確認から保持","add");
            var wrong=await importer.Import(archive,"incorrect-fixture-password");Check(wrong.WorkId==first.WorkId&&wrong.ArtifactId==first.ArtifactId,"wrong password does not create another parent");var next=await importer.Import(archive,"fixture-secret-123");Check(next.WorkId==first.WorkId&&next.ArtifactId==first.ArtifactId&&next.Kind=="video"&&next.MediaCount==10,"correct password fills same artifact's ten children");
            var ids=new Catalog(store).Detail(first.WorkId).Media.Select(m=>m.Id).Order().ToArray();await importer.Expand(first.ArtifactId,"fixture-secret-123");for(int i=0;i<3;i++){await importer.Import(archive,"fixture-secret-123");await importer.Expand(first.ArtifactId,"fixture-secret-123");}
            var after=new Catalog(store).Detail(first.WorkId);Check(after.Media.Select(m=>m.Id).Order().SequenceEqual(ids)&&after.Work.Tags.Contains("未確認から保持"),"password retry/reimport preserves IDs and manual tag");Check(after.Releases.Length==0&&after.Installations.Length==0,"unknown headers never manufacture a game release or installation for a video collection");await importer.Import(archive);Check(new Catalog(store).Detail(first.WorkId).Artifacts.Single().InspectionState=="known","later failed inspection preserves prior known members");return new{before,after,archive,hash=await Files.Hash(archive),jobs=new Catalog(store).Jobs()};
        });
        await Test("encrypted-zip-extract-failure-retry-original-retained",async(store,path)=>
        {
            string archive=await Archive(store,path,".zip",false);string original=await Files.Hash(archive);var importer=new Importer(store);var imported=await importer.Import(archive);var before=new Catalog(store).Detail(imported.WorkId);Check(before.Media.Length==10,"unencrypted headers list all children without extraction password");await Expect(()=>importer.Expand(imported.ArtifactId,"incorrect-fixture-password"));Check(original==await Files.Hash(archive),"password failure preserves original archive");await importer.Expand(imported.ArtifactId,"fixture-secret-123");var after=new Catalog(store).Detail(imported.WorkId);Check(before.Media.Select(m=>m.Id).Order().SequenceEqual(after.Media.Select(m=>m.Id).Order()),"password retry reuses fixed child IDs");return new{original,before,after,jobs=new Catalog(store).Jobs()};
        });
        await Test("manual-classification-survives-encrypted-inspection",async(store,path)=>
        {
            string archive=await Archive(store,path,".7z",true);var importer=new Importer(store);var first=await importer.Import(archive);await importer.Classify(first.WorkId,"game");await importer.Import(archive,"fixture-secret-123");var detail=new Catalog(store).Detail(first.WorkId);Check(detail.Work.Kind=="game"&&detail.Media.Length==0,"known headers do not override hand-confirmed game component classification");return new{detail};
        });
        await Test("locked-archive-uses-verified-alternate-location",async(store,path)=>
        {
            string source=Path.GetFullPath("artifacts/fixtures/ten-videos.zip"),a=Path.Combine(path,"a.zip"),b=Path.Combine(path,"b.zip");File.Copy(source,a);File.Copy(source,b);var importer=new Importer(store);var first=await importer.Import(a);await importer.Import(b);using(var locked=new FileStream(b,FileMode.Open,FileAccess.ReadWrite,FileShare.None))await importer.Expand(first.ArtifactId);var detail=new Catalog(store).Detail(first.WorkId);Check(detail.Media.Length==10&&detail.Media.All(m=>m.Path!=null&&File.Exists(m.Path)),"unreadable newest copy falls back to exact same verified artifact");return new{detail};
        });
        await Test("unknown-folder-manual-game-keeps-save-continuity",async(store,path)=>
        {
            string input=Path.Combine(path,"script-game"),save=Path.Combine(input,"save");Directory.CreateDirectory(save);await File.WriteAllTextAsync(Path.Combine(input,"game-script.dat"),"nonexecuted game component");await File.WriteAllTextAsync(Path.Combine(save,"slot.sav"),"first save");var importer=new Importer(store);var first=await importer.Import(input);Check(first.Kind=="unknown"&&new Catalog(store).Detail(first.WorkId).Installations.Length==0,"no-executable folder remains unclassified until user decision");await importer.Classify(first.WorkId,"game");var installation=new Catalog(store).Detail(first.WorkId).Installations.Single();await new Saves(store).Configure(installation.Id,["save"],true,"manual fixture confirms selected save path");new Catalog(store).SetTag("work",[first.WorkId],"手動ゲーム","add");await File.WriteAllTextAsync(Path.Combine(save,"slot.sav"),"next save");var next=await importer.Import(input);var detail=new Catalog(store).Detail(first.WorkId);Check(next.WorkId==first.WorkId&&detail.Installations.Single().Id==installation.Id&&detail.Work.Tags.Contains("手動ゲーム"),"manual game classification binds installation/save profile for later mutable rescan");return new{detail};
        });
        Console.WriteLine("Evidence: "+Path.Combine(root,"results.json"));if(failures>0)throw new Exception(failures+" archive tests failed.");
    }
    static void Check(bool value,string reason){if(!value)throw new Exception(reason);}
    static uint Crc32(byte[] data){uint crc=uint.MaxValue;foreach(byte value in data){crc^=value;for(int bit=0;bit<8;bit++)crc=(crc>>1)^((crc&1)!=0?0xedb88320u:0);}return ~crc;}
    static async Task<object> KillChild(string root,string boundary)
    {
        var psi=new ProcessStartInfo(Environment.ProcessPath!){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};if(string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath),"dotnet",StringComparison.OrdinalIgnoreCase))psi.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);foreach(string value in new[]{"archive-crash-child",root,boundary})psi.ArgumentList.Add(value);using var process=Process.Start(psi)!;var output=process.StandardOutput.ReadToEndAsync();var error=process.StandardError.ReadToEndAsync();await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(45));Check(process.ExitCode!=0&&(await output).Contains("Forced RAR exit at "+boundary),"actual RAR process reached requested crash boundary");return new{process.ExitCode,output=await output,error=await error};
    }
    static async Task Expect(Func<Task> action){try{await action();}catch{return;}throw new Exception("Expected protective rejection");}
}
