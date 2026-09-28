using AutoTrainer.Api.Contracts;
using AutoTrainer.Api.Endpoints;
using AutoTrainer.Api.Options;
using AutoTrainer.Api.Tests.Video;
using AutoTrainer.Api.Video;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;
using Xunit;
using static AutoTrainer.Api.Tests.Video.LiveFeedTest;

namespace AutoTrainer.Api.Tests.Endpoints;

public class LiveFeedEndpointTests
{
    private sealed record Rig(LiveFeedRegistry Registry, LiveFeedPipeline Pipeline, FakeFrameSource Source,
        WebRtcOptions Options) : IDisposable
    {
        public void Dispose() => Registry.Dispose();
    }

    private static Rig Build(bool enabled = true, IVideoFrameDecoder? decoder = null)
    {
        var options = new WebRtcOptions { Enabled = enabled, MaxViewers = 5 };
        var source = new FakeFrameSource();
        var pipeline = new LiveFeedPipeline(LiveFeedRegistry.CageFeedId, "Cage camera", source,
            decoder ?? new FakeDecoder(), options, new ManualTimeProvider(), NullLogger<LiveFeedPipeline>.Instance);

        return new Rig(new LiveFeedRegistry([pipeline]), pipeline, source, options);
    }

    private static LiveFeedDescriptor GetCage(Rig rig)
    {
        var result = LiveFeedEndpoints.GetLiveFeed("cage", rig.Registry,
            Microsoft.Extensions.Options.Options.Create(rig.Options));
        return Assert.IsType<Ok<LiveFeedDescriptor>>(result).Value!;
    }

    [Fact]
    public void GetLiveFeeds_Enabled_ReturnsCageFeed()
    {
        using var rig = Build();

        var result = LiveFeedEndpoints.GetLiveFeeds(rig.Registry,
            Microsoft.Extensions.Options.Options.Create(rig.Options));

        var feed = Assert.Single(Assert.IsType<Ok<IReadOnlyList<LiveFeedDescriptor>>>(result).Value!);
        Assert.Equal("cage", feed.FeedId);
        Assert.Equal("Cage camera", feed.DisplayName);
        Assert.Equal(5, feed.MaxViewers);
    }

    [Fact]
    public void GetLiveFeeds_Disabled_ReturnsEmptyList()
    {
        using var rig = Build(enabled: false);

        var result = LiveFeedEndpoints.GetLiveFeeds(rig.Registry,
            Microsoft.Extensions.Options.Options.Create(rig.Options));

        Assert.Empty(Assert.IsType<Ok<IReadOnlyList<LiveFeedDescriptor>>>(result).Value!);
    }

    [Fact]
    public void GetLiveFeed_Disabled_Returns404()
    {
        using var rig = Build(enabled: false);

        var result = LiveFeedEndpoints.GetLiveFeed("cage", rig.Registry,
            Microsoft.Extensions.Options.Options.Create(rig.Options));

        Assert.IsType<NotFound>(result);
    }

    [Fact]
    public void GetLiveFeed_UnknownId_Returns404()
    {
        using var rig = Build();

        var result = LiveFeedEndpoints.GetLiveFeed("side", rig.Registry,
            Microsoft.Extensions.Options.Options.Create(rig.Options));

        Assert.IsType<NotFound>(result);
    }

    // The catch-22 guard: nothing is decoded until someone watches, yet the feed must already be reportable
    // as worth connecting to.
    [Fact]
    public void GetLiveFeed_BeforeFirstSubscriber_ReportsAvailable()
    {
        using var rig = Build();
        rig.Source.Raise("a.png");

        var feed = GetCage(rig);

        Assert.True(feed.IsAvailable);
        Assert.True(feed.IsLive);
        Assert.Equal(0, feed.ViewerCount);
    }

    [Fact]
    public void GetLiveFeed_NoFrameEverSeen_ReportsUnavailable()
    {
        using var rig = Build();

        var feed = GetCage(rig);

        Assert.False(feed.IsAvailable);
        Assert.False(feed.IsLive);
        Assert.Null(feed.LastSourceFrameUtc);
    }

    [Fact]
    public void GetLiveFeed_BeforeFirstEncode_ReportsNullDimensions()
    {
        using var rig = Build();
        rig.Source.Raise("a.png");

        var feed = GetCage(rig);

        Assert.Null(feed.Width);
        Assert.Null(feed.Height);
        Assert.Null(feed.LastEncodedFrameUtc);
    }

    // The real Skia decode path: a 100x60 image is padded, not scaled, to the next multiples of 16.
    [Fact]
    public void GetLiveFeed_AfterEncode_ReportsPaddedDimensions()
    {
        var path = FramePaddingTests.WritePng(100, 60, SKColors.Green);
        try
        {
            using var rig = Build(decoder: new SkiaFrameDecoder(1));
            var peer = new FakePeer();
            rig.Pipeline.AddSubscriber("s1", peer);

            Deliver(rig.Pipeline, rig.Source, peer, path);
            var feed = GetCage(rig);

            Assert.Equal(112, feed.Width);
            Assert.Equal(64, feed.Height);
            Assert.NotNull(feed.LastEncodedFrameUtc);
            Assert.Equal(1, feed.ViewerCount);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
