using System.Windows;
using System.Windows.Controls;
using Library.Core;

namespace Library.Windows;

public sealed partial class MainWindow
{
    void PreferredReleaseSummary(Panel panel,WorkDetail d)
    {
        if(d.Releases.Length==0)return;var management=new ReleaseManagement(store);string? preferred=management.Preferred(d.Work.Id);var choices=management.Preferences(d.Work.Id);
        var current=d.Releases.FirstOrDefault(r=>r.Id==preferred);panel.Children.Add(new TextBlock{Text=current!=null?UiText.F($"推奨版：{current.Platform} {current.Version} {current.Edition}"):choices.Length>0?UiText.T("保存した推奨版が複数、または別作品へ移動しています。版の詳細で明示的に選択してください。"):UiText.T("推奨版は未選択です。版の詳細で選べます。"),TextWrapping=TextWrapping.Wrap});
    }
    void ReleaseUpdateControls(Panel panel,WorkDetail d,ReleaseRow release)
    {
        var management=new ReleaseManagement(store);var evidence=new TextBox{Text=UiText.T("利用者が版・保管物を確認して選択")};Label(panel,UiText.T("この版を選ぶ根拠"),evidence);
        panel.Children.Add(AsyncButton(UiText.T("この版を推奨版に選ぶ"),async()=>{string reason=evidence.Text;if(await Run(()=>management.SetPreferred(d.Work.Id,release.Id,reason,operation!.Token),UiText.T("推奨版を保存しました。"))){await ReopenAfterOperation(d.Work.Id);await Refresh();}}));
        if(!release.Platform.Equals("Windows",StringComparison.OrdinalIgnoreCase)||release.Role!="base")return;
        using var c=store.Open();var artifactIds=Store.Read(c,"SELECT artifactId FROM ReleaseArtifact WHERE releaseId=$r",r=>r.GetString(0),null,("$r",release.Id)).ToHashSet();var artifacts=d.Artifacts.Where(a=>artifactIds.Contains(a.Id)).ToArray();
        var input=new ComboBox{ItemsSource=artifacts.Select(a=>new Choice(a.Id,$"{a.Format} · {a.Bytes:N0} bytes · {a.Sha256[..12]}"))};if(input.Items.Count==1)input.SelectedIndex=0;Label(panel,UiText.T("検証して配置する保管物"),input);var secret=new PasswordBox();Label(panel,UiText.T("更新先アーカイブのパスワード（保存しません）"),secret);
        panel.Children.Add(new TextBlock{Text=UiText.T("選んだ本体版を内容検証して別の配置へ用意し、完了時に推奨版へ切り替えます。以前の版・配置・セーブ世代は保持します。別版へのセーブ復元は、セーブ互換性の明示確定から行えます。"),TextWrapping=TextWrapping.Wrap,FontSize=11});
        panel.Children.Add(AsyncButton(UiText.T("この版を検証配置して推奨版へ更新"),async()=>{if(input.SelectedItem is not Choice a){status.Text=UiText.T("更新先の保管物を選択してください。");return;}string reason=evidence.Text,value=secret.Password;if(await Run(async()=>{await management.InstallUpdate(d.Work.Id,release.Id,a.Id,reason,value,operation!.Token);},UiText.T("選択版の配置を検証して推奨版を更新しました。起動対象は配置で確認できます。"))){await ReopenAfterOperation(d.Work.Id);await Refresh();}}));
    }
}
