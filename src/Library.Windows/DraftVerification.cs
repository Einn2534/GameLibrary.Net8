using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using Library.Core;

namespace Library.Windows;
public sealed partial class MainWindow
{
    async Task<bool> VerifyDrafts()
    {
        var results=new List<object>();
        try
        {
            string allowed=Path.GetFullPath("artifacts")+Path.DirectorySeparatorChar;
            if(!store.Root.StartsWith(allowed,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Draft verification requires an isolated workspace artifacts root.");
            using var c=store.Open();if(Convert.ToInt32(Store.Scalar(c,"SELECT COUNT(*) FROM Work"))!=0)throw new InvalidOperationException("Draft verification requires an empty DB.");
            Task? completedRecovery=startupRecovery;var pendingRecovery=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);bool mutationStarted=false;startupRecovery=pendingRecovery.Task;
            bool accepted=await Run(()=>{mutationStarted=true;return Task.CompletedTask;});if(accepted||mutationStarted||operation!=null)throw new InvalidDataException("Mutation began before startup recovery completed.");pendingRecovery.SetResult();startupRecovery=completedRecovery;
            results.Add(new{scenario="startup-recovery-precedes-new-mutation",passed=true,scope="Actual WPF action guard with controlled pending recovery Task; no claim of service crash recovery"});
            startupRecoveryError=new IOException("isolated controlled recovery failure");accepted=await Run(()=>{mutationStarted=true;return Task.CompletedTask;});if(accepted||mutationStarted)throw new InvalidDataException("Mutation began after failed startup recovery.");startupRecoveryError=null;
            results.Add(new{scenario="startup-recovery-failure-blocks-mutation",passed=true,scope="Actual WPF action guard with injected failure state"});
            string a=Store.Id(),b=Store.Id();
            foreach(var(id,title) in new[]{(a,"入力保持試験 A"),(b,"入力保持試験 B")})Store.Exec(c,"INSERT INTO Work(id,title,kind,createdUtc,updatedUtc) VALUES($id,$title,'video',$now,$now)",null,("$id",id),("$title",title),("$now",Store.Now()));
            foreach(string scenario in new[]{"switch-work","new-draft-same-work","navigate-away-and-back"})
            {
                await Open(a);tagName.Text="保存済み-"+scenario;string saved=tagName.Text;
                using(var block=c.BeginTransaction())
                {
                    var pending=SaveTag("add");await Task.Delay(150);
                    if(operation==null)throw new InvalidDataException("The real SQLite write did not remain pending.");
                    if(scenario=="switch-work")await Open(b);
                    if(scenario=="navigate-away-and-back"){Navigate("settings");Navigate("library");}
                    tagName.Text="保存中に入力した新しい文案-"+scenario;string draft=tagName.Text;
                    block.Commit();await pending;await Dispatcher.InvokeAsync(()=>{},DispatcherPriority.ContextIdle);
                    string expected=scenario=="switch-work"?b:a;
                    if(selected?.Work.Id!=expected||tagName.Text!=draft||!catalog.Detail(a).Work.Tags.Contains(saved)||catalog.Detail(b).Work.Tags.Contains(saved))throw new InvalidDataException("Pending save replaced the current selection/draft or wrote to another target.");
                    results.Add(new{scenario,passed=true,savedWork=a,currentWork=selected.Work.Id,savedTag=saved,draft=tagName.Text,realSQLiteWriteBlocked=true});
                }
            }
            await Open(a);tagName.Text="再表示中入力の前の保存";
            var readReached=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var continueRead=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            detailRefreshBarrier=()=>{readReached.TrySetResult();return continueRead.Task;};
            var duringRead=SaveTag("add");await readReached.Task.WaitAsync(TimeSpan.FromSeconds(10));
            tagName.Text="詳細再読込中の新しい文案";continueRead.TrySetResult();await duringRead;detailRefreshBarrier=null;
            if(tagName.Text!="詳細再読込中の新しい文案"||!catalog.Detail(a).Work.Tags.Contains("再表示中入力の前の保存"))throw new InvalidDataException("Detail reload replaced a draft entered during its real DB read boundary.");
            results.Add(new{scenario="new-draft-during-detail-reload",passed=true,scope="Instrumented pause before real DB read; actual async UI rendering guard"});
            await Open(a);tagName.Text="通常保存";await SaveTag("add");
            if(tagName.Text.Length!=0||!catalog.Detail(a).Work.Tags.Contains("通常保存"))throw new InvalidDataException("Normal save must clear only its unchanged submitted draft.");
            results.Add(new{scenario="normal-save-clears-submitted-draft",passed=true});
            tagName.Text="";await SaveTag("add");if(!status.Text.StartsWith(UiText.T("失敗："))||tagName.Text!="")throw new InvalidDataException("Invalid tag must remain failed.");
            results.Add(new{scenario="invalid-tag-not-reported-saved",passed=true});
            PauseAutomaticMedia();string folder=Path.Combine(store.Root,"preview-fixture"),nested=Path.Combine(folder,"nested");Directory.CreateDirectory(nested);File.Copy(Path.GetFullPath("artifacts/fixtures/ten-videos/01.mp4"),Path.Combine(nested,"one.mp4"));await File.WriteAllTextAsync(Path.Combine(folder,"one.srt"),"copied subtitle fixture");
            Navigate("import");importPath.Text=folder;await RegisterInput();
            if(screen!="import"||folderPreview?.VideoCount!=1||folderPreview.ProposedKind!="video"||catalog.Search(new()).Total!=2)throw new InvalidDataException("Folder register did not first show a read-only one-parent proposal.");
            results.Add(new{scenario="folder-register-first-displays-preview",passed=true,scope="Actual WPF handlers and read-only filesystem proposal"});
            File.Copy(Path.GetFullPath("artifacts/fixtures/ten-videos/02.mp4"),Path.Combine(folder,"two.mp4"));await RegisterInput(requireFolderPreview:true);
            if(screen!="import"||catalog.Search(new()).Total!=2||!status.Text.StartsWith(UiText.T("失敗：")))throw new InvalidDataException("Changed folder was imported from stale preview.");
            results.Add(new{scenario="stale-folder-preview-does-not-register",passed=true});
            await PreviewFolder();await RegisterInput(requireFolderPreview:true);if(screen!="library"||selected?.Media.Length!=2||selected.Work.Kind!="video")throw new InvalidDataException("Confirmed refreshed folder preview failed to register one collection.");string collection=selected.Work.Id;
            results.Add(new{scenario="confirmed-folder-preview-registers-one-parent",passed=true,work=collection,media=selected.Media.Select(m=>m.Id).ToArray()});
            search.Text="nested";await Refresh();await Open(collection);
            if(works.Items.Count!=1||((WorkRow)works.Items[0]).MatchCount!=1||media.Items.Count!=1||media.SelectedItem is not MediaRow clip||!clip.RelativePath.StartsWith("nested/")||(tagTarget.SelectedItem as Target)?.Id!=clip.Id)throw new InvalidDataException("Search result did not open the exact matching child and tag target.");
            tagName.Text="一致した動画だけ";await SaveTag("add");if(catalog.Detail(collection).Media.Count(m=>m.Tags.Contains("一致した動画だけ"))!=1||media.Items.Count!=1)throw new InvalidDataException("Matching child tag was lost or applied to the whole collection.");
            results.Add(new{scenario="parent-match-opens-exact-child-and-retains-tag",passed=true,work=collection,media=clip.Id});
            tagName.Text="動画,一個のタグ";await SaveTag("add");tagTarget.SelectedIndex=0;tagName.Text="作品,一個のタグ";await SaveTag("add");search.Text="";workPositiveTags!.Add("作品,一個のタグ");await Refresh();
            if(Convert.ToInt32(count.Tag)!=1||workPositiveTags.Names.Length!=1||workPositiveTags.Names[0]!="作品,一個のタグ")throw new InvalidDataException("Tag candidate/chip split a literal comma-containing tag.");
            workNegativeTags!.Add("作品,一個のタグ");await Refresh();if(Convert.ToInt32(count.Tag)!=0)throw new InvalidDataException("Excluded tag chip did not filter exact literal name.");workPositiveTags.Clear();workNegativeTags.Clear();
            results.Add(new{scenario="work-tag-chips-select-exact-name-and-exclude",passed=true});
            Navigate("media");mediaPositiveTags!.Add("動画,一個のタグ");await RefreshMedia();if(Convert.ToInt32(mediaCount.Tag)!=1||allMedia.Items.Count!=1||((MediaBrowseRow)allMedia.Items[0]).Id!=clip.Id)throw new InvalidDataException("Media tag chip selected different or multiple targets.");mediaNegativeTags!.Add("動画,一個のタグ");await RefreshMedia();if(Convert.ToInt32(mediaCount.Tag)!=0)throw new InvalidDataException("Media negative tag chip failed.");mediaPositiveTags.Clear();mediaNegativeTags.Clear();
            if(catalog.Detail(collection).Work.Tags.Contains("作品,一個のタグ")==false||catalog.Detail(collection).Media.Count(m=>m.Tags.Contains("動画,一個のタグ"))!=1)throw new InvalidDataException("Removing a filter chip changed saved tags.");
            results.Add(new{scenario="media-tag-chips-retain-single-tag-and-saved-overrides",passed=true,media=clip.Id});
            await VerifyDownloadSelection(results);
            await VerifyExpansionProgressDisplay(results);
            await VerifyConcurrentOperations(results);
            if(Store.Scalar(c,"PRAGMA integrity_check") as string!="ok"||Store.Read(c,"PRAGMA foreign_key_check",r=>r.GetValue(0)).Count!=0)throw new InvalidDataException("Controlled host DB integrity or foreign keys failed.");
            await File.WriteAllTextAsync(Path.Combine(store.Root,"native-draft-verification.json"),JsonSerializer.Serialize(new{scope="Actual WPF controls, async save handler, real SQLite lock/commit. Programmatic controlled host test; physical Japanese IME/focus remains separate.",results},new JsonSerializerOptions{WriteIndented=true}));return true;
        }
        catch(Exception e){Failure(e);await File.WriteAllTextAsync(Path.Combine(store.Root,"native-draft-verification-error.txt"),e.ToString());return false;}
    }
}
