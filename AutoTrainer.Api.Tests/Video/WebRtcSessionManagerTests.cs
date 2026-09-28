using System.Net;
using System.Net.Sockets;
using AutoTrainer.Api.Contracts;
using AutoTrainer.Api.Options;
using AutoTrainer.Api.Video;
using Microsoft.Extensions.Logging;
using SIPSorcery.Net;
using Xunit;
using static AutoTrainer.Api.Tests.Video.LiveFeedTest;

namespace AutoTrainer.Api.Tests.Video;

// Every test runs against FakePeerFactory, so no socket is ever opened.
public class WebRtcSessionManagerTests
{
    private sealed record Rig(WebRtcSessionManager Manager, LiveFeedRegistry Registry, RecordingPipeline Pipeline,
        FakeFrameSource Source, FakePeerFactory Peers, FakeHostAddressResolver Resolver, WebRtcOptions Options,
        RecordingLogger<WebRtcSessionManager> Log) : IDisposable
    {
        public void Dispose() => Registry.Dispose();
    }

    private static Rig Build(Action<WebRtcOptions>? configure = null)
    {
        var options = new WebRtcOptions { MaxViewers = 2, MediaPortStart = 9000 };
        configure?.Invoke(options);

        var source = new FakeFrameSource();
        var pipeline = new RecordingPipeline("cage", source, new FakeDecoder(), options, new ManualTimeProvider());
        var registry = new LiveFeedRegistry([pipeline]);
        var peers = new FakePeerFactory();
        var resolver = new FakeHostAddressResolver();
        var log = new RecordingLogger<WebRtcSessionManager>();
        var manager = new WebRtcSessionManager(registry, peers, resolver,
            Microsoft.Extensions.Options.Options.Create(options), log);

        return new Rig(manager, registry, pipeline, source, peers, resolver, options, log);
    }

    private static LiveFeedStartResult Start(Rig rig, string connectionId = "conn-1", string feedId = "cage") =>
        rig.Manager.CreateSessionAsync(feedId, connectionId, "offer-sdp").GetAwaiter().GetResult();

    [Fact]
    public void CreateSession_Valid_ReturnsAnswerAndSubscribes()
    {
        using var rig = Build();

        var result = Start(rig);

        Assert.Equal(LiveFeedStartStatus.Ok, result.Status);
        Assert.NotNull(result.Answer);
        Assert.Equal("answer-sdp", result.Answer.Sdp);
        Assert.Equal("cage", result.Answer.FeedId);
        Assert.Equal(1, rig.Pipeline.ViewerCount);
    }

    [Fact]
    public void CreateSession_Disabled_ReturnsDisabled()
    {
        using var rig = Build(o => o.Enabled = false);

        var result = Start(rig);

        Assert.Equal(LiveFeedStartStatus.Disabled, result.Status);
        Assert.Null(result.Answer);
        Assert.Empty(rig.Peers.Created);
    }

    [Fact]
    public void CreateSession_UnknownFeed_ReturnsUnknownFeed()
    {
        using var rig = Build();

        var result = Start(rig, feedId: "nope");

        Assert.Equal(LiveFeedStartStatus.UnknownFeed, result.Status);
        Assert.Null(result.Answer);
    }

    [Fact]
    public void CreateSession_AtViewerCap_ReturnsAtCapacity()
    {
        using var rig = Build();
        Start(rig);
        Start(rig);

        var result = Start(rig);

        Assert.Equal(LiveFeedStartStatus.AtCapacity, result.Status);
        Assert.Null(result.Answer);
        Assert.Equal(2, rig.Peers.Created.Count);
    }

    [Fact]
    public void CreateSession_InvalidOffer_ReturnsInvalidOffer_AndReturnsPort()
    {
        using var rig = Build(o => o.MaxViewers = 1);
        rig.Peers.Configure = p => p.OfferResult = SetDescriptionResultEnum.Error;

        var rejected = Start(rig);
        rig.Peers.Configure = null;
        var accepted = Start(rig);

        Assert.Equal(LiveFeedStartStatus.InvalidOffer, rejected.Status);
        Assert.Equal(1, rig.Peers.Created[0].DisposeCount);
        Assert.Equal(LiveFeedStartStatus.Ok, accepted.Status);
        Assert.Equal(9000, rig.Peers.Created[1].Port);
    }

