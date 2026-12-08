using System.Windows;
using System.Windows.Controls;
using Library.Core;

namespace Library.Windows;

public sealed partial class MainWindow
{
    void StorageScreen()
    {
        content.Children.Add(Heading(UiText.T("容量の大きい展開データを確認")));
        content.Children.Add(new TextBlock{Text=UiText.T("記録した容量の大きい順に表示します。参照する作品とセーブの状態を確認し、作品詳細から選択した配置を整理できます。"),TextWrapping=TextWrapping.Wrap});
        var list=new ListView{Height=310,View=new GridView{Columns={Column(UiText.T("作品"),nameof(StorageCandidate.Title),220),Column(UiText.T("記録容量 (bytes)"),nameof(StorageCandidate.RecordedBytes),150),Column(UiText.T("共有作品"),nameof(StorageCandidate.SharedWorks),75),Column(UiText.T("セーブ保護"),nameof(StorageCandidate.SaveStatus),280)}}};
        content.Children.Add(list);var countText=new TextBlock();content.Children.Add(countText);var summary=new TextBlock{TextWrapping=TextWrapping.Wrap};content.Children.Add(summary);int pageIndex=0,total=0,revision=navigationSequence,loadSequence=0;
        async Task Load()
        {
            int requestedPage=pageIndex,request=++loadSequence;var result=await Task.Run(()=>new Storage(store).Candidates(requestedPage));if(screen!="storage"||navigationSequence!=revision||request!=loadSequence)return;total=result.Total;list.ItemsSource=result.Items;countText.Text=UiText.F($"{total:N0}配置 · {requestedPage+1}ページ");summary.Text="";
        }
        var pager=new WrapPanel();pager.Children.Add(AsyncButton(UiText.T("前のページ"),async()=>{pageIndex=Math.Max(0,pageIndex-1);await Load();}));pager.Children.Add(AsyncButton(UiText.T("次のページ"),async()=>{if((pageIndex+1)*60<total){pageIndex++;await Load();}}));pager.Children.Add(AsyncButton(UiText.T("候補を更新"),Load));content.Children.Add(pager);
        list.SelectionChanged+=(_,_)=>{if(list.SelectedItem is StorageCandidate row)summary.Text=row.Title+"\n"+row.Root+"\n"+UiText.Diagnostic(row.VerificationStatus)+"\n"+UiText.Diagnostic(row.SaveStatus);};
        content.Children.Add(AsyncButton(UiText.T("選択配置の現在の容量を確認"),async()=>{if(list.SelectedItem is not StorageCandidate row){status.Text=UiText.T("確認する配置を選択してください。");return;}StorageInfo? actual=null;if(await Run(()=>{actual=new Storage(store).Info(row.ArtifactId);return Task.CompletedTask;}))summary.Text=UiText.F($"保管物 {actual!.ArchiveBytes:N0} bytes / 現在の展開データ {actual.ExpandedBytes:N0} bytes / セーブ世代 {actual.SaveBytes:N0} bytes\n共有作品：{string.Join(" / ",actual.RelatedWorks)}\n{actual.ExpandedRoot}\n整理操作では改めて全ファイルとセーブを検証します。");}));
        content.Children.Add(AsyncButton(UiText.T("選択配置の作品詳細で整理"),async()=>{if(list.SelectedItem is not StorageCandidate row||row.WorkId.Length==0){status.Text=UiText.T("作品に対応する配置を選択してください。");return;}Navigate("library");await Refresh();await Open(row.WorkId);}));
        _=Initial();async Task Initial(){try{await Load();}catch(Exception e){Failure(e);}}
    }
}
