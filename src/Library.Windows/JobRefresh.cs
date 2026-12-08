using Library.Core;

namespace Library.Windows;

public sealed partial class MainWindow
{
    bool refreshingJobs;
    int importDraftRevision;
    void RefreshJobs()
    {
        string? selectedId=(jobs.SelectedItem as JobRow)?.Id;var rows=catalog.Jobs();refreshingJobs=true;
        try{jobs.ItemsSource=rows;if(selectedId!=null)jobs.SelectedItem=rows.FirstOrDefault(j=>j.Id==selectedId);}
        finally{refreshingJobs=false;}
    }
}
