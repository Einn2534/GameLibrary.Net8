using System.IO;
using System.Windows;
using System.Windows.Controls;
using Library.Core;

namespace Library.Windows;
public sealed partial class MainWindow
{
    readonly ComboBox importParent=new(){Visibility=Visibility.Collapsed};string? importParentPath;
    readonly ComboBox importRelease=new(){Visibility=Visibility.Collapsed};string? importReleasePath,importReleaseWork;
    void ImportParentControl(Panel parent){Label(parent,UiText.T("複数の確定済み作品がある場合の登録先"),importParent);Label(parent,UiText.T("同じ保管物に複数の版がある場合の配置先"),importRelease);}
    string? ChosenImportRelease(string path)
    {
        try{return importReleasePath!=null&&string.Equals(importReleasePath,Path.GetFullPath(path),StringComparison.OrdinalIgnoreCase)&&((ChosenImportParent(path) is not string parent)||parent==importReleaseWork)&&(importRelease.SelectedItem is Choice choice)?choice.Id:null;}catch(ArgumentException){return null;}
    }
    string? ChosenImportParent(string path)
    {
        try{return importParentPath!=null&&string.Equals(importParentPath,Path.GetFullPath(path),StringComparison.OrdinalIgnoreCase)&&(importParent.SelectedItem is Choice choice)?choice.Id:null;}catch(ArgumentException){return null;}
    }
    void ShowImportParents(ImportAssociationRequiredException e)
    {
        importParentPath=e.InputPath;importParent.ItemsSource=e.Choices.Select(p=>new Choice(p.Id,p.Title+" · "+p.Kind+" · "+p.Id)).ToArray();importParent.SelectedIndex=-1;importParent.Visibility=Visibility.Visible;
    }
    void ShowImportReleases(ReleaseAssociationRequiredException e)
    {
        importReleasePath=e.InputPath;importReleaseWork=e.WorkId;importRelease.ItemsSource=e.Choices.Select(r=>new Choice(r.Id,$"{r.Version} · {r.Platform} · {r.Language} · {r.Edition} · {r.Role} · {r.Id}")).ToArray();importRelease.SelectedIndex=-1;importRelease.Visibility=Visibility.Visible;
    }
}
