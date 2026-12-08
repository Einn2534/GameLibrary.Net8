using System.Windows;
using System.Windows.Controls;
using System.IO;
using Library.Core;
using Microsoft.Win32;

namespace Library.Windows;

public sealed partial class MainWindow
{
    void SaveControls(Panel parent,WorkDetail work,InstallationRow install)
    {
        var saves=new Saves(store);var profiles=saves.Profiles(install.Id);var profile=profiles.FirstOrDefault();
        var body=new StackPanel();parent.Children.Add(new Expander{Header=UiText.T("セーブ保護・世代・復元"),Content=body});
        body.Children.Add(new TextBlock{Text=UiText.T("対象配置: ")+install.Root+UiText.T("\nゲームを終了してから操作してください。復元前のセーブも検証して世代に保存します。"),TextWrapping=TextWrapping.Wrap});
        var paths=new TextBox{Text=string.Join(Environment.NewLine,profile?.Paths??[]),AcceptsReturn=true,Height=80,TextWrapping=TextWrapping.Wrap};Label(body,UiText.T("セーブ対象（配置からの相対パス、1行1件）"),paths);
        var picks=new WrapPanel();
        picks.Children.Add(Button(UiText.T("セーブファイルを選択"),()=>{var dialog=new OpenFileDialog{InitialDirectory=install.Root,Multiselect=true};if(dialog.ShowDialog(this)==true)try{paths.Text=string.Join(Environment.NewLine,dialog.FileNames.Select(p=>Files.SafeRelative(Path.GetRelativePath(install.Root,p))));}catch(Exception e){Failure(e);}}));
        picks.Children.Add(Button(UiText.T("セーブフォルダーを選択"),()=>{var dialog=new OpenFolderDialog{InitialDirectory=install.Root};if(dialog.ShowDialog(this)==true)try{paths.Text=Files.SafeRelative(Path.GetRelativePath(install.Root,dialog.FolderName));}catch(Exception e){Failure(e);}}));body.Children.Add(picks);
        var confirmed=new CheckBox{Content=UiText.T("この版・配置での同じセーブ対象への復元を確認した"),IsChecked=profile?.Confirmed??false};body.Children.Add(confirmed);var evidence=new TextBox();Label(body,UiText.T("対象・互換性の確認根拠"),evidence);
        body.Children.Add(AsyncButton(UiText.T("セーブ対象を保存"),async()=>{string[] selected=paths.Text.Split(['\r','\n'],StringSplitOptions.RemoveEmptyEntries);bool confirm=confirmed.IsChecked==true;string reason=evidence.Text;if(await Run(async()=>{await saves.Configure(install.Id,selected,confirm,reason,operation!.Token);},UiText.T("セーブ対象を保存しました。")))await ReopenAfterOperation(work.Work.Id);}));
        if(profile==null)return;
        var generations=new ComboBox{ItemsSource=saves.Generations(),DisplayMemberPath=nameof(SaveGenerationRow.CreatedUtc)};Label(body,UiText.T("セーブ世代（全配置から選択）"),generations);
        var information=new TextBlock{TextWrapping=TextWrapping.Wrap};body.Children.Add(information);generations.SelectionChanged+=(_,_)=>{if(generations.SelectedItem is SaveGenerationRow g)information.Text=UiText.F($"世代 {g.Id}\n元設定 {g.ProfileId}\n対象 {string.Join(" / ",g.ProfilePaths)}\n{g.Files.Length}ファイル · {g.Files.Sum(f=>f.Bytes):N0} bytes · {g.State}");};
        if(generations.Items.Count>0)generations.SelectedIndex=0;
        body.Children.Add(AsyncButton(UiText.T("この配置のセーブを新しい世代へ保存"),async()=>{if(await Run(async()=>{await saves.Backup(profile.Id,operation!.Token);},UiText.T("セーブを検証して新しい世代へ保存しました。")))await ReopenAfterOperation(work.Work.Id);}));
        body.Children.Add(AsyncButton(UiText.T("選択世代の実ファイルを検証"),async()=>{if(generations.SelectedItem is SaveGenerationRow g)await Run(()=>saves.Verify(g.Id,operation!.Token),UiText.T("世代の全ファイルのサイズ・SHA-256が一致しました。"));}));
        body.Children.Add(AsyncButton(UiText.T("選択世代とこの配置の互換性を確定"),async()=>{if(generations.SelectedItem is not SaveGenerationRow g)return;string reason=evidence.Text;await Run(()=>saves.ConfirmCompatibility(g.Id,profile.Id,reason,operation!.Token),UiText.T("選択した世代の元設定と、この配置の本体内容に限って互換性を保存しました。"));}));
        body.Children.Add(AsyncButton(UiText.T("この配置へ選択世代を復元（現セーブを先に保存）"),async()=>{if(generations.SelectedItem is not SaveGenerationRow g)return;if(await Run(()=>saves.Restore(g.Id,profile.Id,operation!.Token),UiText.T("現セーブのバックアップを保持して、選択した世代を復元しました。")))await ReopenAfterOperation(work.Work.Id);}));
    }
}
