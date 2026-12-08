using System.Windows.Threading;

namespace Library.Windows;

// Keep at most one pending value; never enqueue one Dispatcher operation per network chunk.
internal sealed class LatestProgress<T>:IProgress<T>,IDisposable
{
    readonly object gate=new();
    readonly DispatcherTimer timer;
    readonly Action<T> apply;
    T? latest;
    bool pending,disposed;
    internal LatestProgress(Action<T> apply)
    {
        this.apply=apply;
        timer=new DispatcherTimer(DispatcherPriority.Background){Interval=TimeSpan.FromMilliseconds(200)};
        timer.Tick+=Tick;timer.Start();
    }
    public void Report(T value){lock(gate){if(disposed)return;latest=value;pending=true;}}
    void Tick(object? sender,EventArgs e)
    {
        T value;lock(gate){if(disposed||!pending)return;value=latest!;latest=default;pending=false;}
        apply(value);
    }
    internal void Flush()=>Tick(null,EventArgs.Empty);
    public void Dispose()
    {
        timer.Stop();timer.Tick-=Tick;
        lock(gate){disposed=true;pending=false;latest=default;}
    }
}
