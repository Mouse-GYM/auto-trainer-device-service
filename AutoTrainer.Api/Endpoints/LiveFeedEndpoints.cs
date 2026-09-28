using AutoTrainer.Api.Contracts;
using AutoTrainer.Api.Options;
using AutoTrainer.Api.Video;

namespace AutoTrainer.Api.Endpoints;

// A file of its own, not part of DeviceEndpoints, so the still-image route can later be deleted without
// touching the live feed.
public static class LiveFeedEndpoints
{
    public static IEndpointRouteBuilder MapLiveFeedEndpoints(this IEndpointRouteBuilder app)
    {
        var feeds = app.MapGroup("/livefeeds").LogRequestsInDevelopment(app).LogClientDisconnects();

        feeds.MapGet("", GetLiveFeeds);
        feeds.MapGet("/{feedId}", GetLiveFeed);

        return app;
    }

    // Disabled reports an empty list rather than an error, so a client can tell "no feeds here" from "broken".
    internal static IResult GetLiveFeeds(LiveFeedRegistry registry, IOptions<WebRtcOptions> options)
    {
        var settings = options.Value;
        IReadOnlyList<LiveFeedDescriptor> feeds = settings.Enabled
            ? registry.All.Select(p => Describe(p, settings)).ToList()
            : [];

        return TypedResults.Ok(feeds);
    }

    internal static IResult GetLiveFeed(string feedId, LiveFeedRegistry registry, IOptions<WebRtcOptions> options)
    {
        var settings = options.Value;
        if (!settings.Enabled || !registry.TryGet(feedId, out var pipeline))
        {
            return TypedResults.NotFound();
        }

        return TypedResults.Ok(Describe(pipeline, settings));
    }

    // Built from exactly one snapshot read, so the fields always describe the same moment. Freshness is
    // recomputed from the source timestamp rather than taken from the pipeline's announced state, which is not
    // maintained while nobody is watching.
    private static LiveFeedDescriptor Describe(LiveFeedPipeline pipeline, WebRtcOptions settings)
    {
        var state = pipeline.Snapshot;

        return new LiveFeedDescriptor(
            pipeline.FeedId,
            pipeline.DisplayName,
            IsAvailable: state.LastSourceFrameUtc is not null,
            IsLive: pipeline.IsFresh(state.LastSourceFrameUtc),
            state.LastSourceFrameUtc,
            state.LastEncodedFrameUtc,
            state.Width,
            state.Height,
            pipeline.ViewerCount,
            settings.MaxViewers);
    }
}
