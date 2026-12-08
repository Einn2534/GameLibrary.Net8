using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Media;
using Library.Core;

namespace Library.Windows;

public sealed partial class MainWindow
{
    readonly ComboBox bulkTag = new(){IsEditable=true};
    record CandidateChoice(IdentityCandidate Candidate)
    {
        public override string ToString() => Candidate.LeftTitle + " ↔ " + Candidate.RightTitle + "\n" + UiText.Diagnostic(Candidate.Reason);
    }
    record DecisionChoice(DecisionRow Decision, string LeftTitle, string RightTitle)
    {
        public override string ToString() => (Decision.Active ? UiText.T("確定中") : UiText.T("取り消し済み")) + " · " + (Decision.Decision == "same" ? UiText.T("同じ作品") : UiText.T("別作品")) + " · " + LeftTitle + " / " + RightTitle + "\n" + Decision.Evidence;
    }

    void ReviewScreen()
    {
        var identity = new Identity(store);
        content.Children.Add(Heading(UiText.T("作品の対応を確認")));
        content.Children.Add(new TextBlock { Text = UiText.T("タイトル・外部ID・内容の一致は候補です。左右の版・保管物を確認して確定します。ファイルとセーブは変更しません。"), TextWrapping = TextWrapping.Wrap });
        var layout = new Grid(); layout.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); layout.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        var leftPanel = new StackPanel { Margin = new Thickness(0, 10, 12, 0) }; var rightPanel = new StackPanel { Margin = new Thickness(12, 10, 0, 0) };
        layout.Children.Add(leftPanel); Grid.SetColumn(rightPanel, 1); layout.Children.Add(rightPanel); content.Children.Add(layout);
        var leftSearch = new TextBox(); var rightSearch = new TextBox(); var left = new ComboBox { DisplayMemberPath = "Title" }; var right = new ComboBox { DisplayMemberPath = "Title" };
        Label(leftPanel, UiText.T("左の作品名で検索"), leftSearch); Label(leftPanel, UiText.T("まとめる元の作品"), left); Label(rightPanel, UiText.T("右の作品名で検索"), rightSearch); Label(rightPanel, UiText.T("まとめる先の作品"), right);
        var leftSummary = new TextBlock { TextWrapping = TextWrapping.Wrap }; var rightSummary = new TextBlock { TextWrapping = TextWrapping.Wrap };
        leftPanel.Children.Add(leftSummary); rightPanel.Children.Add(rightSummary);
        var candidates = new ListBox { Height = 110 }; var history = new ListBox { Height = 110 };
        var reason = new TextBox { Text = UiText.T("利用者が版・保管物を比較して確定"), TextWrapping = TextWrapping.Wrap };
        int leftSequence = 0, rightSequence = 0;
        async Task LoadChoices(TextBox input, ComboBox box, bool isLeft)
        {
            int seq = isLeft ? ++leftSequence : ++rightSequence; string query = input.Text;
            var result = await Task.Run(() => catalog.Search(new(Text: query, PageSize: 100)));
            if (seq != (isLeft ? leftSequence : rightSequence)) return;
            box.ItemsSource = result.Items;
        }
        async Task Summarize(ComboBox box, TextBlock summary)
        {
            if (box.SelectedItem is not WorkRow w) { summary.Text = UiText.T("比較する作品を選択してください。"); return; }
            var d = await Task.Run(() => catalog.Detail(w.Id));
            if ((box.SelectedItem as WorkRow)?.Id != w.Id) return;
            summary.Text = d.Work.Title + " · " + d.Work.Kind + "\n" + string.Join(" / ", d.Work.Tags) + "\n" + string.Join('\n', d.Releases.Select(r => $"{r.Platform} · {r.Version} · {r.Language} · {r.Edition} · {r.Role}")) + UiText.T("\n動画 ") + d.Media.Length + UiText.T("本\n") + string.Join('\n', d.Artifacts.Select(a => $"{a.Bytes:N0} bytes · {a.Format}\n" + string.Join('\n', a.Locations)));
        }
        async Task Reload()
        {
            var state = await Task.Run(() => (Candidates: identity.Candidates(), History: identity.History()));
            candidates.ItemsSource = state.Candidates.Select(x => new CandidateChoice(x)).ToArray();
            var names = await Task.Run(() =>
            {
                var map = new Dictionary<string, string>(); using var c = store.Open();
                foreach (string id in state.History.SelectMany(x => new[] { x.LeftId, x.RightId }).Distinct()) map[id] = Store.Scalar(c, "SELECT title FROM Work WHERE id=$id", null, ("$id", id)) as string ?? id;
                return map;
            });
            history.ItemsSource = state.History.Select(x => new DecisionChoice(x, names[x.LeftId], names[x.RightId])).ToArray();
            await LoadChoices(leftSearch, left, true); await LoadChoices(rightSearch, right, false);
        }
        leftSearch.TextChanged += async (_, _) => { try { await LoadChoices(leftSearch, left, true); } catch (Exception e) { Failure(e); } };
        rightSearch.TextChanged += async (_, _) => { try { await LoadChoices(rightSearch, right, false); } catch (Exception e) { Failure(e); } };
        left.SelectionChanged += async (_, _) => { try { await Summarize(left, leftSummary); } catch (Exception e) { Failure(e); } };
        right.SelectionChanged += async (_, _) => { try { await Summarize(right, rightSummary); } catch (Exception e) { Failure(e); } };
        candidates.SelectionChanged += (_, _) =>
        {
            if (candidates.SelectedItem is not CandidateChoice item) return;
            foreach (var (box, id) in new[] { (left, item.Candidate.LeftId), (right, item.Candidate.RightId) })
            {
                var choices = ((IEnumerable<WorkRow>?)box.ItemsSource ?? []).ToList();
                if (!choices.Any(x => x.Id == id)) choices.Add(new WorkRow(id, id == item.Candidate.LeftId ? item.Candidate.LeftTitle : item.Candidate.RightTitle, "unknown", "", 0, 0, "", [], "", ""));
                box.ItemsSource = choices; box.SelectedItem = choices.Single(x => x.Id == id);
            }
        };
        Label(content, UiText.T("判断の根拠"), reason);
        var actions = new WrapPanel();
        foreach (var (label, merge) in new[] { (UiText.T("左を右の作品へまとめる"), true), (UiText.T("別作品として確定"), false) })
            actions.Children.Add(AsyncButton(label, async () =>
            {
                if (left.SelectedItem is not WorkRow a || right.SelectedItem is not WorkRow b) { status.Text = UiText.T("左右の作品を選択してください。"); return; }
                string evidence = reason.Text;
                if (await Run(() => { if (merge) identity.Merge(a.Id, b.Id, evidence); else identity.DecideDifferent(a.Id, b.Id, evidence); return Task.CompletedTask; }, UiText.T("判断を保存しました。"))) await Reload();
            }));
        actions.Children.Add(Button(UiText.T("後で確認"), () => { candidates.SelectedItem = null; status.Text = UiText.T("未確定のまま保持しています。"); }));
        content.Children.Add(actions); content.Children.Add(Heading(UiText.T("要確認の候補（最大200組）"))); content.Children.Add(candidates);
        content.Children.Add(Heading(UiText.T("判断履歴"))); content.Children.Add(history);
        content.Children.Add(AsyncButton(UiText.T("選択した判断を取り消す"), async () =>
        {
            if (history.SelectedItem is not DecisionChoice h || !h.Decision.Active) { status.Text = UiText.T("確定中の判断を選択してください。"); return; }
            if (await Run(() => { identity.Undo(h.Decision.Id); return Task.CompletedTask; }, UiText.T("判断を取り消しました。固定IDは保持しています。"))) await Reload();
        }));
        _ = Initial();
        async Task Initial() { try { await Reload(); } catch (Exception e) { Failure(e); } }
    }

    void TagsScreen()
    {
        var service = new Tags(store); var dictionary = new ListView { Height = 240, DisplayMemberPath = "Name" }; var destination = new ComboBox { DisplayMemberPath = "Name" }; var name = new TextBox(); var alias = new TextBox(); var impact = new TextBlock();
        content.Children.Add(Heading(UiText.T("タグ辞書"))); content.Children.Add(new TextBlock { Text = UiText.T("改名ではタグIDを保持します。統合後も元のIDと除外設定を保存します。"), TextWrapping = TextWrapping.Wrap });
        Label(content, UiText.T("編集するタグ"), dictionary); content.Children.Add(impact); Label(content, UiText.T("新しいタグ名"), name); Label(content, UiText.T("明示的な別名"), alias); Label(content, UiText.T("統合先のタグ"), destination);
        void Reload() { var tags = catalog.TagDictionary(); dictionary.ItemsSource = tags; destination.ItemsSource = tags; }
        dictionary.SelectionChanged += (_, _) => { if (dictionary.SelectedItem is TagRow t) { name.Text = t.Name; impact.Text = UiText.F($"現在の有効な参照先：{t.Count:N0}件"); } };
        var actions = new WrapPanel();
        actions.Children.Add(AsyncButton(UiText.T("名称を保存"), async () => { if (dictionary.SelectedItem is not TagRow t) return; string draft = name.Text; if (await Run(() => { service.Rename(t.Id, draft); return Task.CompletedTask; }, UiText.T("タグ名を保存しました。"))) Reload(); }));
        actions.Children.Add(AsyncButton(UiText.T("別名を登録"), async () => { if (dictionary.SelectedItem is not TagRow t) return; string draft = alias.Text; if (await Run(() => { service.AddAlias(t.Id, draft); return Task.CompletedTask; }, UiText.T("別名を保存しました。"))) { if(alias.Text==draft)alias.Text = ""; Reload(); } }));
        actions.Children.Add(AsyncButton(UiText.T("選択タグを統合先へまとめる"), async () => { if (dictionary.SelectedItem is not TagRow source || destination.SelectedItem is not TagRow target) { status.Text = UiText.T("元のタグと統合先を選択してください。"); return; } if (await Run(() => { service.Merge(source.Id, target.Id); return Task.CompletedTask; }, UiText.T("タグを統合しました。元のIDと除外設定を保持しています。"))) Reload(); }));
        content.Children.Add(actions); Reload();
    }

    void BulkWorkActions(Panel panel)
    {
        var row = new WrapPanel(); bulkTag.Width = 160;TagCandidates(bulkTag);AutomationProperties.SetName(bulkTag, UiText.T("選択作品へ一括編集するタグ")); row.Children.Add(bulkTag);
        foreach (var (label, action) in new[] { (UiText.T("選択作品にタグを追加"), "add"), (UiText.T("選択作品でタグを非表示"), "exclude"), (UiText.T("選択作品の上書きを解除"), "clear") })
            row.Children.Add(AsyncButton(label, async () =>
            {
                var ids = works.SelectedItems.Cast<WorkRow>().Select(x => x.Id).ToArray(); string draft = bulkTag.Text;
                if (ids.Length == 0) { status.Text = UiText.T("一覧で作品を選択してください。Ctrl/Shiftで複数選択できます。"); return; }
                if (await Run(() => { catalog.SetTag("work", ids, draft, action); return Task.CompletedTask; }, UiText.F($"{ids.Length}作品のタグを保存しました。"))) { if(bulkTag.Text==draft)bulkTag.Text = ""; if(selected!=null)await ReopenAfterOperation(selected.Work.Id);await Refresh(); }
            }));
        panel.Children.Add(row);
    }

    void CollectionActions(Panel panel, WorkDetail d)
    {
        var title = new TextBox { Text = d.Work.Title + UiText.T(" — 分割") };
        Label(panel, UiText.T("選択した動画の新しい動画集名"), title);
        panel.Children.Add(AsyncButton(UiText.T("選択動画を別の動画集へ分割"), async () =>
        {
            var ids = media.SelectedItems.Cast<MediaRow>().Select(m => m.Id).ToArray(); string draft = title.Text; string? destination = null;
            if (ids.Length == 0) { status.Text = UiText.T("分割する動画を選択してください。Ctrl/Shiftで複数選択できます。"); return; }
            if (await Run(() => { destination = new Identity(store).SplitVideos(d.Work.Id, ids, draft); return Task.CompletedTask; }, UiText.T("動画集を分割しました。動画ID・タグ・出自は保存済みです。"))) { await ReopenAfterOperation(d.Work.Id,destination:destination!);await Refresh(); }
        }));
    }

    void ReleaseEditors(Panel panel, WorkDetail d)
    {
        PreferredReleaseSummary(panel,d);
        foreach (var release in d.Releases)
        {
            var editor = new StackPanel(); var version = new TextBox { Text = release.Version }; var platform = new TextBox { Text = release.Platform }; var language = new TextBox { Text = release.Language }; var edition = new TextBox { Text = release.Edition }; var role = new ComboBox { ItemsSource = new[] { "base", "patch", "trial", "dlc" }, SelectedItem = release.Role }; var splitTitle = new TextBox { Text = d.Work.Title + UiText.T(" — 別作品") };
            Label(editor, UiText.T("版の元表記"), version); Label(editor, UiText.T("プラットフォーム"), platform); Label(editor, UiText.T("言語"), language); Label(editor, UiText.T("エディション"), edition); Label(editor, UiText.T("配布物の役割"), role);
            editor.Children.Add(new TextBlock { Text = UiText.T("同じ版番号でも保管物は別に保持します。セーブの互換性は別途確定します。"), TextWrapping = TextWrapping.Wrap, FontSize = 11 });
            ReleaseUpdateControls(editor,d,release);
            editor.Children.Add(AsyncButton(UiText.T("版の情報を保存"), async () =>
            {
                var values = new[] { version.Text, platform.Text, language.Text, edition.Text, role.SelectedItem as string ?? "" };
                if (await Run(() => { new Identity(store).EditRelease(release.Id, values[0], values[1], values[2], values[3], values[4]); return Task.CompletedTask; }, UiText.T("版の情報を保存しました。"))) await ReopenAfterOperation(d.Work.Id);
            }));
            Label(editor, UiText.T("この版を分割する作品名"), splitTitle);
            editor.Children.Add(AsyncButton(UiText.T("この版を別作品へ分割"), async () =>
            {
                string draft = splitTitle.Text; string? target = null;
                if (await Run(() => { target = new Identity(store).SplitReleases(d.Work.Id, [release.Id], draft); return Task.CompletedTask; }, UiText.T("版とインストールのIDを保持して分割しました。"))) { await ReopenAfterOperation(d.Work.Id,destination:target!);await Refresh(); }
            }));
            panel.Children.Add(new Expander { Header = UiText.F($"版：{release.Platform} {release.Version} {release.Role}"), Content = editor });
        }
    }
}
