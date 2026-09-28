using AutoTrainer.Api.Contracts;
using AutoTrainer.Api.Options;
using AutoTrainer.Api.Video;
using Xunit;
using static AutoTrainer.Api.Tests.Video.LiveFeedTest;

namespace AutoTrainer.Api.Tests.Video;

public class LiveFeedPipelineTests
{
    private sealed record Rig(RecordingPipeline Pipeline, FakeFrameSource Source, FakeDecoder Decoder,
        ManualTimeProvider Time, List<LiveFeedStatusDto> Statuses) : IDisposable
    {
        public void Dispose() => Pipeline.Dispose();
    }

    private static Rig Build(Action<WebRtcOptions>? configure = null, string feedId = "test")
    {
        var options = new WebRtcOptions();
        configure?.Invoke(options);

        var source = new FakeFrameSource();
        var decoder = new FakeDecoder();
        var time = new ManualTimeProvider();
        var pipeline = new RecordingPipeline(feedId, source, decoder, options, time);

        var statuses = new List<LiveFeedStatusDto>();
        pipeline.StatusChanged += s => { lock (statuses) { statuses.Add(s); } };

        return new Rig(pipeline, source, decoder, time, statuses);
    }

    private static FakePeer Subscribe(Rig rig, string sessionId = "s1")
    {
        var peer = new FakePeer();
        rig.Pipeline.AddSubscriber(sessionId, peer);
        return peer;
    }

    [Fact]
    public void OnFrame_NoSubscribers_DoesNotDecode()
    {
        using var rig = Build();

        rig.Source.Raise("a.png");
        rig.Source.Raise("b.png");

        Assert.Equal(0, rig.Decoder.DecodeCount);
        Assert.False(rig.Pipeline.EncodeInFlight);
    }

    [Fact]
    public void OnFrame_NoSubscribers_StillUpdatesSourceTimestamp()
    {
        using var rig = Build();

        rig.Source.Raise("a.png");

        Assert.Equal(rig.Time.GetUtcNow(), rig.Pipeline.Snapshot.LastSourceFrameUtc);
        Assert.Null(rig.Pipeline.Snapshot.LastEncodedFrameUtc);
    }

    [Fact]
    public void OnFrame_EncodeInFlight_DropsFrame()
    {
        using var rig = Build();
        var peer = Subscribe(rig);
        rig.Decoder.Block = new ManualResetEventSlim(false);

        rig.Source.Raise("a.png");
        Assert.True(rig.Decoder.Entered.Wait(TimeSpan.FromSeconds(10)));
        rig.Source.Raise("b.png");
        rig.Decoder.Block.Set();

        peer.NextFrame();
        WaitUntilIdle(rig.Pipeline);

        Assert.Equal(1, rig.Decoder.DecodeCount);
        Assert.Equal(0, peer.PendingFrameCount);
    }

    [Fact]
    public void OnFrame_TwoPipelines_FrameReachesOnlyItsOwnFeed()
    {
        using var a = Build(feedId: "a");
        using var b = Build(feedId: "b");
        var peerA = Subscribe(a);
        var peerB = Subscribe(b);

        Deliver(a.Pipeline, a.Source, peerA);

        Assert.Equal(1, a.Decoder.DecodeCount);
        Assert.NotNull(a.Pipeline.Snapshot.LastSourceFrameUtc);
        Assert.NotNull(a.Pipeline.Snapshot.LastEncodedFrameUtc);

        Assert.Equal(0, b.Decoder.DecodeCount);
        Assert.Null(b.Pipeline.Snapshot.LastSourceFrameUtc);
        Assert.Equal(0, peerB.PendingFrameCount);
    }

    [Fact]
    public void Dispose_UnsubscribesFromItsSource()
    {
        var rig = Build();
        Assert.Equal(1, rig.Source.SubscriberCount);

        rig.Dispose();

        Assert.Equal(0, rig.Source.SubscriberCount);
    }

