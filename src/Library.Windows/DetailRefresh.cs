using System.Windows.Controls.Primitives;
using System.Windows;

namespace Library.Windows;

public sealed partial class MainWindow
{
    int navigationSequence, detailRevision;
    record DetailStamp(int Navigation,int Sequence,int Revision,string? Work);
    DetailStamp? operationDetail;Func<Task>? detailRefreshBarrier;

    void TrackDetailChanges()
    {
        detail.AddHandler(System.Windows.Controls.TextBox.TextChangedEvent,new System.Windows.Controls.TextChangedEventHandler((_,_)=>detailRevision++));
        detail.AddHandler(Selector.SelectionChangedEvent,new System.Windows.Controls.SelectionChangedEventHandler((_,_)=>detailRevision++));
        detail.AddHandler(System.Windows.Controls.PasswordBox.PasswordChangedEvent,new RoutedEventHandler((_,_)=>detailRevision++));
        detail.AddHandler(ToggleButton.CheckedEvent,new RoutedEventHandler((_,_)=>detailRevision++));
        detail.AddHandler(ToggleButton.UncheckedEvent,new RoutedEventHandler((_,_)=>detailRevision++));
        detail.AddHandler(ToggleButton.IndeterminateEvent,new RoutedEventHandler((_,_)=>detailRevision++));
    }
    DetailStamp CurrentDetail()=>new(navigationSequence,detailSequence,detailRevision,selected?.Work.Id);
    bool SameOperationDetail(string work)=>screen=="library"&&operationDetail==CurrentDetail()&&selected?.Work.Id==work;
    async Task ReopenAfterOperation(string work,Action? update=null,string? destination=null)
    {
        if(!SameOperationDetail(work))return;
        update?.Invoke();
        await Open(destination??work,preserveDraft:true);
    }
}