    [Fact]
    public void CreateSession_PeerConstructionThrows_ReturnsPort()
    {
        using var rig = Build(o => o.MaxViewers = 1);
        rig.Peers.Throws = new InvalidOperationException("port in use");

        var failed = Start(rig);
        rig.Peers.Throws = null;
        var accepted = Start(rig);

        Assert.Equal(LiveFeedStartStatus.Failed, failed.Status);
        Assert.Equal(LiveFeedStartStatus.Ok, accepted.Status);
        Assert.Equal(1, rig.Manager.FreePortCount + rig.Pipeline.ViewerCount);
    }

    [Fact]
    public void CreateSession_AllocatesDistinctPorts()
    {
        using var rig = Build(o => o.MaxViewers = 3);

        Start(rig);
        Start(rig);
        Start(rig);

        Assert.Equal([9000, 9002, 9004], rig.Peers.Created.Select(p => p.Port).Order());
    }

    // SIPSorcery throws for an explicit odd RTP port, so an odd start is rounded up rather than handed out.
    [Fact]
    public void CreateSession_OddMediaPortStart_UsesEvenPortsOnly()
    {
        using var rig = Build(o =>
        {
            o.MediaPortStart = 8555;
            o.MaxViewers = 2;
        });

        Start(rig);
        Start(rig);

        Assert.Equal([8556, 8558], rig.Peers.Created.Select(p => p.Port).Order());
    }

    [Fact]
    public void CreateSession_AdvertisedAddress_IsInjectedOnTheSessionPort()
    {
        using var rig = Build(o => o.AdvertisedAddress = "192.168.1.50");

        Start(rig);

        Assert.Equal([(IPAddress.Parse("192.168.1.50"), (ushort)9000)], rig.Peers.Created[0].LocalCandidates);
        Assert.Empty(rig.Resolver.Lookups);
    }

    [Fact]
    public void CreateSession_AdvertisedHostName_InjectsTheResolvedIPv4Address()
    {
        using var rig = Build(o => o.AdvertisedAddress = "agx001.mousegym.org");
        rig.Resolver.Result = [IPAddress.Parse("fd00::50"), IPAddress.Parse("192.168.1.50")];

        Start(rig);

        Assert.Equal(["agx001.mousegym.org"], rig.Resolver.Lookups);
        Assert.Equal([(IPAddress.Parse("192.168.1.50"), (ushort)9000)], rig.Peers.Created[0].LocalCandidates);
    }

    [Fact]
    public void CreateSession_AdvertisedHostName_IsResolvedPerSession()
    {
        using var rig = Build(o => o.AdvertisedAddress = "agx001.mousegym.org");
        rig.Resolver.Result = [IPAddress.Parse("192.168.1.50")];
        Start(rig, "conn-1");
        rig.Resolver.Result = [IPAddress.Parse("192.168.1.51")];

        Start(rig, "conn-2");

        Assert.Equal(2, rig.Resolver.Lookups.Count);
        Assert.Equal([(IPAddress.Parse("192.168.1.51"), (ushort)9002)], rig.Peers.Created[1].LocalCandidates);
    }

    [Fact]
    public void CreateSession_AdvertisedHostNameResolvesToNothing_StillStarts()
    {
        using var rig = Build(o => o.AdvertisedAddress = "agx001.mousegym.org");

        var result = Start(rig);

        Assert.Equal(LiveFeedStartStatus.Ok, result.Status);
        Assert.Empty(rig.Peers.Created[0].LocalCandidates);
    }

    [Fact]
    public void CreateSession_AdvertisedHostNameLookupFails_StillStarts()
    {
        using var rig = Build(o => o.AdvertisedAddress = "agx001.mousegym.org");
        rig.Resolver.Failure = new SocketException((int)SocketError.HostNotFound);

        var result = Start(rig);

        Assert.Equal(LiveFeedStartStatus.Ok, result.Status);
        Assert.Empty(rig.Peers.Created[0].LocalCandidates);
    }

    [Fact]
    public void CreateSession_Disabled_DoesNotResolve()
    {
        using var rig = Build(o =>
        {
            o.Enabled = false;
            o.AdvertisedAddress = "agx001.mousegym.org";
        });

        Start(rig);

        Assert.Empty(rig.Resolver.Lookups);
    }

