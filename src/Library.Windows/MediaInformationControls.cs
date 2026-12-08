using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Library.Core;
using Microsoft.Win32;

namespace Library.Windows;
public sealed partial class MainWindow
{
    Action<string>? detailMediaInformation,globalMediaInformation;
    Action<string> MediaInformationControls(Panel parent,Func<string?> selectedMedia,Func<string> passwordValue,Func<Task> refresh)
    {
        var preview=new StackPanel();parent.Children.Add(preview);
        void Show(string id)
        {
            preview.Children.Clear();MediaInformation info;try{info=new MediaAnalysis(store).Get(id);}catch(Exception e){preview.Children.Add(new TextBlock{Text=UiText.Diagnostic(e.Message)});return;}
            preview.Children.Add(new TextBlock{Text=UiText.F($"{info.Duration?.ToString("0.##")??UiText.T("未取得")} 秒 · {info.Width?.ToString()??"?"} × {info.Height?.ToString()??"?"}\n取得: {info.FetchedUtc??UiText.T("未取得")}\n{UiText.Diagnostic(info.Error)}"),TextWrapping=TextWrapping.Wrap});
            if(info.Thumbnail!=null)
            {
                try{using var bytes=new MemoryStream(new MediaAnalysis(store).ReadThumbnail(id));var bitmap=new BitmapImage();bitmap.BeginInit();bitmap.CacheOption=BitmapCacheOption.OnLoad;bitmap.DecodePixelWidth=320;bitmap.StreamSource=bytes;bitmap.EndInit();bitmap.Freeze();preview.Children.Add(new Image{Source=bitmap,Width=240,Height=135,Stretch=System.Windows.Media.Stretch.Uniform});}
                catch(Exception e) when(e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or FormatException or InvalidOperationException){preview.Children.Add(new TextBlock{Text=UiText.T("画像を表示できません：")+UiText.Diagnostic(e.Message),TextWrapping=TextWrapping.Wrap});}
            }
        }
        var buttons=new WrapPanel();parent.Children.Add(buttons);
        buttons.Children.Add(Button(UiText.T("選択動画の保存済み情報を表示"),()=>{if(selectedMedia() is string id)try{Show(id);}catch(Exception e){Failure(e);}}));
        buttons.Children.Add(AsyncButton(UiText.T("選択動画の情報・サムネイルを取得"),async()=>
        {
            if(selectedMedia() is not string id){status.Text=UiText.T("情報を取得する動画を選択してください。");return;}string secret=passwordValue();
            if(await Run(async()=>{await new MediaAnalysis(store).Analyze(id,secret,ct:operation!.Token);},UiText.T("実動画の情報とサムネイルを保存しました。"))){if(selectedMedia()==id)Show(id);await refresh();}
            else if(selectedMedia()==id)try{Show(id);}catch(Exception e){Failure(e);}
        }));
        buttons.Children.Add(AsyncButton(UiText.T("選択動画のサムネイルを手動指定"),async()=>
        {
            if(selectedMedia() is not string id){status.Text=UiText.T("画像の対象動画を選択してください。");return;}var picker=new OpenFileDialog{Filter=UiText.T("PNG/JPEG画像|*.png;*.jpg;*.jpeg")};if(picker.ShowDialog(this)!=true)return;string path=picker.FileName;
            if(await Run(async()=>{await new MediaAnalysis(store).SetThumbnail(id,path,operation!.Token);},UiText.T("手動の画像を保存しました。以後の自動生成より優先します。"))&&selectedMedia()==id)Show(id);
        }));
        if(selectedMedia() is string initial)Show(initial);return Show;
    }
}
