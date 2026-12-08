using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Library.Core;
using Microsoft.Win32;

namespace Library.Windows;
public sealed partial class MainWindow
{
    void WorkMetadataControls(Panel parent,WorkDetail d)
    {
        var service=new WorkMetadata(store);var info=service.Get(d.Work.Id);var body=new StackPanel();var section=new Expander{Header=UiText.T("作品情報・出典・画像"),Content=body,Margin=new Thickness(0,12,0,12)};parent.Children.Add(section);
        body.Children.Add(new TextBlock{Text=UiText.F($"取得: {info.FetchedUtc??UiText.T("未取得")}\n{UiText.Diagnostic(info.Error)}"),TextWrapping=TextWrapping.Wrap});
        string FieldName(string field)=>field switch{"title"=>UiText.T("表示名"),"description"=>UiText.T("説明"),"kind"=>UiText.T("種類"),"articleUrl"=>UiText.T("元記事"),"storeUrl"=>UiText.T("公式ストア"),_=>field};
        if(info.ManualFields.Length>0)body.Children.Add(new TextBlock{Text=UiText.T("手動優先：")+string.Join(UiText.T("・"),info.ManualFields.Select(FieldName)),TextWrapping=TextWrapping.Wrap});
        if(info.Thumbnail!=null)
        {
            try{using var bytes=new MemoryStream(service.ReadThumbnail(d.Work.Id));var bitmap=new BitmapImage();bitmap.BeginInit();bitmap.CacheOption=BitmapCacheOption.OnLoad;bitmap.DecodePixelWidth=320;bitmap.StreamSource=bytes;bitmap.EndInit();bitmap.Freeze();body.Children.Add(new Image{Source=bitmap,Width=240,Height=135,Stretch=System.Windows.Media.Stretch.Uniform});}
            catch(Exception e)when(e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or FormatException or InvalidOperationException){body.Children.Add(new TextBlock{Text=UiText.T("保存画像を表示できません：")+UiText.Diagnostic(e.Message),TextWrapping=TextWrapping.Wrap});}
        }
        var article=new TextBox{Text=info.ArticleUrl};var official=new TextBox{Text=info.StoreUrl};Label(body,UiText.T("元記事のリンク"),article);Label(body,UiText.T("公式ストアのリンク"),official);
        var links=new WrapPanel();links.Children.Add(Button(UiText.T("元記事を開く"),()=>OpenMetadataLink(article.Text)));links.Children.Add(Button(UiText.T("公式ストアを開く"),()=>OpenMetadataLink(official.Text)));body.Children.Add(links);
        body.Children.Add(AsyncButton(UiText.T("リンクを手動保存"),async()=>{string source=article.Text,shop=official.Text;if(await Run(()=>service.SetLinks(d.Work.Id,source,shop,operation!.Token),UiText.T("手動リンクを保存しました。再取得で上書きしません。")))await ReopenAfterOperation(d.Work.Id);}));
        body.Children.Add(AsyncButton(UiText.T("公式ストアのタグを再取得"),async()=>{if(await Run(async()=>{var result=await service.RefreshOfficialTags(d.Work.Id,operation!.Token);if(result.Error!=null)throw new InvalidDataException(result.Error);if(result.Status=="missing-link")throw new InvalidDataException(UiText.T("公式ストアのリンクを保存してください。"));},UiText.T("公式ストアのタグを保存しました。手動設定を優先しています。"))){await ReopenAfterOperation(d.Work.Id);await Refresh();}}));
        var sourceUrl=new TextBox{Text=info.ArticleUrl.Length>0?info.ArticleUrl:info.StoreUrl};Label(body,UiText.T("取得するkimochi.info記事・Steam作品ページ"),sourceUrl);
        body.Children.Add(AsyncButton(UiText.T("作品情報と画像を取得・保存"),async()=>{string url=sourceUrl.Text.Trim();if(await Run(async()=>{await service.Acquire(d.Work.Id,url,operation!.Token);},UiText.T("作品情報と出典を保存しました。手動設定を優先しています。"))){await ReopenAfterOperation(d.Work.Id);await Refresh();}}));
        body.Children.Add(AsyncButton(UiText.T("作品画像を手動指定"),async()=>{var picker=new OpenFileDialog{Filter=UiText.T("PNG/JPEG画像|*.png;*.jpg;*.jpeg")};if(picker.ShowDialog(this)!=true)return;string input=picker.FileName;if(await Run(async()=>{await service.SetThumbnail(d.Work.Id,input,operation!.Token);},UiText.T("手動画像を保存しました。自動取得より優先します。")))await ReopenAfterOperation(d.Work.Id);}));
        foreach(var source in info.Sources)
        {
            string title="";MetadataDocument? document=null;try{if(source.Summary.Length>0){document=System.Text.Json.JsonSerializer.Deserialize<MetadataDocument>(source.Summary);title=document?.Title??"";}}catch(System.Text.Json.JsonException){}
            body.Children.Add(new TextBlock{Text=$"{source.Provider} · {source.FetchedUtc}\n{title}\n{source.Url}\n{UiText.Diagnostic(source.Error)}",TextWrapping=TextWrapping.Wrap,FontSize=11});if(!source.Provider.StartsWith("official-tags:",StringComparison.Ordinal))body.Children.Add(Button(UiText.T("この出典を取得欄へ"),()=>sourceUrl.Text=source.Url));
            if(document?.StoreCandidates is {Length:>1} candidates){body.Children.Add(new TextBlock{Text=UiText.T("公式ストアの候補が複数あります。確認してリンク欄へ選んでください。"),TextWrapping=TextWrapping.Wrap});foreach(string candidate in candidates)body.Children.Add(Button(candidate,()=>official.Text=candidate));}
        }
    }
    void OpenMetadataLink(string value)
    {
        try{if(!Uri.TryCreate(value,UriKind.Absolute,out var uri)||uri.Scheme!="https"||uri.IsLoopback||uri.UserInfo.Length>0)throw new ArgumentException(UiText.T("HTTPSのリンクを保存してください。"));Process.Start(new ProcessStartInfo(uri.AbsoluteUri){UseShellExecute=true});}catch(Exception e){Failure(e);}
    }
}
