using System.IO;
using System.Windows;
using System.Windows.Controls;
using Library.Core;

namespace Library.Windows;

public sealed partial class MainWindow
{
    readonly StackPanel folderPreviewPanel=new();FolderPreview? folderPreview;int folderPreviewRevision=-1;
    void InvalidateFolderPreview()
    {
        folderPreview=null;folderPreviewRevision=-1;folderPreviewPanel.Children.Clear();
    }
    async Task PreviewFolder()
    {
        int navigation=navigationSequence,revision=importDraftRevision;string input=importPath.Text;FolderPreview? result=null;
        if(!await Run(async()=>{result=await new ImportPreview(store).Folder(input,operation!.Token);})||screen!="import"||navigation!=navigationSequence||revision!=importDraftRevision)return;
        folderPreview=result!;folderPreviewRevision=revision;folderPreviewPanel.Children.Clear();folderPreviewPanel.Children.Add(Heading(UiText.T("フォルダー登録のプレビュー")));
        folderPreviewPanel.Children.Add(new TextBlock{Text=UiText.F($"{result!.Title} · {result.ProposedKind}\n動画 {result.VideoCount:N0}本 / 実行ファイル {result.ExecutableCount:N0}本 / 付属ファイル {result.AttachmentCount:N0}件\n{result.FileCount:N0}ファイル · {result.Bytes:N0} bytes\n{UiText.Diagnostic(result.Reason)}"),TextWrapping=TextWrapping.Wrap});
        var list=new ListBox{Height=160,ItemsSource=result.Entries.Take(100).Select(e=>$"{e.Path} · {e.Kind} · {e.Bytes:N0} bytes").ToArray()};folderPreviewPanel.Children.Add(list);
        if(result.Entries.Length>100)folderPreviewPanel.Children.Add(new TextBlock{Text=UiText.T("先頭100件を表示しています。件数と容量は全ファイルです。")});
        folderPreviewPanel.Children.Add(AsyncButton(UiText.T("このプレビューで登録"),()=>RegisterInput(requireFolderPreview:true)));
        status.Text=UiText.T("既定のまとまりを確認し、「このプレビューで登録」を選択してください。登録後も種類・所属を修正できます。");
    }
    async Task RegisterInput(bool requireFolderPreview=false)
    {
        int navigation=navigationSequence,revision=importDraftRevision;string input=importPath.Text;string secret=password.Password;
        string? parent=ChosenImportParent(input),release=ChosenImportRelease(input);FolderPreview? preview=folderPreview;
        if(Directory.Exists(input)&&(!requireFolderPreview||preview==null||folderPreviewRevision!=revision)){await PreviewFolder();return;}
        ImportResult? result=null;
        if(await Run(async()=>
        {
            if(Directory.Exists(input))
            {
                var current=await new ImportPreview(store).Folder(input,operation!.Token);
                if(preview==null||current.Path!=preview.Path||current.StructureStamp!=preview.StructureStamp)throw new IOException(UiText.T("プレビュー後にフォルダー構成が変わりました。「フォルダーをプレビュー」で再確認してください。"));
            }
            result=await importer.Import(input,secret,operation!.Token,parent,release);
        },UiText.T("登録しました。固定IDで保存済みです。"))&&screen=="import"&&navigation==navigationSequence&&revision==importDraftRevision)
        {Navigate("library");await Refresh();await Open(result!.WorkId);}
    }
}