    [Fact]
    public void OnFrame_DecodeFails_SkipsFrameAndContinues()
    {
        using var rig = Build();
        var peer = Subscribe(rig);
        rig.Decoder.Fails = path => path == "partial.png";

        rig.Source.Raise("partial.png");
        Assert.True(SpinWait.SpinUntil(() => rig.Decoder.DecodeCount == 1, TimeSpan.FromSeconds(10)));
        WaitUntilIdle(rig.Pipeline);

        var (_, frame) = Deliver(rig.Pipeline, rig.Source, peer, "whole.png");

        Assert.NotEmpty(frame);
        Assert.Equal(2, rig.Decoder.DecodeCount);
    }

    [Fact]
    public void OnFrame_DimensionsChanged_ReinitialisesEncoder()
    {
        using var rig = Build(o => o.KeyframeIntervalFrames = 30);
        var peer = Subscribe(rig);

        Deliver(rig.Pipeline, rig.Source, peer);
        var (_, inter) = Deliver(rig.Pipeline, rig.Source, peer);
        rig.Decoder.Width = 32;
        var (_, resized) = Deliver(rig.Pipeline, rig.Source, peer);

        Assert.False(IsKeyFrame(inter));
        Assert.True(IsKeyFrame(resized));
        Assert.Equal(2, rig.Pipeline.Codecs.Count);
        Assert.Equal(32, rig.Pipeline.Snapshot.Width);
    }

    [Fact]
    public void CreateCodec_AppliesConfiguredKeyframeInterval()
    {
        using var rig = Build(o =>
        {
            o.KeyframeIntervalFrames = 7;
            o.BaseQIndex = 50;
        });

        var codec = rig.Pipeline.CreateCodec();

        Assert.Equal(7, codec.KeyframeIntervalFrames);
        Assert.Equal(50, codec.BaseQIndex);
    }

    [Fact]
    public void CreateCodec_OutOfRangeSettings_AreClamped()
    {
        using var rig = Build(o =>
        {
            o.KeyframeIntervalFrames = 0;
            o.BaseQIndex = 500;
        });

        var codec = rig.Pipeline.CreateCodec();

        Assert.Equal(1, codec.KeyframeIntervalFrames);
        Assert.Equal(127, codec.BaseQIndex);
    }

    [Fact]
    public void CreateCodec_Rebuild_PreservesConfiguredSettings()
    {
        using var rig = Build(o => o.KeyframeIntervalFrames = 9);
        var peer = Subscribe(rig);

        Deliver(rig.Pipeline, rig.Source, peer);
        rig.Decoder.Height = 32;
        Deliver(rig.Pipeline, rig.Source, peer);

        Assert.Equal(2, rig.Pipeline.Codecs.Count);
        Assert.All(rig.Pipeline.Codecs, c => Assert.Equal(9, c.KeyframeIntervalFrames));
    }

    [Fact]
    public void KeyframeIntervalOfOne_EveryFrameIsAKeyFrame()
    {
        using var rig = Build(o => o.KeyframeIntervalFrames = 1);
        var peer = Subscribe(rig);

        for (var i = 0; i < 3; i++)
        {
            Assert.True(IsKeyFrame(Deliver(rig.Pipeline, rig.Source, peer).Frame));
        }
    }

    [Fact]
    public void ForceKeyFrame_DuringEncode_IsAppliedToNextFrame()
    {
        using var rig = Build(o => o.KeyframeIntervalFrames = 30);
        var peer = Subscribe(rig);
        Deliver(rig.Pipeline, rig.Source, peer);

        rig.Decoder.Entered.Reset();
        rig.Decoder.Block = new ManualResetEventSlim(false);
        rig.Source.Raise("b.png");
        Assert.True(rig.Decoder.Entered.Wait(TimeSpan.FromSeconds(10)));
        rig.Pipeline.ForceKeyFrame();
        rig.Decoder.Block.Set();
        var (_, forced) = peer.NextFrame();
        WaitUntilIdle(rig.Pipeline);
        rig.Decoder.Block = null;

        var (_, after) = Deliver(rig.Pipeline, rig.Source, peer);

        Assert.True(IsKeyFrame(forced));
        Assert.False(IsKeyFrame(after));
    }

