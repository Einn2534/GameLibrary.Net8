using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using Library.Core;

namespace Library.Windows;

internal sealed class ExpansionProgressState:INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public bool Visible {get;private set;}
    public bool Indeterminate {get;private set;}
    public double Value {get;private set;}
    public string Heading {get;private set;}="";
    public string Details {get;private set;}="";
    public string File {get;private set;}="";
    public ExpansionProgress? Last {get;private set;}
    public void Reset(){Visible=false;Last=null;Value=0;Heading=Details=File="";PropertyChanged?.Invoke(this,new(null));}
    public void Apply(ExpansionProgress value)
    {
        Last=value;Visible=true;
        string phase=UiText.T(value.Phase switch
        {
            "checking-archive"=>"展開の準備：アーカイブを確認中",
            "copying"=>"展開の準備：コピー中",
            "verifying-archive"=>"展開の準備：コピーを検証中",
            "inspecting"=>"アーカイブの内部構成を確認中",
            "extracting"=>"展開中",
            "verifying-content"=>"検証中（1/3）",
            "verifying-stage"=>"検証中（2/3）",
            "verifying-output"=>"検証中（3/3）",
            "verifying-existing" or "verifying-destination"=>"既存の展開先を確認中",
            "repairing"=>"展開先を修復中",
            "publishing" or "committing"=>"仕上げ中",
            "complete"=>"展開・検証が完了しました",
            "cancelled"=>"展開・検証を停止しました",
            "failed"=>"展開・検証に失敗しました",
            _=>"展開の準備中"
        });
        double? percent=value.Percent??(value.TotalBytes>0?100d*value.Bytes/value.TotalBytes:value.TotalFiles>0?100d*value.Files/value.TotalFiles:null);
        Indeterminate=percent==null||value.Phase is "preparing" or "inspecting" or "publishing" or "committing";
        Value=Math.Clamp(percent??0,0,100);
        Heading=phase+(Indeterminate||value.Phase is "failed" or "cancelled"?"":$"  {Value:0.#}%");
        var parts=new List<string>();if(value.Title.Length>0)parts.Add(value.Title);
        var counts=new List<string>();if(value.TotalBytes!=null)counts.Add($"{Size(value.Bytes)} / {Size(value.TotalBytes.Value)}");
        if(value.TotalFiles!=null)counts.Add(UiText.F($"{value.Files:N0} / {value.TotalFiles.Value:N0}ファイル"));
        if(counts.Count>0)parts.Add(string.Join(" · ",counts));Details=string.Join("\n",parts);File=value.File??"";
        PropertyChanged?.Invoke(this,new(null));
    }
    static string Size(long bytes)=>bytes>=1073741824?UiText.F($"{bytes/1073741824d:N2} GiB"):bytes>=1048576?UiText.F($"{bytes/1048576d:N1} MiB"):bytes>=1024?UiText.F($"{bytes/1024d:N1} KiB"):UiText.F($"{bytes:N0} bytes");
}

public sealed partial class MainWindow
{
    readonly ExpansionProgressState expansionProgressState=new();
    FrameworkElement ExpansionProgressView()
    {
        Binding Bind(string name)=>new(name){Source=expansionProgressState,Mode=BindingMode.OneWay};
        var panel=new StackPanel{Margin=new Thickness(0,6,0,8)};panel.SetBinding(VisibilityProperty,new Binding(nameof(ExpansionProgressState.Visible)){Source=expansionProgressState,Converter=new BooleanToVisibilityConverter()});
        var heading=new TextBlock{FontWeight=FontWeights.SemiBold,TextWrapping=TextWrapping.Wrap};heading.SetBinding(TextBlock.TextProperty,Bind(nameof(ExpansionProgressState.Heading)));panel.Children.Add(heading);
        var bar=new ProgressBar{Height=12,Minimum=0,Maximum=100,Margin=new Thickness(0,4,0,4)};bar.SetBinding(ProgressBar.ValueProperty,Bind(nameof(ExpansionProgressState.Value)));bar.SetBinding(ProgressBar.IsIndeterminateProperty,Bind(nameof(ExpansionProgressState.Indeterminate)));AutomationProperties.SetName(bar,UiText.T("展開・検証の進捗"));panel.Children.Add(bar);
        var details=new TextBlock{FontSize=12,TextWrapping=TextWrapping.Wrap,MaxHeight=54,TextTrimming=TextTrimming.CharacterEllipsis};details.SetBinding(TextBlock.TextProperty,Bind(nameof(ExpansionProgressState.Details)));AutomationProperties.SetName(details,UiText.T("展開・検証の処理件数"));panel.Children.Add(details);
        var file=new TextBlock{FontSize=11,TextTrimming=TextTrimming.CharacterEllipsis};file.SetBinding(TextBlock.TextProperty,Bind(nameof(ExpansionProgressState.File)));file.SetBinding(ToolTipProperty,Bind(nameof(ExpansionProgressState.File)));panel.Children.Add(file);
        return panel;
    }
}