    [Fact]
    public void CreateSession_CloseBeforePeerAssigned_DoesNotReturnPortEarly()
    {
        using var rig = Build(o => o.MaxViewers = 1);
        var freeDuringNegotiation = -1;
        rig.Peers.OnCreate = _ =>
        {
            rig.Manager.CloseSessionsFor("conn-1");
            freeDuringNegotiation = rig.Manager.FreePortCount;
        };

        var result = Start(rig);

        Assert.Equal(0, freeDuringNegotiation);
        Assert.Equal(LiveFeedStartStatus.Failed, result.Status);
        Assert.Equal(1, rig.Peers.Created[0].CloseCount);
        Assert.Equal(1, rig.Peers.Created[0].DisposeCount);
        Assert.Equal(1, rig.Manager.FreePortCount);
    }

    [Fact]
    public void CreateSession_CloseBetweenAnswerAndActivation_AddsNoSubscriber()
    {
        using var rig = Build(o => o.MaxViewers = 1);
        rig.Peers.Configure = p => p.OnCreateAnswer = () => rig.Manager.CloseSessionsFor("conn-1");

        var result = Start(rig);

        Assert.Equal(LiveFeedStartStatus.Failed, result.Status);
        Assert.Equal(0, rig.Pipeline.ViewerCount);
        Assert.Equal(1, rig.Peers.Created[0].DisposeCount);
        Assert.Equal(1, rig.Manager.FreePortCount);

        rig.Source.Raise("frame.png");
        Assert.False(rig.Pipeline.EncodeInFlight);
    }

    [Fact]
    public void CloseSession_ReturnsPortToPool()
    {
        using var rig = Build(o => o.MaxViewers = 1);
        var first = Start(rig);

        rig.Manager.CloseSession(first.Answer!.SessionId);
        var second = Start(rig);

        Assert.Equal(LiveFeedStartStatus.Ok, second.Status);
        Assert.Equal(1, rig.Peers.Created[0].DisposeCount);
        Assert.Equal(1, rig.Pipeline.ViewerCount);
    }

    [Fact]
    public void CloseSession_CalledTwice_IsIdempotent()
    {
        using var rig = Build();
        var result = Start(rig);

        rig.Manager.CloseSession(result.Answer!.SessionId);
        rig.Manager.CloseSession(result.Answer.SessionId);

        Assert.Equal(2, rig.Manager.FreePortCount);
        Assert.Equal(1, rig.Peers.Created[0].CloseCount);
        Assert.Equal(1, rig.Peers.Created[0].DisposeCount);
    }

    [Fact]
    public void PeerDisconnected_ClosesSessionAndReturnsPort()
    {
        using var rig = Build(o => o.MaxViewers = 1);
        Start(rig);

        rig.Peers.Created[0].RaiseState(RTCPeerConnectionState.disconnected);

        Assert.Equal(0, rig.Pipeline.ViewerCount);
        Assert.Equal(1, rig.Manager.FreePortCount);
    }

    [Fact]
    public void CloseSessionsFor_ClosesAllForThatConnection()
    {
        using var rig = Build(o => o.MaxViewers = 3);
        Start(rig, "conn-a");
        Start(rig, "conn-a");
        Start(rig, "conn-b");

        rig.Manager.CloseSessionsFor("conn-a");

        Assert.Equal(1, rig.Pipeline.ViewerCount);
        Assert.Equal(2, rig.Manager.FreePortCount);
    }

