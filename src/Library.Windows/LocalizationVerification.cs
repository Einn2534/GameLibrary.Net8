using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Library.Windows;

public sealed partial class MainWindow
{
    async Task<bool> VerifyLocalization()
    {
        var observations=new List<object>();
        try
        {
            if(UiText.Language!="en"||store.GetSettings().Language!="en"||Title!="GameLibrary — Native")throw new InvalidDataException("English must load from persisted settings before controls are constructed.");
            foreach(var(key,value) in UiText.Catalog.Concat(UiText.DiagnosticCatalog))
            {
                if(string.IsNullOrWhiteSpace(value))throw new InvalidDataException("Empty English translation.");
                if(CompositeFormat.Parse(key).MinimumArgumentCount!=CompositeFormat.Parse(value).MinimumArgumentCount)throw new InvalidDataException("Translation format arguments differ.");
                string[] Arguments(string s)=>Regex.Matches(s,@"(?<!\{)\{(\d+)(?:[,}:])").Select(m=>m.Groups[1].Value).Order().ToArray();
                if(!Arguments(key).SequenceEqual(Arguments(value)))throw new InvalidDataException("Translation changed interpolation argument multiplicity.");
            }
            if(UiText.F($"{1234:N0}作品 · {2}ページ")!="1,234 works · page 2"||UiText.MediaSummary("10本 · 一致2本")!="10 videos · 2 matched")throw new InvalidDataException("English result counts are incorrect.");
            if(!await VerifyDrafts())throw new InvalidDataException("English controls did not complete the fixed-ID save and filter tests.");
            if(await Run(()=>{catalog.Detail("unknown-work-id");return Task.CompletedTask;})||status.Text!="Failed: The work does not exist.")throw new InvalidDataException("An actual missing-work error did not display in English.");
            if(UiText.Diagnostic("ツール終了コード 9: 原文のstderr\nC:\\日本語\\x.dat")!="Tool exit code 9: 原文のstderr\nC:\\日本語\\x.dat"||UiText.Diagnostic("日付不明の42記事は期間内と確認できず保留しています。")!="42 articles with unknown dates cannot be confirmed within the range and are on hold."||UiText.Diagnostic("内容の検証に失敗しました: C:\\日本語\\x.dat")!="Content verification failed: C:\\日本語\\x.dat")throw new InvalidDataException("Diagnostic translation changed arguments, paths or original tool output.");
            string original="名前・{0}・Tag";if(UiText.Diagnostic(original)!=original||UiText.Diagnostic(null)!=null)throw new InvalidDataException("Unknown diagnostic data changed.");
            IEnumerable<DependencyObject> Walk(DependencyObject root)
            {
                yield return root;foreach(var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())foreach(var descendant in Walk(child))yield return descendant;
            }
            foreach(string id in new[]{"library","media","import","downloads","storage","review","tags","settings"})
            {
                Navigate(id);await Dispatcher.InvokeAsync(()=>{},DispatcherPriority.ContextIdle);
                observations.Add(new{screen=id,buttons=Walk(content).OfType<Button>().Select(b=>b.Content as string).Where(s=>s!=null).ToArray(),labels=Walk(content).OfType<TextBlock>().Select(b=>b.Text).ToArray()});
            }
            var language=Walk(content).OfType<ComboBox>().Single(c=>AutomationProperties.GetName(c)=="Display language (applies at next launch)");
            var save=Walk(content).OfType<Button>().Single(b=>b.Content as string=="Save settings");
            foreach(string selectedLanguage in new[]{"ja","en"})
            {
                language.SelectedItem=language.Items.Cast<Choice>().Single(c=>c.Id==selectedLanguage);save.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));await Dispatcher.InvokeAsync(()=>{},DispatcherPriority.ContextIdle);
                if(store.GetSettings().Language!=selectedLanguage||UiText.Language!="en"||operation!=null||status.Text!="Saved settings. The display language applies at next launch.")throw new InvalidDataException("Language setting was not saved through the actual action or incorrectly changed existing controls.");
            }
            using var db=store.Open();if((string?)Library.Core.Store.Scalar(db,"PRAGMA integrity_check")!="ok"||Library.Core.Store.Read(db,"PRAGMA foreign_key_check",r=>r.GetValue(0)).Count!=0)throw new InvalidDataException("Localization changed DB integrity.");
            using var controlled=JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(store.Root,"native-draft-verification.json")));
            await File.WriteAllTextAsync(Path.Combine(store.Root,"native-localization-verification.json"),JsonSerializer.Serialize(new{passed=true,languageLoadedFromDb="en",catalogEntries=UiText.Catalog.Count,diagnosticEntries=UiText.DiagnosticCatalog.Count,diagnosticArgumentsAndPathsPreserved=true,realMissingWorkErrorEnglish=true,controlledSaveTests=controlled.RootElement.GetProperty("results").GetArrayLength(),savedLanguages=new[]{"ja","en"},observations,scope="Programmatic actual WPF controls, persistence and fixed-ID save tests. Physical input, layout screenshots and SDK-free separate Windows remain independent."},new JsonSerializerOptions{WriteIndented=true}));return true;
        }
        catch(Exception e){await File.WriteAllTextAsync(Path.Combine(store.Root,"native-localization-verification-error.txt"),e.ToString());Failure(e);return false;}
    }
}
