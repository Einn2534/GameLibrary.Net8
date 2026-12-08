using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using Library.Core;

namespace Library.Windows;
public sealed partial class MainWindow
{
    static IEnumerable<DependencyObject> WorkflowTree(DependencyObject root)
    {
        yield return root;
        foreach(object child in LogicalTreeHelper.GetChildren(root))
            if(child is DependencyObject element)foreach(var descendant in WorkflowTree(element))yield return descendant;
    }
    static T WorkflowField<T>(DependencyObject root,string name) where T:DependencyObject =>
        WorkflowTree(root).OfType<T>().Single(element=>AutomationProperties.GetName(element)==UiText.T(name));
    async Task WorkflowWait(Func<bool> condition,string action)
    {
        var deadline=DateTime.UtcNow.AddSeconds(20);
        while(!condition()&&DateTime.UtcNow<deadline)await Task.Delay(20);
        if(!condition())throw new InvalidDataException("Actual WPF workflow did not complete: "+action+" / "+status.Text);
        await Dispatcher.InvokeAsync(()=>{},DispatcherPriority.ContextIdle);
    }
    async Task WorkflowClick(string label,Func<bool> complete,DependencyObject? root=null,bool expectFailure=false)
    {
        var button=WorkflowTree(root??(workPopup.Visibility==Visibility.Visible?detail:content)).OfType<Button>().Single(b=>b.Content as string==UiText.T(label));
        button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        await WorkflowWait(()=>operation==null&&downloadCancellation==null&&launchCancellation==null&&complete()&&(screen!="library"||workPopup.Visibility==Visibility.Visible),label);
        if(!expectFailure&&status.Text.StartsWith(UiText.T("失敗：")))throw new InvalidDataException("Actual WPF action failed: "+label+" / "+status.Text);
    }
    async Task<bool> VerifyWorkflows()
    {
        var results=new List<object>();string report=Path.Combine(store.Root,"native-workflow-verification.json");
        async Task Record(string scenario,object evidence)
        {
            results.Add(new{scenario,passed=true,evidence});
            await File.WriteAllTextAsync(report,JsonSerializer.Serialize(new{passed=false,inProgress=true,results},new JsonSerializerOptions{WriteIndented=true}));
        }
        void Check(bool value,string message){if(!value)throw new InvalidDataException(message);}
        try
        {
            Check(store.Root.StartsWith(Path.GetFullPath("artifacts")+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase),"Workflow verification requires an isolated artifacts root.");
            using var connection=store.Open();Check(Convert.ToInt32(Store.Scalar(connection,"SELECT COUNT(*) FROM Work"))==0,"Workflow verification requires an empty DB.");
            PauseAutomaticMedia();
            Navigate("settings");string seven=Path.GetFullPath("artifacts/vendor/run-20261004-025344-baf9eeeb/7zip-26.03/7z.exe");
            WorkflowField<TextBox>(content,"7-Zip実行ファイル").Text=seven;
            WorkflowField<TextBox>(content,"ゲーム起動時の音量 (%)").Text="23";
            await WorkflowClick("設定を保存",()=>store.GetSettings().SevenZip==seven&&store.GetSettings().VolumePercent==23);
            Check(!store.GetSettings().AutoOrganize&&!store.GetSettings().AutoDeleteOld,"Unsafe automatic settings");
            await Record("settings-save-safe-defaults",new{seven,volume=23,scope="Actual settings button and SQLite save; no game/audio process started"});

            string input=Path.Combine(store.Root,"workflow-inputs"),clips=Path.Combine(input,"clips"),game=Path.Combine(input,"game");Check(!Directory.Exists(input)&&!File.Exists(input),"Workflow fixture area must be new; existing files are preserved.");Directory.CreateDirectory(Path.Combine(clips,"nested"));Directory.CreateDirectory(Path.Combine(game,"save"));
            File.Copy(Path.GetFullPath("artifacts/fixtures/ten-videos/01.mp4"),Path.Combine(clips,"nested/one.mp4"));File.Copy(Path.GetFullPath("artifacts/fixtures/ten-videos/02.mp4"),Path.Combine(clips,"two.mp4"));
            await File.WriteAllTextAsync(Path.Combine(clips,"nested/one.srt"),"owned workflow subtitle");
            await File.WriteAllTextAsync(Path.Combine(game,"game.exe"),"OWNED INERT FILE: never execute");await File.WriteAllTextAsync(Path.Combine(game,"save/slot.sav"),"owned initial save");
            string archive=Path.Combine(input,"collection.zip"),gameArchive=Path.Combine(input,"game.zip"),renamed=Path.Combine(input,"renamed-collection.zip");ZipFile.CreateFromDirectory(clips,archive);ZipFile.CreateFromDirectory(game,gameArchive);File.Copy(archive,renamed);
            var originalFiles=await Files.Inventory(input);string archiveHash=await Files.Hash(archive);
            Navigate("import");importPath.Text=archive;await WorkflowClick("登録する",()=>screen=="library"&&selected?.Media.Length==2);
            string work=selected!.Work.Id,artifact=selected.Artifacts.Single().Id,clip=selected.Media.Single(m=>m.RelativePath=="nested/one.mp4").Id;string[] mediaIds=selected.Media.Select(m=>m.Id).Order().ToArray();
            media.SelectedItem=media.Items.Cast<MediaRow>().Single(m=>m.Id==clip);tagName.Text="個別,保持";await WorkflowClick("タグを追加・保存",()=>catalog.Detail(work).Media.Single(m=>m.Id==clip).Tags.Contains("個別,保持"));
            WorkflowField<TextBox>(detail,"表示名").Text="手動改名・動画集";WorkflowField<TextBox>(detail,"説明").Text="owned offline description";
            await WorkflowClick("表示名・説明を保存",()=>catalog.Detail(work).Work.Title=="手動改名・動画集"&&selected?.Work.Title=="手動改名・動画集");
            WorkflowField<TextBox>(detail,"元記事のリンク").Text="https://example.org/owned-article";WorkflowField<TextBox>(detail,"公式ストアのリンク").Text="https://store.steampowered.com/app/620/";
            await WorkflowClick("リンクを手動保存",()=>new WorkMetadata(store).Get(work).ArticleUrl=="https://example.org/owned-article");
            Navigate("import");importPath.Text=renamed;await WorkflowClick("登録する",()=>screen=="library"&&selected?.Work.Id==work);
            Check(catalog.Detail(work).Media.Select(m=>m.Id).Order().SequenceEqual(mediaIds)&&catalog.Detail(work).Media.Single(m=>m.Id==clip).Tags.Contains("個別,保持")&&catalog.Detail(work).Work.Title=="手動改名・動画集","Reimport lost identity/manual data");
            Check(catalog.Detail(work).Artifacts.Single().Id==artifact&&new WorkMetadata(store).Get(work).ManualFields.Contains("articleUrl"),"Reimport lost artifact/manual links");
            await Record("archive-register-child-tag-manual-metadata-renamed-reimport",new{work,artifact,mediaIds,clip,archiveHash,scope="Real ZIP/7-Zip and actual WPF buttons; links stored only, no HTTP/player/file dialog"});

            tagTarget.SelectedIndex=0;tagName.Text="共有元";await WorkflowClick("タグを追加・保存",()=>catalog.Detail(work).Work.Tags.Contains("共有元"));
            tagName.Text="統合元";await WorkflowClick("タグを追加・保存",()=>catalog.Detail(work).Work.Tags.Contains("統合元"));
            media.SelectedItem=media.Items.Cast<MediaRow>().Single(m=>m.Id==clip);tagName.Text="統合元";await WorkflowClick("この対象で非表示",()=>new Tags(store).Origins("media",clip).Any(t=>t.Name=="統合元"&&t.Origin=="manual-exclude"));
            string sourceTag=catalog.TagDictionary().Single(t=>t.Name=="統合元").Id,targetTag=catalog.TagDictionary().Single(t=>t.Name=="共有元").Id;
            Navigate("tags");var dictionary=WorkflowField<ListView>(content,"編集するタグ");dictionary.SelectedItem=dictionary.Items.Cast<TagRow>().Single(t=>t.Id==targetTag);
            WorkflowField<TextBox>(content,"新しいタグ名").Text="共有・改名";await WorkflowClick("名称を保存",()=>catalog.TagDictionary().Any(t=>t.Id==targetTag&&t.Name=="共有・改名"));
            dictionary.SelectedItem=dictionary.Items.Cast<TagRow>().Single(t=>t.Id==targetTag);WorkflowField<TextBox>(content,"明示的な別名").Text="explicit shared alias";
            await WorkflowClick("別名を登録",()=>Store.Scalar(connection,"SELECT tagId FROM TagAlias WHERE normalized=$n",null,("$n",Catalog.NormalizeTag("explicit shared alias"))) as string==targetTag);
            dictionary.SelectedItem=dictionary.Items.Cast<TagRow>().Single(t=>t.Id==sourceTag);var destination=WorkflowField<ComboBox>(content,"統合先のタグ");destination.SelectedItem=destination.Items.Cast<TagRow>().Single(t=>t.Id==targetTag);
            await WorkflowClick("選択タグを統合先へまとめる",()=>Store.Scalar(connection,"SELECT mergedInto FROM Tag WHERE id=$id",null,("$id",sourceTag)) as string==targetTag);
            var tagged=catalog.Detail(work);Check(tagged.Work.Tags.Contains("共有・改名")&&!tagged.Media.Single(m=>m.Id==clip).Tags.Contains("共有・改名")&&tagged.Media.Single(m=>m.Id!=clip).Tags.Contains("共有・改名"),"Dictionary merge lost canonical exclusions/inheritance");
            Check(tagged.Media.Single(m=>m.Id==clip).Tags.Contains("個別,保持"),"Dictionary edits lost unrelated child tag");
            await Record("dictionary-rename-alias-merge-retains-ids-and-child-exclusion",new{sourceTag,targetTag,work,clip});

            Navigate("library");await Refresh();await Open(work);media.SelectedItem=media.Items.Cast<MediaRow>().Single(m=>m.Id==clip);WorkflowField<TextBox>(detail,"選択した動画の新しい動画集名").Text="owned split collection";
            await WorkflowClick("選択動画を別の動画集へ分割",()=>selected?.Work.Title=="owned split collection");string split=selected!.Work.Id;
            Check(selected.Media.Single().Id==clip&&selected.Media.Single().Tags.Contains("個別,保持")&&catalog.Detail(work).Media.Length==1,"Split changed media ID or wrong membership");
            await Record("split-video-retains-id-tag-source",new{work,split,clip});
            Navigate("review");ComboBox left=WorkflowField<ComboBox>(content,"まとめる元の作品"),right=WorkflowField<ComboBox>(content,"まとめる先の作品");
            await WorkflowWait(()=>left.Items.Cast<WorkRow>().Any(w=>w.Id==split)&&right.Items.Cast<WorkRow>().Any(w=>w.Id==work),"review choices");
            left.SelectedItem=left.Items.Cast<WorkRow>().Single(w=>w.Id==split);right.SelectedItem=right.Items.Cast<WorkRow>().Single(w=>w.Id==work);WorkflowField<TextBox>(content,"判断の根拠").Text="Owned split/merge proof; no file or save equivalence inferred";
            await WorkflowClick("左を右の作品へまとめる",()=>new Identity(store).Resolve(split)==work);
            await WorkflowWait(()=>WorkflowTree(content).OfType<ListBox>().Any(b=>b.Items.OfType<DecisionChoice>().Any(h=>h.Decision.Active&&h.Decision.LeftId==split)),"merge history");var history=WorkflowTree(content).OfType<ListBox>().Single(b=>b.Items.OfType<DecisionChoice>().Any());
            var merged=history.Items.Cast<DecisionChoice>().Single(h=>h.Decision.Active&&h.Decision.LeftId==split);history.SelectedItem=merged;
            await WorkflowClick("選択した判断を取り消す",()=>new Identity(store).Resolve(split)==split);
            Check(catalog.Detail(split).Media.Single().Id==clip&&catalog.Detail(work).Media.Length==1,"Undo lost original parent membership");
            await WorkflowWait(()=>left.Items.Cast<WorkRow>().Any(w=>w.Id==split),"undo choices");left.SelectedItem=left.Items.Cast<WorkRow>().Single(w=>w.Id==split);right.SelectedItem=right.Items.Cast<WorkRow>().Single(w=>w.Id==work);
            await WorkflowClick("別作品として確定",()=>new Identity(store).History().Any(h=>h.Active&&h.Decision=="different"&&h.LeftId==split));
            await WorkflowWait(()=>left.Items.Cast<WorkRow>().Any(w=>w.Id==split),"different choices");left.SelectedItem=left.Items.Cast<WorkRow>().Single(w=>w.Id==split);right.SelectedItem=right.Items.Cast<WorkRow>().Single(w=>w.Id==work);
            await WorkflowClick("左を右の作品へまとめる",()=>status.Text.StartsWith(UiText.T("失敗：")),expectFailure:true);Check(new Identity(store).Resolve(split)==split,"Explicit different decision was overwritten");
            await Record("review-merge-undo-and-different-priority",new{work,split,clip,mergeDecision=merged.Decision.Id,sourceFilesUntouched=true});

            Navigate("import");importPath.Text=gameArchive;await WorkflowClick("登録する",()=>screen=="library"&&selected?.Work.Kind=="game");string gameWork=selected!.Work.Id,gameArtifact=selected.Artifacts.Single().Id,release=selected.Releases.Single().Id;
            WorkflowField<TextBox>(detail,"版の元表記").Text="1.04";WorkflowField<TextBox>(detail,"プラットフォーム").Text="Windows";WorkflowField<TextBox>(detail,"言語").Text="ja";WorkflowField<TextBox>(detail,"エディション").Text="owned base";
            await WorkflowClick("版の情報を保存",()=>catalog.Detail(gameWork).Releases.Single().Version=="1.04");
            WorkflowField<TextBox>(detail,"この版を選ぶ根拠").Text="Owned inert archive selected for local workflow proof";
            await WorkflowClick("この版を検証配置して推奨版へ更新",()=>new ReleaseManagement(store).Preferred(gameWork)==release&&selected?.Installations.Length==1);
            var installation=selected!.Installations.Single();Check(installation.Managed&&File.Exists(Path.Combine(installation.Root,"game.exe"))&&catalog.Detail(gameWork).Releases.Single().Id==release,"Verified release update did not retain IDs");
            await Record("release-edit-verified-placement-preferred-retains-ids",new{gameWork,gameArtifact,release,installation.Id,installation.Root,scope="Owned inert exe file is never executed; this proves placement/UI only"});

            WorkflowField<TextBox>(detail,"セーブ対象（配置からの相対パス、1行1件）").Text="save";
            WorkflowTree(detail).OfType<CheckBox>().Single(c=>c.Content as string==UiText.T("この版・配置での同じセーブ対象への復元を確認した")).IsChecked=true;
            WorkflowField<TextBox>(detail,"対象・互換性の確認根拠").Text="Owned save relative path and identical inert payload";
            await WorkflowClick("セーブ対象を保存",()=>new Saves(store).Profiles(installation.Id).Length==1&&WorkflowTree(detail).OfType<Button>().Any(b=>b.Content as string==UiText.T("この配置のセーブを新しい世代へ保存")));
            var saves=new Saves(store);var profile=saves.Profiles(installation.Id).Single();await WorkflowClick("この配置のセーブを新しい世代へ保存",()=>saves.Generations(profile.Id).Length==1);
            var generation=saves.Generations(profile.Id).Single();await WorkflowWait(()=>WorkflowTree(detail).OfType<ComboBox>().Any(b=>b.Items.OfType<SaveGenerationRow>().Any(g=>g.Id==generation.Id)),"generation UI reload");await WorkflowClick("選択世代の実ファイルを検証",()=>status.Text==UiText.T("世代の全ファイルのサイズ・SHA-256が一致しました。"));
            string saveFile=Path.Combine(installation.Root,"save/slot.sav");await File.WriteAllTextAsync(saveFile,"owned second save");
            var generationChoice=WorkflowField<ComboBox>(detail,"セーブ世代（全配置から選択）");generationChoice.SelectedItem=generationChoice.Items.Cast<SaveGenerationRow>().Single(g=>g.Id==generation.Id);
            await WorkflowClick("この配置へ選択世代を復元（現セーブを先に保存）",()=>File.ReadAllText(saveFile)=="owned initial save"&&saves.Generations(profile.Id).Length==2);
            var preimage=saves.Generations(profile.Id).Single(g=>g.Id!=generation.Id);await saves.Verify(preimage.Id);Check(await File.ReadAllTextAsync(Path.Combine(preimage.Root,"save/slot.sav"))=="owned second save","UI restore lost the current save preimage");
            await Record("save-profile-generation-verify-restore-retains-preimage",new{profile.Id,generation=generation.Id,preimage=preimage.Id,saveHash=await Files.Hash(saveFile)});

            Navigate("storage");var candidates=WorkflowTree(content).OfType<ListView>().Single();await WorkflowWait(()=>candidates.Items.Cast<StorageCandidate>().Any(c=>c.ArtifactId==gameArtifact),"storage candidates");candidates.SelectedItem=candidates.Items.Cast<StorageCandidate>().Single(c=>c.ArtifactId==gameArtifact);
            await WorkflowClick("選択配置の現在の容量を確認",()=>WorkflowTree(content).OfType<TextBlock>().Any(t=>t.Text.Contains(installation.Root)&&t.Text.Contains("bytes")));
            await WorkflowClick("選択配置の作品詳細で整理",()=>selected?.Work.Id==gameWork&&screen=="library");
            await WorkflowClick("この配置をディスク上で圧縮",()=>catalog.Jobs().Any(j=>j.Kind=="storage-compact"&&j.State=="complete"));
            await Record("storage-candidates-current-capacity-and-real-compact",new{gameArtifact,installation.Root,scope="Actual WPF actions and Windows compact.exe; file contents subsequently checked"});
            await WorkflowClick("この展開データを削除（セーブを検証保存）",()=>!Directory.Exists(installation.Root)&&catalog.Jobs().Any(j=>j.Kind=="storage-delete"&&j.State=="complete"));
            Check(File.Exists(gameArchive)&&saves.Generations(profile.Id).All(g=>Directory.Exists(g.Root)),"UI delete lost archive/save generations");
            await WorkflowClick("再展開（削除時に保護したセーブを復元）",()=>Directory.Exists(installation.Root)&&File.ReadAllText(saveFile)=="owned initial save");
            Check(catalog.Detail(gameWork).Installations.Single().Id==installation.Id&&catalog.Detail(gameWork).Releases.Single().Id==release,"UI delete/reexpand changed installation/release IDs");
            await Record("selected-expanded-copy-delete-reexpand-restores-save-and-ids",new{gameArtifact,installation=installation.Id,profile=profile.Id,archiveHash=await Files.Hash(gameArchive),saveHash=await Files.Hash(saveFile),scope="Destructive operations exclusively on the named owned expanded copy"});

            Navigate("settings");await WorkflowClick("バックアップを作成・検証",()=>WorkflowField<TextBox>(content,"復旧するバックアップ世代のフォルダー").Text.Length>0);
            string package=WorkflowField<TextBox>(content,"復旧するバックアップ世代のフォルダー").Text;var packageProof=await AppBackup.ValidatePackage(package);
            await WorkflowClick("選択した世代を検証",()=>status.Text==UiText.T("バックアップのDB・ファイル・世代対応を検証しました。"));string restored=store.Root+"-recovered";
            await WorkflowClick("新しい管理領域へ復旧",()=>File.Exists(Path.Combine(restored,"library.sqlite"))&&catalog.Jobs().Any(j=>j.Kind=="app-restore"&&j.State=="complete"));
            var restoredStore=new Store(restored);var restoredCatalog=new Catalog(restoredStore);Check(restoredCatalog.Detail(split).Media.Single().Id==clip&&restoredCatalog.Detail(split).Media.Single().Tags.Contains("個別,保持"),"App restore lost split child ID/tag");
            Check(new Saves(restoredStore).Profiles(installation.Id).Single().Id==profile.Id&&new Saves(restoredStore).Generations(profile.Id).Any(g=>g.Id==generation.Id),"App restore lost save profile/generation");
            Check(restoredStore.GetSettings().SevenZip==""&&!restoredStore.GetSettings().AutoOrganize&&!restoredStore.GetSettings().AutoDeleteOld,"Restored tool/default isolation failed");
            await Record("app-backup-validate-new-root-restore-preserves-db-file-correspondence",new{package,packageProof.GenerationId,restored,clip,profile.Id,generation=generation.Id,scope="Actual WPF buttons, SQLite and files. Restored-root host relaunch, file dialogs and playback are separate"});
            await Files.Verify(input,originalFiles);Check(Store.Scalar(connection,"PRAGMA integrity_check") as string=="ok"&&Store.Read(connection,"PRAGMA foreign_key_check",r=>r.GetValue(0)).Count==0,"Workflow DB integrity/FK");
            await Record("all-original-owned-inputs-unchanged-and-db-integrity",new{input,files=originalFiles,integrity="ok",foreignKeys=0});
            await File.WriteAllTextAsync(report,JsonSerializer.Serialize(new{passed=true,inProgress=false,language=store.GetSettings().Language,results,scope="Actual minimized WPF controls/button handlers, real ZIP/7-Zip/compact.exe, SQLite and owned files. No physical IME/input/focus, native file dialogs, game/audio/player processes, HTTP acquisition, performance or separate SDK-free Windows proof."},new JsonSerializerOptions{WriteIndented=true}));return true;
        }
        catch(Exception e){Failure(e);await File.WriteAllTextAsync(Path.Combine(store.Root,"native-workflow-verification-error.txt"),e.ToString());return false;}
    }
}