    [Fact]
    public void AddIceCandidate_Valid_ReachesPeer()
    {
        using var rig = Build();
        var result = Start(rig);

        rig.Manager.AddIceCandidate(result.Answer!.SessionId,
            new LiveFeedIceCandidate(result.Answer.SessionId, "candidate:1 1 udp 1 10.0.0.2 5000 typ host", "0", 0));

        Assert.Equal([("candidate:1 1 udp 1 10.0.0.2 5000 typ host", (string?)"0", (ushort)0)],
            rig.Peers.Created[0].RemoteCandidates);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void AddIceCandidate_NullCandidate_IsIgnored(string? candidate)
    {
        using var rig = Build();
        var id = Start(rig).Answer!.SessionId;

        rig.Manager.AddIceCandidate(id, new LiveFeedIceCandidate(id, candidate, "0", 0));

        Assert.Empty(rig.Peers.Created[0].RemoteCandidates);
    }

    [Fact]
    public void AddIceCandidate_NullMLineIndex_IsIgnored()
    {
        using var rig = Build();
        var id = Start(rig).Answer!.SessionId;

        rig.Manager.AddIceCandidate(id, new LiveFeedIceCandidate(id, "candidate:1 1 udp 1 10.0.0.2 5000 typ host", null, null));

        Assert.Empty(rig.Peers.Created[0].RemoteCandidates);
    }

    [Fact]
    public void AddIceCandidate_UnknownSession_IsIgnored()
    {
        using var rig = Build();

        var ex = Record.Exception(() => rig.Manager.AddIceCandidate("missing",
            new LiveFeedIceCandidate("missing", "candidate:1 1 udp 1 10.0.0.2 5000 typ host", "0", 0)));

        Assert.Null(ex);
    }

    [Fact]
    public void KeyFrameRequested_FromPeer_ReachesPipeline()
    {
        using var rig = Build();
        Start(rig);

        rig.Peers.Created[0].RaiseKeyFrameRequested();

        Assert.True(rig.Pipeline.KeyFramePending);
    }

    [Fact]
    public void CreateSession_Activation_ForcesNoKeyFrame()
    {
        using var rig = Build();

        Start(rig);

        Assert.False(rig.Pipeline.KeyFramePending);
    }

    // The joining peer cannot receive anything before connected, so a keyframe spent on an interim frame would
    // leave it with only inter frames at any interval above 1.
    [Fact]
    public void PeerConnected_AfterInterimFrame_FirstFrameIsKeyFrame()
    {
        using var rig = Build(o => o.KeyframeIntervalFrames = 30);
        Start(rig, "conn-a");
        var watching = rig.Peers.Created[0];
        watching.RaiseState(RTCPeerConnectionState.connected);
        Deliver(rig.Pipeline, rig.Source, watching);
        Deliver(rig.Pipeline, rig.Source, watching);

        Start(rig, "conn-b");
        var joining = rig.Peers.Created[1];
        var (_, interim) = Deliver(rig.Pipeline, rig.Source, joining);
        watching.NextFrame();

        joining.RaiseState(RTCPeerConnectionState.connected);
        var (_, first) = Deliver(rig.Pipeline, rig.Source, joining);

        Assert.False(IsKeyFrame(interim));
        Assert.True(IsKeyFrame(first));
    }

    private const string AnswerWithCandidates =
        "v=0\r\n" +
        "a=candidate:1 1 udp 2130706431 172.18.0.2 9000 typ host generation 0\r\n" +
        "a=candidate:2 1 udp 2130706430 192.168.1.50 9000 typ host\r\n";

    [Fact]
    public void DescribeCandidates_ListsAddressPortAndType()
    {
        Assert.Equal("172.18.0.2:9000 host, 192.168.1.50:9000 host",
            WebRtcSessionManager.DescribeCandidates(AnswerWithCandidates));
        Assert.Equal("no candidates", WebRtcSessionManager.DescribeCandidates("v=0\r\n"));
    }

    [Fact]
    public void Construct_AdvertisedAddressUnset_Warns()
    {
        using var rig = Build();

        rig.Log.Single(LogLevel.Warning, "AdvertisedAddress is not set");
    }

    [Fact]
    public void Construct_AdvertisedAddressSet_DoesNotWarn()
    {
        using var rig = Build(o => o.AdvertisedAddress = "192.168.1.50");

        Assert.DoesNotContain(rig.Log.Entries, e => e.Level >= LogLevel.Warning);
    }

    [Fact]
    public void CreateSession_Started_LogsOfferedCandidates()
    {
        using var rig = Build();
        rig.Peers.Configure = p => p.AnswerSdp = AnswerWithCandidates;

        Start(rig);

        rig.Log.Single(LogLevel.Information, "on UDP port 9000, offering 172.18.0.2:9000 host, 192.168.1.50:9000 host");
    }

    [Fact]
    public void Close_NoPacketEverArrived_WarnsWithReasonAndReachabilityDiagnosis()
    {
        using var rig = Build();
        rig.Peers.Configure = p => p.AnswerSdp = AnswerWithCandidates;
        var sessionId = Start(rig).Answer!.SessionId;
        rig.Manager.AddIceCandidate(sessionId,
            new LiveFeedIceCandidate(sessionId, "candidate:3 1 udp 1 abc.local 5000 typ host", "0", 0));

        rig.Manager.CloseSession(sessionId);

        var message = rig.Log.Single(LogLevel.Warning, "without showing video");
        Assert.Contains("because the client sent StopLiveFeed", message);
        Assert.Contains("no packet from the browser ever reached UDP port 9000", message);
        Assert.Contains("offered 172.18.0.2:9000 host, 192.168.1.50:9000 host and sent 1 candidates", message);
    }

    [Fact]
    public void Close_ReachedButIceNeverConnected_DiagnosesConnectivityChecks()
    {
        using var rig = Build();
        Start(rig);
        var peer = rig.Peers.Created[0];

        peer.RaiseRemoteReached(new IPEndPoint(IPAddress.Parse("192.168.1.20"), 55000));
        peer.RaiseState(RTCPeerConnectionState.failed);

        rig.Log.Single(LogLevel.Information, "first packet from the browser, from 192.168.1.20:55000");
        var message = rig.Log.Single(LogLevel.Warning, "without showing video");
        Assert.Contains("because the peer connection went failed", message);
        Assert.Contains("no ICE connectivity check succeeded", message);
    }

    [Fact]
    public void Close_IceConnectedButNoDtls_DiagnosesHandshake()
    {
        using var rig = Build();
        Start(rig);
        var peer = rig.Peers.Created[0];
        peer.SelectedCandidatePair = "local -> remote";

        peer.RaiseIceState(RTCIceConnectionState.connected);
        rig.Manager.CloseSessionsFor("conn-1");

        rig.Log.Single(LogLevel.Information, "ICE connected via local -> remote");
        var message = rig.Log.Single(LogLevel.Warning, "without showing video");
        Assert.Contains("because the client's hub connection closed", message);
        Assert.Contains("DTLS handshake never completed", message);
    }

    [Fact]
    public void Close_ConnectedButNoFrames_DiagnosesSource()
    {
        using var rig = Build();
        Start(rig);

        rig.Peers.Created[0].RaiseState(RTCPeerConnectionState.connected);
        rig.Manager.CloseSessionsFor("conn-1");

        rig.Log.Single(LogLevel.Information, "peer connected");
        rig.Log.Single(LogLevel.Warning, "no frame was sent");
    }

    [Fact]
    public void Close_AfterVideo_LogsInformationWithFrameCount()
    {
        using var rig = Build();
        var sessionId = Start(rig).Answer!.SessionId;
        var peer = rig.Peers.Created[0];
        peer.RaiseRemoteReached(new IPEndPoint(IPAddress.Loopback, 1));
        peer.RaiseIceState(RTCIceConnectionState.connected);
        peer.RaiseState(RTCPeerConnectionState.connected);
        peer.RaiseFirstFrameSent();
        peer.FramesSent = 42;

        rig.Manager.CloseSession(sessionId);

        rig.Log.Single(LogLevel.Information, "sent its first frame");
        rig.Log.Single(LogLevel.Information, "closed because the client sent StopLiveFeed after");
        rig.Log.Single(LogLevel.Information, "42 frames sent");
        Assert.DoesNotContain(rig.Log.Entries, e => e.Message.Contains("without showing video"));
    }

    [Fact]
    public void Milestones_RaisedTwice_AreLoggedOnce()
    {
        using var rig = Build();
        Start(rig);
        var peer = rig.Peers.Created[0];

        peer.RaiseRemoteReached(new IPEndPoint(IPAddress.Loopback, 1));
        peer.RaiseRemoteReached(new IPEndPoint(IPAddress.Loopback, 2));
        peer.RaiseState(RTCPeerConnectionState.connected);
        peer.RaiseState(RTCPeerConnectionState.connected);

        rig.Log.Single(LogLevel.Information, "first packet from the browser");
        rig.Log.Single(LogLevel.Information, "peer connected");
    }

    [Fact]
    public void CreateSession_RejectedOffer_LogsAbandonment()
    {
        using var rig = Build();
        rig.Peers.Configure = p => p.OfferResult = SetDescriptionResultEnum.Error;

        Start(rig);

        rig.Log.Single(LogLevel.Warning, "abandoned during negotiation: the browser's offer was rejected (Error)");
    }
}
