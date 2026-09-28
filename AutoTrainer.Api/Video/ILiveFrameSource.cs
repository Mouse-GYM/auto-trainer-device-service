namespace AutoTrainer.Api.Video;

public interface ILiveFrameSource
{
    // Path of a PNG known to be fully written. May be raised on any thread; handlers must not block.
    event Action<string>? FrameReady;
}
