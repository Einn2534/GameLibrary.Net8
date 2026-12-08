using System.Windows;
using System.Windows.Controls;
using System.IO;
using Library.Core;

namespace Library.Windows;

public sealed partial class MainWindow
{
    async Task ExpandStoredArtifact(WorkDetail work,ArtifactRow artifact,string? source,string password,CancellationToken ct)
    {
        if(artifact.InspectionState=="unverified")
        {
            source??=artifact.Locations.FirstOrDefault(File.Exists);
            if(source==null||!File.Exists(source))throw new FileNotFoundException(UiText.T("保管元を選択して再取り込みしてください。"));
            var progress=store.ExpansionProgress;progress?.Report(new(artifact.Id,work.Work.Title,"checking-archive",TotalBytes:artifact.Bytes));
            Files.RejectLinks(source);if(new FileInfo(source).Length!=artifact.Bytes||await Files.Hash(source,ct,progress==null?null:done=>progress.Report(new(artifact.Id,work.Work.Title,"checking-archive",done,artifact.Bytes)))!=artifact.Sha256)throw new InvalidDataException(UiText.T("選択した所在の内容が登録時と異なります。元の保管物を保持して再確認してください。"));
            progress?.Report(new(artifact.Id,work.Work.Title,"inspecting"));
            await importer.Import(source,password,ct,work.Work.Id);
        }
        await new Storage(store).Reexpand(artifact.Id,password,ct);
    }
    void ArchiveControls(Panel parent,WorkDetail work,ArtifactRow artifact)
    {
        parent.Children.Add(new TextBlock{Text=$"{artifact.Format} · {artifact.Bytes:N0} bytes\n{artifact.Sha256}",TextWrapping=TextWrapping.Wrap,FontSize=11});
        var location=new ComboBox{ItemsSource=artifact.Locations};if(location.Items.Count>0)location.SelectedIndex=0;Label(parent,UiText.T("登録元の所在"),location);
        var secret=new PasswordBox();if(artifact.Format is ".zip" or ".rar" or ".7z")Label(parent,UiText.T("この保管物のパスワード（保存しません）"),secret);
        if(artifact.InspectionState=="unverified")parent.Children.Add(new TextBlock{Text=UiText.T("内容未確認。パスワードを入力して再取り込みすると、同じ保管物IDの内部構成を登録します。"),TextWrapping=TextWrapping.Wrap});
        if(artifact.InspectionError!=null)parent.Children.Add(new Expander{Header=UiText.T("内部構成の取得失敗・再試行方法"),Content=new TextBlock{Text=UiText.Diagnostic(artifact.InspectionError),TextWrapping=TextWrapping.Wrap}});
        var row=new WrapPanel();row.Children.Add(AsyncButton(UiText.T("検証・展開"),async()=>{string value=secret.Password;string? source=location.SelectedItem as string;if(await RunExpansion(()=>ExpandStoredArtifact(work,artifact,source,value,operation!.Token),UiText.T("展開と検証が完了しました。"))){await ReopenAfterOperation(work.Work.Id);await Refresh();}}));
        row.Children.Add(AsyncButton(UiText.T("再取り込み"),async()=>{string value=secret.Password;string? source=location.SelectedItem as string;if(source==null){status.Text=UiText.T("登録元の所在を選択してください。");return;}if(await Run(async()=>{await importer.Import(source,value,operation!.Token,work.Work.Id);},UiText.T("保管元を検証して再取り込みしました。"))){await ReopenAfterOperation(work.Work.Id);await Refresh();}}));parent.Children.Add(row);InstallationChoiceControls(parent,work,artifact);StorageControls(parent,work,artifact,secret);
    }
    void StorageControls(Panel parent,WorkDetail work,ArtifactRow artifact,PasswordBox passwordInput)
    {
        if(artifact.Format is not (".zip" or ".rar" or ".7z"))return;
        var body=new StackPanel();parent.Children.Add(new Expander{Header=UiText.T("容量・展開データ整理"),Content=body});
        using var c=store.Open();string root=Store.Scalar(c,"SELECT root FROM Materialization WHERE artifactId=$a",null,("$a",artifact.Id)) as string??Path.Combine(store.GetSettings().ExpandedRoot,artifact.Id);
        var selectedRoot=new TextBox{Text=root,IsReadOnly=true};Label(body,UiText.T("操作対象の展開先"),selectedRoot);var information=new TextBlock{TextWrapping=TextWrapping.Wrap};body.Children.Add(information);
        body.Children.Add(AsyncButton(UiText.T("容量と共有する作品を確認"),async()=>{StorageInfo? info=null;if(await Run(()=>{info=new Storage(store).Info(artifact.Id);return Task.CompletedTask;}))information.Text=UiText.F($"保管物 {info!.ArchiveBytes:N0} bytes\n展開データ {info.ExpandedBytes:N0} bytes\nセーブ世代 {info.SaveBytes:N0} bytes\n参照する作品: {string.Join(" / ",info.RelatedWorks)}");}));
        body.Children.Add(new TextBlock{Text=UiText.T("削除前に保管元の検証コピーとセーブ世代を新管理領域へ確保します。未設定セーブ・未知の追加ファイル・変更された本体は削除を保留します。"),TextWrapping=TextWrapping.Wrap});
        var noSaves=new CheckBox{Content=UiText.T("この配置に保護対象のセーブが無いと確認した"),IsChecked=false};body.Children.Add(noSaves);
        body.Children.Add(AsyncButton(UiText.T("この展開データを削除（セーブを検証保存）"),async()=>{string target=selectedRoot.Text;bool none=noSaves.IsChecked==true;if(await Run(()=>new Storage(store).DeleteExpanded(artifact.Id,target,none,operation!.Token),UiText.T("保管元とセーブ世代を保持して、選択した展開データを削除しました。"))){await ReopenAfterOperation(work.Work.Id);await Refresh();}}));
        body.Children.Add(AsyncButton(UiText.T("再展開（削除時に保護したセーブを復元）"),async()=>{string secret=passwordInput.Password;if(await RunExpansion(async()=>{await new Storage(store).Reexpand(artifact.Id,secret,operation!.Token);},UiText.T("再展開・検証と、対応する保護セーブの復元が完了しました。"))){await ReopenAfterOperation(work.Work.Id);await Refresh();}}));
        body.Children.Add(AsyncButton(UiText.T("この配置をディスク上で圧縮"),async()=>{string target=selectedRoot.Text;await Run(()=>new Storage(store).Compact(artifact.Id,target,operation!.Token),UiText.T("compact.exeによる圧縮が完了し、全ファイルの内容を検証しました。"));}));
    }
}