    // A fresh codec's first frame is a keyframe regardless, so what this pins is that the early request is
    // consumed by that frame rather than lingering and forcing a second one.
    [Fact]
    public void ForceKeyFrame_BeforeFirstCodec_IsAppliedToFirstEncode()
    {
        using var rig = Build(o => o.KeyframeIntervalFrames = 30);
        rig.Pipeline.ForceKeyFrame();
        var peer = Subscribe(rig);

        var (_, first) = Deliver(rig.Pipeline, rig.Source, peer);
        var (_, second) = Deliver(rig.Pipeline, rig.Source, peer);

        Assert.True(IsKeyFrame(first));
        Assert.False(IsKeyFrame(second));
        Assert.False(rig.Pipeline.KeyFramePending);
    }

    [Fact]
    public void ForceKeyFrame_SurvivesCodecRebuild()
    {
        using var rig = Build(o => o.KeyframeIntervalFrames = 30);
        var peer = Subscribe(rig);
        Deliver(rig.Pipeline, rig.Source, peer);

        rig.Pipeline.ForceKeyFrame();
        rig.Decoder.Width = 48;
        var (_, rebuilt) = Deliver(rig.Pipeline, rig.Source, peer);
        var (_, next) = Deliver(rig.Pipeline, rig.Source, peer);

        Assert.True(IsKeyFrame(rebuilt));
        Assert.False(IsKeyFrame(next));
        Assert.False(rig.Pipeline.KeyFramePending);
    }

    [Fact]
    public void Duration_FirstFrame_UsesNominalInterval()
    {
        using var rig = Build(o => o.NominalFrameIntervalMs = 1000);
        var peer = Subscribe(rig);

        var (duration, _) = Deliver(rig.Pipeline, rig.Source, peer);

        Assert.Equal(90000u, duration);
    }

    // The duration sent with frame N sets the timestamp of frame N+1, so each value is the gap that preceded
    // its own frame, used as a prediction of the next.
    [Fact]
    public void Duration_EmittedSequence_MatchesPrecedingGaps()
    {
        using var rig = Build(o => o.NominalFrameIntervalMs = 1000);
        var peer = Subscribe(rig);

        var durations = new List<uint> { Deliver(rig.Pipeline, rig.Source, peer).Duration };
        foreach (var gapMs in new[] { 1100, 900, 1050 })
        {
            rig.Time.Advance(TimeSpan.FromMilliseconds(gapMs));
            durations.Add(Deliver(rig.Pipeline, rig.Source, peer).Duration);
        }

        Assert.Equal([90000u, 99000u, 81000u, 94500u], durations);
    }

    [Fact]
    public void Duration_AfterParking_RestartsFromNominalInterval()
    {
        using var rig = Build(o => o.NominalFrameIntervalMs = 1000);
        var peer = Subscribe(rig);
        Deliver(rig.Pipeline, rig.Source, peer);

        rig.Pipeline.RemoveSubscriber("s1");
        Assert.True(SpinWait.SpinUntil(() => rig.Decoder.ReleaseCount > 0, TimeSpan.FromSeconds(10)));
        rig.Time.Advance(TimeSpan.FromMinutes(5));
        var again = Subscribe(rig, "s2");

        Assert.Equal(90000u, Deliver(rig.Pipeline, rig.Source, again).Duration);
    }

    [Fact]
    public void LastSubscriberLeaves_CodecDisposedOnEncodeThread_NotOnCaller()
    {
        using var rig = Build();
        var peer = Subscribe(rig);
        Deliver(rig.Pipeline, rig.Source, peer);

        rig.Pipeline.RemoveSubscriber("s1");

        Assert.True(SpinWait.SpinUntil(() => rig.Decoder.ReleaseCount > 0, TimeSpan.FromSeconds(10)));
        Assert.All(rig.Decoder.ReleaseThreadNames, name => Assert.Equal("live-feed-test", name));
    }

