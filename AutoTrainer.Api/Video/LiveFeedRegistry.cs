using System.Diagnostics.CodeAnalysis;
using AutoTrainer.Api.Options;
using AutoTrainer.Api.Workers;

namespace AutoTrainer.Api.Video;

public sealed class LiveFeedRegistry : IDisposable
{
    public const string CageFeedId = "cage";

    private readonly Dictionary<string, LiveFeedPipeline> _feeds;

    // The registry and DataWatcherFrameSource are the only video code that names DataWatcherService; each
    // pipeline only ever sees the ILiveFrameSource it is given.
    public LiveFeedRegistry(DataWatcherService watcher, IOptions<WebRtcOptions> options,
        ILogger<LiveFeedPipeline> pipelineLogger)
        : this([
            new LiveFeedPipeline(CageFeedId, "Cage camera", new DataWatcherFrameSource(watcher), options.Value,
                TimeProvider.System, pipelineLogger)
        ])
    {
    }

    internal LiveFeedRegistry(IEnumerable<LiveFeedPipeline> pipelines)
    {
        _feeds = pipelines.ToDictionary(p => p.FeedId);
    }

    public IReadOnlyCollection<LiveFeedPipeline> All => _feeds.Values;

    public bool TryGet(string feedId, [NotNullWhen(true)] out LiveFeedPipeline? pipeline) =>
        _feeds.TryGetValue(feedId, out pipeline);

    public void Dispose()
    {
        foreach (var pipeline in _feeds.Values)
        {
            pipeline.Dispose();
        }
    }
}
