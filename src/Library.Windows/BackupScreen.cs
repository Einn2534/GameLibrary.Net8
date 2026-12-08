using System.Windows.Controls;
using System.Windows;
using System.IO;
using System.Diagnostics;
using Microsoft.Win32;
using Library.Core;

namespace Library.Windows;

public sealed partial class MainWindow
{
    void BackupControls(Panel parent)
    {
        parent.Children.Add(Heading(UiText.T("新アプリのバックアップ・復旧")));
        parent.Children.Add(new TextBlock { Text = UiText.T("バックアップには整合したDB、同世代の参照ファイル一覧、セーブ世代とキャッシュを含めます。ゲーム・動画・保管アーカイブの原本は参照一覧に記録します。復旧先は別の空フォルダーです。"), TextWrapping = TextWrapping.Wrap });
        var destination = new TextBox { Text = Path.Combine(store.Root, "backups") }; var package = new TextBox(); var restoreRoot = new TextBox { Text = store.Root + "-recovered" }; var result = new TextBlock { TextWrapping = TextWrapping.Wrap }; string? restored = null;
        Label(parent, UiText.T("バックアップ世代を保存するフォルダー"), destination);
        parent.Children.Add(Button(UiText.T("バックアップ先を選択"), () => Pick(destination)));
        parent.Children.Add(AsyncButton(UiText.T("バックアップを作成・検証"), async () =>
        {
            string target = destination.Text; string? created = null;
            if (await Run(async () => { created = await new AppBackup(store).Create(target, operation!.Token); }, UiText.T("DBと同世代の参照一覧・管理ファイルをバックアップしました。"))) { package.Text = created; result.Text = UiText.T("保存した世代：") + created; }
        }));
        Label(parent, UiText.T("復旧するバックアップ世代のフォルダー"), package); parent.Children.Add(Button(UiText.T("バックアップ世代を選択"), () => Pick(package)));
        parent.Children.Add(AsyncButton(UiText.T("選択した世代を検証"), async () =>
        {
            string source = package.Text; BackupPackage? metadata = null;
            if (await Run(async () => { metadata = await AppBackup.ValidatePackage(source, operation!.Token); }, UiText.T("バックアップのDB・ファイル・世代対応を検証しました。"))) result.Text = UiText.F($"取得日時：{metadata!.CreatedUtc}\n含まれるファイル：{metadata.Files.Length:N0}\n元の管理領域：{metadata.SourceRoot}");
        }));
        Label(parent, UiText.T("別の空フォルダーへ復旧"), restoreRoot); parent.Children.Add(Button(UiText.T("復旧先を選択"), () => Pick(restoreRoot)));
        parent.Children.Add(AsyncButton(UiText.T("新しい管理領域へ復旧"), async () =>
        {
            string source = package.Text, target = restoreRoot.Text; string? output = null;
            if (await Run(async () => { output = await new AppBackup(store).Restore(source, target, operation!.Token); }, UiText.T("別の管理領域に復旧しました。参照元と設定を確認してください。"))) { restored = output; result.Text = UiText.T("復旧した管理領域：") + output + UiText.T("\n展開先はこの領域内に分離しました。保管物の原本を確認し、必要な作品を再展開できます。"); }
        }));
        parent.Children.Add(Button(UiText.T("復旧した管理領域を開く"), () =>
        {
            if (restored == null) { status.Text = UiText.T("先にバックアップから新しい管理領域へ復旧してください。"); return; }
            try { var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false }; start.ArgumentList.Add("--data-root"); start.ArgumentList.Add(restored); Process.Start(start); }
            catch (Exception e) { Failure(e); }
        }));
        parent.Children.Add(result);
        void Pick(TextBox field) { var dialog = new OpenFolderDialog(); if (dialog.ShowDialog(this) == true) field.Text = dialog.FolderName; }
    }

    async Task RecoverStartup()
    {
        startupRecoveryError=null;retryStartupRecovery.Visibility=Visibility.Collapsed;
        try { await Task.Run(async () => { await new Saves(store).Recover(lifetime.Token); await importer.Recover(lifetime.Token); await new Storage(store).Recover(lifetime.Token); await new AppBackup(store).Recover(lifetime.Token); await new MediaAnalysis(store).Recover(lifetime.Token);await new WorkMetadata(store).Recover(lifetime.Token);await new Downloads(store).Recover(lifetime.Token);await new DownloadPipeline(store).Recover(lifetime.Token);await new ReleaseManagement(store).Recover(lifetime.Token); }, lifetime.Token); }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception e) { startupRecoveryError=e;retryStartupRecovery.Visibility=Visibility.Visible;Failure(e); }
    }
}