    [Fact]
    public void RemoveLastSubscriber_WhileEncodeInProgress_ThenAddSubscriber_Succeeds()
    {
        using var rig = Build();
        var first = Subscribe(rig);
        rig.Decoder.Block = new ManualResetEventSlim(false);

        rig.Source.Raise("a.png");
        Assert.True(rig.Decoder.Entered.Wait(TimeSpan.FromSeconds(10)));
        rig.Pipeline.RemoveSubscriber("s1");
        var second = Subscribe(rig, "s2");
        rig.Decoder.Block.Set();
        WaitUntilIdle(rig.Pipeline);
        rig.Decoder.Block = null;

        var (_, frame) = Deliver(rig.Pipeline, rig.Source, second);

        Assert.NotEmpty(frame);
        Assert.Equal(1, rig.Pipeline.ViewerCount);
    }

    [Fact]
    public async Task Snapshot_IsInternallyConsistent()
    {
        using var rig = Build();
        var peer = Subscribe(rig);
        using var stop = new CancellationTokenSource();
        var inconsistent = 0;

        var reader = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                var s = rig.Pipeline.Snapshot;
                if ((s.Width is null) != (s.LastEncodedFrameUtc is null) || (s.Height is null) != (s.Width is null))
                {
                    Interlocked.Increment(ref inconsistent);
                }
            }
        });

        for (var i = 0; i < 20; i++)
        {
            Deliver(rig.Pipeline, rig.Source, peer);
        }

        stop.Cancel();
        await reader;

        Assert.Equal(0, inconsistent);
        Assert.Equal(16, rig.Pipeline.Snapshot.Width);
    }

    [Fact]
    public void Snapshot_SourceFrameDuringEncode_KeepsBothUpdates()
    {
        using var rig = Build();
        var peer = Subscribe(rig);
        rig.Decoder.Block = new ManualResetEventSlim(false);

        rig.Source.Raise("n.png");
        Assert.True(rig.Decoder.Entered.Wait(TimeSpan.FromSeconds(10)));
        rig.Time.Advance(TimeSpan.FromSeconds(1));
        rig.Source.Raise("n-plus-1.png");
        var nPlusOneAt = rig.Time.GetUtcNow();
        rig.Decoder.Block.Set();
        peer.NextFrame();
        WaitUntilIdle(rig.Pipeline);

        var state = rig.Pipeline.Snapshot;
        Assert.Equal(nPlusOneAt, state.LastSourceFrameUtc);
        Assert.NotNull(state.LastEncodedFrameUtc);
        Assert.Equal(16, state.Width);
        Assert.Equal(16, state.Height);
    }

    [Fact]
    public void Snapshot_SourceFrameAfterEncode_KeepsEncodedState()
    {
        using var rig = Build();
        var peer = Subscribe(rig);
        Deliver(rig.Pipeline, rig.Source, peer);
        var encodedAt = rig.Pipeline.Snapshot.LastEncodedFrameUtc;

        rig.Pipeline.RemoveSubscriber("s1");
        rig.Time.Advance(TimeSpan.FromSeconds(1));
        rig.Source.Raise("later.png");

        var state = rig.Pipeline.Snapshot;
        Assert.Equal(rig.Time.GetUtcNow(), state.LastSourceFrameUtc);
        Assert.Equal(encodedAt, state.LastEncodedFrameUtc);
        Assert.Equal(16, state.Width);
        Assert.Equal(16, state.Height);
    }

    [Fact]
    public async Task Snapshot_ConcurrentWriters_NeitherTimestampRegresses()
    {
        using var rig = Build();
        using var stop = new CancellationTokenSource();
        var regressions = 0;

        var clock = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested) { rig.Time.Advance(TimeSpan.FromTicks(1)); }
        });
        var sourceWriter = Task.Run(() =>
        {
            for (var i = 0; i < 20000; i++) { rig.Pipeline.RecordSourceFrame(); }
        });
        var encodeWriter = Task.Run(() =>
        {
            for (var i = 0; i < 20000; i++) { rig.Pipeline.RecordEncodedFrame(16, 16); }
        });
        var reader = Task.Run(() =>
        {
            DateTimeOffset? lastSource = null, lastEncoded = null;
            while (!sourceWriter.IsCompleted || !encodeWriter.IsCompleted)
            {
                var s = rig.Pipeline.Snapshot;
                if (s.LastSourceFrameUtc < lastSource || s.LastEncodedFrameUtc < lastEncoded
                    || (lastSource is not null && s.LastSourceFrameUtc is null)
                    || (lastEncoded is not null && s.LastEncodedFrameUtc is null))
                {
                    Interlocked.Increment(ref regressions);
                }

                (lastSource, lastEncoded) = (s.LastSourceFrameUtc, s.LastEncodedFrameUtc);
            }
        });

        await Task.WhenAll(sourceWriter, encodeWriter, reader);
        stop.Cancel();
        await clock;

        Assert.Equal(0, regressions);
    }

    [Fact]
    public void Liveness_FlipsOnceOnStale_AndOnceOnRecovery()
    {
        using var rig = Build(o => o.StaleAfterSeconds = 5);
        Subscribe(rig);

        for (var i = 0; i < 5; i++)
        {
            rig.Pipeline.RecordSourceFrame();
            rig.Time.Advance(TimeSpan.FromSeconds(1));
            rig.Time.FireTimers();
        }

        rig.Time.Advance(TimeSpan.FromSeconds(6));
        rig.Time.FireTimers();
        rig.Time.FireTimers();

        for (var i = 0; i < 5; i++)
        {
            rig.Pipeline.RecordSourceFrame();
            rig.Time.Advance(TimeSpan.FromSeconds(1));
            rig.Time.FireTimers();
        }

        Assert.Equal([true, false, true], rig.Statuses.Select(s => s.IsLive));
    }

    [Fact]
    public void Liveness_RecoveryAfterStale_NeverEmitsStaleLast()
    {
        using var rig = Build(o => o.StaleAfterSeconds = 5);
        Subscribe(rig);
        rig.Pipeline.RecordSourceFrame();
        rig.Time.Advance(TimeSpan.FromSeconds(6));
        rig.Time.FireTimers();

        rig.Pipeline.RecordSourceFrame();
        rig.Time.FireTimers();

        Assert.Equal([true, false, true], rig.Statuses.Select(s => s.IsLive));
        Assert.True(rig.Pipeline.Snapshot.AnnouncedLive);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Liveness_StaleWhileUnwatched_RecoveryIsAnnounced(bool frameBeforeJoin)
    {
        using var rig = Build(o => o.StaleAfterSeconds = 5);
        rig.Pipeline.RecordSourceFrame();
        rig.Time.Advance(TimeSpan.FromSeconds(30));
        Assert.False(rig.Pipeline.IsFresh(rig.Pipeline.Snapshot.LastSourceFrameUtc));
        var before = rig.Statuses.Count;

        if (frameBeforeJoin)
        {
            rig.Pipeline.RecordSourceFrame();
            Subscribe(rig);
        }
        else
        {
            Subscribe(rig);
            rig.Pipeline.RecordSourceFrame();
        }

        rig.Time.FireTimers();

        var after = rig.Statuses.Skip(before).ToList();
        Assert.Single(after);
        Assert.True(after[0].IsLive);
    }

    [Fact]
    public void Liveness_NoSubscribers_NoTimerRuns()
    {
        using var rig = Build();
        rig.Source.Raise("a.png");
        Assert.Equal(0, rig.Time.RunningTimerCount);

        Subscribe(rig, "s1");
        Subscribe(rig, "s2");
        Assert.Equal(1, rig.Time.RunningTimerCount);

        rig.Pipeline.RemoveSubscriber("s1");
        Assert.Equal(1, rig.Time.RunningTimerCount);

        rig.Pipeline.RemoveSubscriber("s2");
        Assert.Equal(0, rig.Time.RunningTimerCount);
    }
}
