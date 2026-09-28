using AutoTrainer.Api.Workers;

namespace AutoTrainer.Api.Video;

// Forwards subscriptions rather than re-raising, so it holds no state.
public class DataWatcherFrameSource(DataWatcherService watcher) : ILiveFrameSource
{
    public event Action<string>? FrameReady
    {
        add => watcher.LatestFrameReady += value;
        remove => watcher.LatestFrameReady -= value;
    }
}
