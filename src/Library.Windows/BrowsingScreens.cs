using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Library.Core;

namespace Library.Windows;

public sealed partial class MainWindow
{
    readonly ComboBox stateFilter=new(),tagMode=new();readonly TextBox excludedTags=new();
    readonly StackPanel mediaPanel=new();readonly TextBox mediaSearch=new(),mediaTags=new(),mediaExcluded=new();readonly ComboBox mediaBulkTag=new(){IsEditable=true};
    readonly ComboBox mediaStateFilter=new(),mediaTagMode=new(),mediaSort=new();readonly ListView allMedia=new();readonly TextBlock mediaCount=new();readonly PasswordBox mediaPassword=new();
    int mediaPage,mediaRefreshSequence;
    static string[] TagNames(string text)=>text.Split([',','、',';','\r','\n'],StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    static Choice[] States()=>[new("",UiText.T("全状態")),new("available",UiText.T("利用可能")),new("partial",UiText.T("一部利用可能")),new("stored",UiText.T("保管のみ")),new("missing",UiText.T("ファイル不在")),new("offline",UiText.T("ドライブ不在")),new("changed",UiText.T("内容変更")),new("unavailable",UiText.T("アクセス不可")),new("unverified",UiText.T("内容未確認"))];
    void WorkFilters(Panel parent)
    {
        var row=new WrapPanel();stateFilter.ItemsSource=States();stateFilter.SelectedIndex=0;stateFilter.Width=150;tagMode.ItemsSource=new[]{new Choice("and",UiText.T("指定タグすべて（AND）")),new Choice("or",UiText.T("指定タグのいずれか（OR）"))};tagMode.SelectedIndex=0;tagMode.Width=230;excludedTags.Width=180;
        workPositiveTags=TagFilters();workNegativeTags=TagFilters();Label(row,UiText.T("状態（登録時または所在確認時）"),stateFilter);Label(row,UiText.T("タグ条件"),tagMode);Label(row,UiText.T("含めるタグ"),workPositiveTags);Label(row,UiText.T("除外するタグ"),workNegativeTags);parent.Children.Add(row);
        stateFilter.SelectionChanged+=(_,_)=>Schedule();tagMode.SelectionChanged+=(_,_)=>Schedule();excludedTags.TextChanged+=(_,_)=>Schedule();
        parent.Children.Add(AsyncButton(UiText.T("全作品の所在を背景で確認"),async()=>
        {
            var progress=new Progress<PresenceResult>(p=>status.Text=UiText.F($"所在確認：{p.State} · {p.AvailableMedia}/{p.TotalMedia}動画\n検索と一覧は操作できます。"));
            if(await Run(()=>new Presence(store).RefreshAll(progress,operation!.Token),UiText.T("所在を確認しました。保存済みのID・タグを保持しています。")))await Refresh();
        }));
    }
    void DetailPresence(Panel parent,WorkDetail d)
    {
        var p=catalog.Presence(d.Work.Id);parent.Children.Add(new TextBlock{Text=p==null?UiText.T("状態：登録時の記録。下の操作で現在の所在を確認できます。"):UiText.F($"状態：{p.State} · 所在確認 {p.CheckedUtc}\n{UiText.Diagnostic(p.Error)}\n所在とサイズの確認です。起動・再生時には内容を検証します。"),TextWrapping=TextWrapping.Wrap,FontSize=11});
        parent.Children.Add(AsyncButton(UiText.T("この作品の所在を確認"),async()=>{if(await Run(async()=>{await new Presence(store).Refresh(d.Work.Id,operation!.Token);},UiText.T("現在の所在を保存しました。"))){await ReopenAfterOperation(d.Work.Id);await Refresh();}}));
    }
    string OriginText(string type,string id)=>string.Join(Environment.NewLine,new Tags(store).Origins(type,id).Select(o=>$"{o.Name} · {o.Origin} · {o.Source}"));
    void MediaScreen()
    {
        content.Children.Add(mediaPanel);if(mediaPanel.Children.Count>0)return;rendering=true;
        mediaPanel.Children.Add(Heading(UiText.T("個別動画を探す")));mediaPanel.Children.Add(new TextBlock{Text=UiText.T("全動画集の動画を検索します。タイトル・内部パス・親作品から検索し、固定IDへタグを保存します。"),TextWrapping=TextWrapping.Wrap});
        Label(mediaPanel,UiText.T("動画・内部パス・作品を検索"),mediaSearch);
        var filters=new WrapPanel();mediaStateFilter.ItemsSource=States();mediaStateFilter.SelectedIndex=0;mediaStateFilter.Width=150;mediaTagMode.ItemsSource=new[]{new Choice("and",UiText.T("AND：すべて")),new Choice("or",UiText.T("OR：いずれか"))};mediaTagMode.SelectedIndex=0;mediaTagMode.Width=130;mediaTags.Width=210;mediaExcluded.Width=210;mediaSort.ItemsSource=new[]{new Choice("title",UiText.T("名前順")),new Choice("added",UiText.T("作品の追加日順")),new Choice("updated",UiText.T("作品の更新日順"))};mediaSort.SelectedIndex=0;mediaSort.Width=170;
        mediaPositiveTags=TagFilters();mediaNegativeTags=TagFilters();Label(filters,UiText.T("状態"),mediaStateFilter);Label(filters,UiText.T("含めるタグ"),mediaPositiveTags);Label(filters,UiText.T("条件"),mediaTagMode);Label(filters,UiText.T("除外するタグ"),mediaNegativeTags);Label(filters,UiText.T("並び順"),mediaSort);mediaPanel.Children.Add(filters);
        allMedia.Height=360;allMedia.SelectionMode=SelectionMode.Extended;allMedia.View=new GridView{Columns={Column(UiText.T("動画"),nameof(MediaBrowseRow.Title),180),Column(UiText.T("作品"),nameof(MediaBrowseRow.WorkTitle),200),Column(UiText.T("内部パス"),nameof(MediaBrowseRow.RelativePath),260),Column(UiText.T("状態"),nameof(MediaBrowseRow.State),95),Column(UiText.T("サイズ"),nameof(MediaBrowseRow.Bytes),85)}};AutomationProperties.SetName(allMedia,UiText.T("全動画一覧"));mediaPanel.Children.Add(allMedia);mediaPanel.Children.Add(mediaCount);
        var actions=new WrapPanel();actions.Children.Add(AsyncButton(UiText.T("前のページ"),async()=>{mediaPage=Math.Max(0,mediaPage-1);await RefreshMedia();}));actions.Children.Add(AsyncButton(UiText.T("次のページ"),async()=>{if((mediaPage+1)*60<Convert.ToInt32(mediaCount.Tag)){mediaPage++;await RefreshMedia();}}));actions.Children.Add(AsyncButton(UiText.T("一覧を更新"),RefreshMedia));actions.Children.Add(Button(UiText.T("選択動画の親作品を開く"),()=>{if(allMedia.SelectedItem is MediaBrowseRow m){Navigate("library");_=Open(m.WorkId);}}));mediaPanel.Children.Add(actions);
        TagCandidates(mediaBulkTag);Label(mediaPanel,UiText.T("選択した動画へ一括編集するタグ"),mediaBulkTag);var tags=new WrapPanel();
        foreach(var (label,action) in new[]{(UiText.T("選択動画へタグを追加"),"add"),(UiText.T("選択動画でタグを非表示"),"exclude"),(UiText.T("選択動画の上書きを解除"),"clear")})tags.Children.Add(AsyncButton(label,async()=>
        {
            string draft=mediaBulkTag.Text;var ids=allMedia.SelectedItems.Cast<MediaBrowseRow>().Select(m=>m.Id).ToArray();if(ids.Length==0){status.Text=UiText.T("編集する動画を選択してください。");return;}
            if(await Run(()=>{catalog.SetTag("media",ids,draft,action);return Task.CompletedTask;},UiText.F($"{ids.Length}動画のタグを保存しました。"))){if(mediaBulkTag.Text==draft)mediaBulkTag.Text="";await RefreshMedia();}
        }));mediaPanel.Children.Add(tags);
        mediaPanel.Children.Add(Button(UiText.T("選択動画のタグと取得元を表示"),()=>{if(allMedia.SelectedItem is MediaBrowseRow m)status.Text=m.RelativePath+UiText.T("\n有効タグ：")+string.Join(UiText.T("・"),m.Tags)+"\n"+OriginText("media",m.Id)+"\n"+m.ProbeError;}));
        Label(mediaPanel,UiText.T("再生に必要なアーカイブのパスワード"),mediaPassword);mediaPanel.Children.Add(AsyncButton(UiText.T("選択動画を外部再生"),async()=>
        {
            if(allMedia.SelectedItem is not MediaBrowseRow m){status.Text=UiText.T("再生する動画を選択してください。");return;}string secret=mediaPassword.Password;
            await Run(async()=>{string path=await importer.MediaPath(m.Id,secret,operation!.Token);var player=store.GetSettings().Player;if(player.Length==0)Process.Start(new ProcessStartInfo(path){UseShellExecute=true});else{var psi=new ProcessStartInfo(player){UseShellExecute=false};psi.ArgumentList.Add(path);Process.Start(psi);}},UiText.T("内容を検証して外部再生へ渡しました。"));
        }));
        globalMediaInformation=MediaInformationControls(mediaPanel,()=>allMedia.SelectedItem is MediaBrowseRow selectedMedia?selectedMedia.Id:null,()=>mediaPassword.Password,RefreshMedia);
        allMedia.SelectionChanged+=(_,_)=>{if(allMedia.SelectedItem is MediaBrowseRow row)globalMediaInformation?.Invoke(row.Id);};
        foreach(var input in new[]{mediaSearch,mediaTags,mediaExcluded})input.TextChanged+=(_,_)=>Schedule();foreach(var input in new[]{mediaStateFilter,mediaTagMode,mediaSort})input.SelectionChanged+=(_,_)=>Schedule();rendering=false;
    }
    async Task RefreshMedia()
    {
        if(screen!="media")return;int sequence=++mediaRefreshSequence;
        try
        {
            var q=new SearchRequest(mediaSearch.Text,State:(mediaStateFilter.SelectedItem as Choice)?.Id??"",Sort:(mediaSort.SelectedItem as Choice)?.Id??"title",Page:mediaPage,Tags:SelectedTags(mediaPositiveTags,mediaTags),TagMode:(mediaTagMode.SelectedItem as Choice)?.Id??"and",ExcludeTags:SelectedTags(mediaNegativeTags,mediaExcluded));
            var result=await Task.Run(()=>catalog.SearchMedia(q));if(sequence!=mediaRefreshSequence||screen!="media")return;var retained=allMedia.SelectedItems.Cast<MediaBrowseRow>().Select(m=>m.Id).ToHashSet();allMedia.ItemsSource=result.Items;foreach(var row in result.Items.Where(m=>retained.Contains(m.Id)))allMedia.SelectedItems.Add(row);mediaCount.Tag=result.Total;mediaCount.Text=UiText.F($"{result.Total:N0}動画 · {mediaPage+1}ページ");
        }
        catch(Exception e){Failure(e);}
    }
}
