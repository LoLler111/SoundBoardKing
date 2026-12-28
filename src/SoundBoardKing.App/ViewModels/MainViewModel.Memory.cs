using System.Runtime;
using System.Windows.Threading;

namespace SoundBoardKing.App.ViewModels;

public sealed partial class MainViewModel
{
    // After a big window closes: time for its models to be let go (on a background thread), still short
    // enough that Task Manager shows the memory back while one is looking.
    private static readonly TimeSpan TrimDelay = TimeSpan.FromSeconds(3);

    // While sounds or an app play the trim waits; it looks again this often.
    private static readonly TimeSpan TrimRetry = TimeSpan.FromSeconds(10);

    private DispatcherTimer? _trimTimer;

    /// <summary>
    /// Gives back to Windows the memory a closed window used (the editor, the video import, the voices:
    /// hundreds of MB). .NET would keep it until its next full collection, which an idle soundboard may
    /// not reach for hours. Waits until no sound plays: the collection stops the app for a moment, and
    /// the audio with it. Call it on the UI thread; calls close together trim once.
    /// </summary>
    public void TrimMemorySoon()
    {
        _trimTimer ??= CreateTrimTimer();
        _trimTimer.Stop();
        _trimTimer.Interval = TrimDelay;
        _trimTimer.Start();
    }

    private DispatcherTimer CreateTrimTimer()
    {
        var timer = new DispatcherTimer(DispatcherPriority.Background);
        timer.Tick += (_, _) =>
        {
            if (_engine.Current is not null || _engine.IsSendingApp)
            {
                timer.Interval = TrimRetry;
                return;
            }
            timer.Stop();
            // The big buffers (clips, undo copies, model outputs) are on the large object heap, which is
            // only compacted when asked; Aggressive also decommits the freed memory instead of keeping it.
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        };
        return timer;
    }
}
