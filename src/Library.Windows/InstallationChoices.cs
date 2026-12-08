using System.IO;
using System.Windows;
using System.Windows.Controls;
using Library.Core;
using Microsoft.Win32;

namespace Library.Windows;
public sealed partial class MainWindow
{
    void InstallationChoiceControls(Panel parent,WorkDetail work,ArtifactRow artifact)
    {
        if(work.Work.Kind is not ("game" or "mixed"))return;
        using var c=store.Open();
        var ids=Store.Read(c,"SELECT releaseId FROM ReleaseArtifact WHERE artifactId=$a",r=>r.GetString(0),null,("$a",artifact.Id)).ToHashSet();
        var releases=work.Releases.Where(r=>ids.Contains(r.Id)).ToArray();if(releases.Length==0)return;
        string root=Store.Scalar(c,"SELECT root FROM Materialization WHERE artifactId=$a AND state='complete'",null,("$a",artifact.Id)) as string??"";
        var body=new StackPanel();parent.Children.Add(new Expander{Header=UiText.T("版を指定して配置を登録"),Content=body});
        body.Children.Add(new TextBlock{Text=UiText.T("複数の版に同じ保管物が対応する場合は、配置の版をここで確定します。同じ所在へ別の版を上書き登録しません。"),TextWrapping=TextWrapping.Wrap});
        var choice=new ComboBox{ItemsSource=releases.Select(r=>new Choice(r.Id,$"{r.Version} · {r.Platform} · {r.Language} · {r.Edition} · {r.Role} · {r.Id}")).ToArray(),SelectedIndex=-1};
        var path=new TextBox{Text=root};var reason=new TextBox();Label(body,UiText.T("配置する版"),choice);Label(body,UiText.T("検証する配置先"),path);Label(body,UiText.T("対応を確定した根拠"),reason);
        body.Children.Add(Button(UiText.T("配置先フォルダーを選択"),()=>{var picker=new OpenFolderDialog();if(picker.ShowDialog(this)==true)path.Text=picker.FolderName;}));
        body.Children.Add(AsyncButton(UiText.T("この版の配置として登録"),async()=>
        {
            if(choice.SelectedItem is not Choice selectedRelease){status.Text=UiText.T("配置する版を選択してください。");return;}
            string input=path.Text,evidence=reason.Text;
            if(await Run(async()=>{await new InstallationSafety(store).Bind(selectedRelease.Id,artifact.Id,input,evidence,operation!.Token);},UiText.T("内容を検証し、指定した版へ配置を登録しました。")))await ReopenAfterOperation(work.Work.Id);
        }));
    }
}
