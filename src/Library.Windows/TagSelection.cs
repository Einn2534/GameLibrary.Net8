using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using Library.Core;

namespace Library.Windows;

public sealed partial class MainWindow
{
    sealed class TagSelection:StackPanel
    {
        readonly ComboBox candidate=new(){IsEditable=true,MinWidth=180};readonly WrapPanel chips=new();readonly List<string> names=[];readonly Action changed;readonly Action<Exception> failed;
        public string[] Names=>names.ToArray();
        public TagSelection(Func<string[]> dictionary,Action changed,Action<Exception> failed)
        {
            this.changed=changed;this.failed=failed;var input=new WrapPanel();input.Children.Add(candidate);var add=new Button{Content=UiText.T("条件へ追加")};input.Children.Add(add);Children.Add(input);Children.Add(chips);
            AutomationProperties.SetName(candidate,UiText.T("絞り込みタグの候補"));candidate.DropDownOpened+=(_,_)=>{string draft=candidate.Text;candidate.ItemsSource=dictionary();candidate.Text=draft;};candidate.ItemsSource=dictionary();
            add.Click+=(_,_)=>{try{Add(candidate.Text);candidate.Text="";}catch(Exception e){failed(e);}};
        }
        public void Add(string name)
        {
            name=name.Trim();if(name.Length is 0 or >100)throw new ArgumentException(UiText.T("タグ名は1〜100文字です。"));if(names.Any(n=>Catalog.NormalizeTag(n)==Catalog.NormalizeTag(name)))return;names.Add(name);Render();changed();
        }
        public void Clear(){names.Clear();Render();changed();}
        void Render()
        {
            chips.Children.Clear();foreach(string name in names){var chip=new Button{Content=name+" ×",Margin=new Thickness(0,3,5,3)};AutomationProperties.SetName(chip,UiText.T("条件から外す：")+name);chip.Click+=(_,_)=>{names.Remove(name);Render();changed();};chips.Children.Add(chip);}
        }
    }
    TagSelection? workPositiveTags,workNegativeTags,mediaPositiveTags,mediaNegativeTags;
    TagSelection TagFilters()=>new(()=>catalog.TagDictionary().Select(t=>t.Name).ToArray(),Schedule,Failure);
    static string[] SelectedTags(TagSelection? selection,TextBox benchmarkInput)=>selection?.Names.Concat(TagNames(benchmarkInput.Text)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()??TagNames(benchmarkInput.Text);
    void TagCandidates(ComboBox box)
    {
        box.IsEditable=true;box.IsTextSearchEnabled=true;box.ItemsSource=catalog.TagDictionary().Select(t=>t.Name).ToArray();box.DropDownOpened+=(_,_)=>{string draft=box.Text;box.ItemsSource=catalog.TagDictionary().Select(t=>t.Name).ToArray();box.Text=draft;};
    }
}
