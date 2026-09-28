using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using AutoTrainer.Api.Contracts;
using AutoTrainer.Api.Options;

namespace AutoTrainer.Api.Video;

public interface IWebRtcSessionManager
{
    Task<LiveFeedStartResult> CreateSessionAsync(string feedId, string connectionId, string offerSdp);

    void AddIceCandidate(string sessionId, LiveFeedIceCandidate candidate);

    void CloseSession(string sessionId);

    void CloseSessionsFor(string connectionId);
}

internal enum SessionState { Negotiating, Active, Closed }

// How far a session got towards showing video, in order. It only advances, so the close log can say where a
// session that never showed video stopped.
internal enum SessionProgress { Negotiated, RemoteReached, IceConnected, PeerConnected, FrameSent }

// State, CloseRequested, Subscribed and Peer are guarded by Sync.
internal sealed class LiveFeedSession(string sessionId, string connectionId, int port, LiveFeedPipeline pipeline)
{
    public readonly object Sync = new();
    public SessionState State = SessionState.Negotiating;
    public bool CloseRequested;
    public bool Subscribed;
    public IWebRtcPeer? Peer;

    public string SessionId { get; } = sessionId;

    public string ConnectionId { get; } = connectionId;

    public int Port { get; } = port;

    public LiveFeedPipeline Pipeline { get; } = pipeline;

    public long StartedAt { get; } = Stopwatch.GetTimestamp();

    // Written by the creator before activation, read only after it.
    public string OfferedCandidates { get; set; } = "";

    public int RemoteCandidateCount;

    private int _progress;

    public SessionProgress Progress => (SessionProgress)Volatile.Read(ref _progress);

    // True only for the call that moved progress forward, so each milestone is logged once.
    public bool Advance(SessionProgress to)
    {
        int current;
        do
        {
            current = Volatile.Read(ref _progress);
            if (current >= (int)to) { return false; }
        } while (Interlocked.CompareExchange(ref _progress, (int)to, current) != current);

        return true;
    }
}

// Session lifetime is a lock-protected state machine, not a set of flags. While a session is Negotiating the
// creating call owns its port and peer and nothing else may release them: a disconnect landing mid-negotiation
// only marks CloseRequested, and the creator tears down itself. Otherwise the port could re-enter the pool
// while a peer is still binding to it, or a subscriber could be added that nothing ever removes.
public sealed partial class WebRtcSessionManager : IWebRtcSessionManager
{
    private readonly LiveFeedRegistry _registry;
    private readonly IWebRtcPeerFactory _peerFactory;
    private readonly IHostAddressResolver _resolver;
    private readonly WebRtcOptions _options;
    private readonly ILogger<WebRtcSessionManager> _logger;

    private readonly ConcurrentDictionary<string, LiveFeedSession> _sessions = new();

    // One UDP port per peer connection: SIPSorcery binds each connection's socket with ExclusiveAddressUse, so
    // connections cannot share one. The pool is the viewer cap.
    private readonly object _portLock = new();
    private readonly Stack<int> _freePorts = new();

    // Bounds the hub call: a lookup that hangs would otherwise stall StartLiveFeed for the resolver's own timeout.
    private static readonly TimeSpan ResolveTimeout = TimeSpan.FromSeconds(2);

    public WebRtcSessionManager(LiveFeedRegistry registry, IWebRtcPeerFactory peerFactory,
        IHostAddressResolver resolver, IOptions<WebRtcOptions> options, ILogger<WebRtcSessionManager> logger)
    {
        _registry = registry;
        _peerFactory = peerFactory;
        _resolver = resolver;
        _options = options.Value;
        _logger = logger;

        if (_options.Enabled && string.IsNullOrWhiteSpace(_options.AdvertisedAddress))
        {
            LogAdvertisedAddressNotSet();
        }

        // Even ports only: SIPSorcery 10.0.16 binds RTP with requireEvenPort hard-coded to true
        // (NetServices.CreateRtpSocket) and throws for an explicit odd port.
        var firstPort = _options.MediaPortStart + (_options.MediaPortStart & 1);
        for (var i = Math.Max(0, _options.MaxViewers) - 1; i >= 0; i--)
        {
            _freePorts.Push(firstPort + 2 * i);
        }
    }

    public async Task<LiveFeedStartResult> CreateSessionAsync(string feedId, string connectionId, string offerSdp)
    {
        // Resolved before a port leaves the pool, so a slow lookup never holds one. Resolved per session rather
        // than once at startup, so a DHCP address change is picked up without a restart.
        var advertised = _options.Enabled ? await ResolveAdvertisedAddressAsync() : null;
        return CreateSession(feedId, connectionId, offerSdp, advertised);
    }

    public void AddIceCandidate(string sessionId, LiveFeedIceCandidate candidate)
    {
        // Browsers signal end-of-candidates with an empty candidate or a null index.
        if (string.IsNullOrWhiteSpace(candidate.Candidate) || candidate.SdpMLineIndex is not { } mLineIndex)
        {
            return;
        }

        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            return;
        }

        IWebRtcPeer? peer;
        lock (session.Sync)
        {
            if (session.State == SessionState.Closed) { return; }
            peer = session.Peer;
        }

        try
        {
            peer?.AddRemoteIceCandidate(candidate.Candidate, candidate.SdpMid, mLineIndex);
            Interlocked.Increment(ref session.RemoteCandidateCount);
            LogRemoteCandidate(sessionId, candidate.Candidate);
        }
        catch (Exception ex)
        {
            LogRemoteCandidateRejected(ex, sessionId);
        }
    }

    public void CloseSession(string sessionId)
    {
        if (_sessions.TryGetValue(sessionId, out var session))
        {
            CloseSession(session, "the client sent StopLiveFeed");
        }
    }

    public void CloseSessionsFor(string connectionId)
    {
        foreach (var session in _sessions.Values)
        {
            if (session.ConnectionId == connectionId)
            {
                CloseSession(session, "the client's hub connection closed");
            }
        }
    }

    internal int FreePortCount
    {
        get { lock (_portLock) { return _freePorts.Count; } }
    }

    private LiveFeedStartResult CreateSession(string feedId, string connectionId, string offerSdp,
        IPAddress? advertised)
    {
        if (!_options.Enabled)
        {
            return LiveFeedStartResult.Failure(LiveFeedStartStatus.Disabled, "Live feeds are disabled on this device.");
        }

        if (!_registry.TryGet(feedId, out var pipeline))
        {
            return LiveFeedStartResult.Failure(LiveFeedStartStatus.UnknownFeed, $"There is no live feed '{feedId}'.");
        }

        if (_sessions.Count >= _options.MaxViewers || !TryTakePort(out var port))
        {
            return LiveFeedStartResult.Failure(LiveFeedStartStatus.AtCapacity,
                $"The feed already has its maximum of {_options.MaxViewers} viewers.");
        }

        // Registered while still Negotiating so a disconnect can find it, without letting anything free its
        // resources.
        var session = new LiveFeedSession(Guid.NewGuid().ToString("N"), connectionId, port, pipeline);
        _sessions[session.SessionId] = session;

        // Everything from here runs after the port has left the pool, and any of it can throw — the socket
        // bind in the peer constructor included — so every failure goes through Abort.
        try
        {
            var peer = _peerFactory.Create(port);
            lock (session.Sync)
            {
                session.Peer = peer;
            }

            // Before CreateAnswerSdp: candidates are folded into the SDP when the answer is built, and an
            // injected one is never raised through onicecandidate, which is part of why the answer is non-trickle.
            if (advertised is not null)
            {
                peer.AddLocalHostCandidate(advertised, (ushort)port);
            }

            peer.KeyFrameRequested += pipeline.ForceKeyFrame;
            peer.ConnectionStateChanged += state => OnConnectionStateChanged(session, state);
            peer.IceConnectionStateChanged += state => OnIceConnectionStateChanged(session, peer, state);
            peer.RemoteReached += remote =>
            {
                if (session.Advance(SessionProgress.RemoteReached)) { LogRemoteReached(session.SessionId, remote); }
            };
            peer.FirstFrameSent += () =>
            {
                if (session.Advance(SessionProgress.FrameSent)) { LogFirstFrameSent(session.SessionId); }
            };

            var offerResult = peer.SetRemoteOffer(offerSdp);
            if (offerResult != SetDescriptionResultEnum.OK)
            {
                Abort(session, $"the browser's offer was rejected ({offerResult})");
                return LiveFeedStartResult.Failure(LiveFeedStartStatus.InvalidOffer, offerResult.ToString());
            }

            var started = Stopwatch.GetTimestamp();
            var answerSdp = peer.CreateAnswerSdp();
            LogAnswerCreated(session.SessionId, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            session.OfferedCandidates = DescribeCandidates(answerSdp);

            // Atomic with any concurrent close: a disconnect landing between an open-check and AddSubscriber
            // would otherwise leave a subscriber that keeps the encode thread running with nobody watching.
            // Holding the session lock across AddSubscriber is safe: the pipeline's lock may be taken inside a
            // session lock, never the reverse.
            var activated = false;
            lock (session.Sync)
            {
                if (!session.CloseRequested)
                {
                    pipeline.AddSubscriber(session.SessionId, peer);
                    session.Subscribed = true;
                    session.State = SessionState.Active;
                    activated = true;
                }
            }

            if (!activated)
            {
                Abort(session, "the client disconnected during negotiation");
                return LiveFeedStartResult.Failure(LiveFeedStartStatus.Failed,
                    "The client disconnected during negotiation.");
            }

            // No keyframe is forced here: the peer cannot receive anything until it reaches connected, which is
            // where OnConnectionStateChanged requests one.
            LogSessionStarted(session.SessionId, feedId, port, session.OfferedCandidates);
            return LiveFeedStartResult.Success(new LiveFeedAnswer(feedId, session.SessionId, answerSdp));
        }
        catch (Exception ex)
        {
            LogSessionStartFailed(ex, feedId);
            Abort(session, reason: null);
            return LiveFeedStartResult.Failure(LiveFeedStartStatus.Failed, "The live feed session could not be started.");
        }
    }

    private void OnConnectionStateChanged(LiveFeedSession session, RTCPeerConnectionState state)
    {
        // SIPSorcery drops every send until the DTLS handshake installs the SRTP context, which happens
        // immediately before connected is raised. A keyframe forced any earlier can be spent on a frame this
        // peer never receives. ForceKeyFrame only sets a flag, so a repeated or late connected costs at most
        // one extra shared keyframe.
        if (state == RTCPeerConnectionState.connected)
        {
            if (session.Advance(SessionProgress.PeerConnected)) { LogPeerConnected(session.SessionId); }
            session.Pipeline.ForceKeyFrame();
        }
        else if (state is RTCPeerConnectionState.closed or RTCPeerConnectionState.disconnected
                 or RTCPeerConnectionState.failed)
        {
            CloseSession(session, $"the peer connection went {state}");
        }
    }

    private void OnIceConnectionStateChanged(LiveFeedSession session, IWebRtcPeer peer, RTCIceConnectionState state)
    {
        LogIceState(session.SessionId, state);

        if (state == RTCIceConnectionState.connected && session.Advance(SessionProgress.IceConnected))
        {
            LogIceConnected(session.SessionId, peer.SelectedCandidatePair ?? "an unknown pair");
        }
    }

    // Called by the peer state-change callback, StopLiveFeed and OnDisconnectedAsync, any of them concurrently.
    private void CloseSession(LiveFeedSession session, string reason)
    {
        IWebRtcPeer? peer;
        lock (session.Sync)
        {
            switch (session.State)
            {
                case SessionState.Closed:
                    return;
                case SessionState.Negotiating:
                    // The creator still owns the port and peer; it sees this at activation and tears down itself.
                    session.CloseRequested = true;
                    return;
                default:
                    session.State = SessionState.Closed;
                    peer = session.Peer;
                    break;
            }
        }

        // Read before Teardown disposes the peer.
        var framesSent = peer?.FramesSent ?? 0;
        Teardown(session, peer, subscribed: true);

        var seconds = Stopwatch.GetElapsedTime(session.StartedAt).TotalSeconds;
        if (session.Progress == SessionProgress.FrameSent)
        {
            LogSessionClosed(session.SessionId, reason, seconds, framesSent);
        }
        else
        {
            LogSessionClosedWithoutVideo(session.SessionId, reason, seconds, Diagnose(session));
        }
    }

    // The creator's own failure paths, while it still owns the session. A null reason means the caller has
    // already logged why.
    private void Abort(LiveFeedSession session, string? reason)
    {
        IWebRtcPeer? peer;
        bool subscribed;
        lock (session.Sync)
        {
            if (session.State == SessionState.Closed) { return; }
            session.State = SessionState.Closed;
            peer = session.Peer;
            subscribed = session.Subscribed;
        }

        Teardown(session, peer, subscribed);

        if (reason is not null)
        {
            LogSessionAbandoned(session.SessionId, reason);
        }
    }

    // Runs exactly once per session: only the caller that moved it to Closed gets here.
    private void Teardown(LiveFeedSession session, IWebRtcPeer? peer, bool subscribed)
    {
        _sessions.TryRemove(session.SessionId, out _);

        if (subscribed)
        {
            session.Pipeline.RemoveSubscriber(session.SessionId);
        }

        try
        {
            peer?.Close("closed");
            peer?.Dispose();
        }
        catch (Exception ex)
        {
            LogPeerCloseFailed(ex, session.SessionId);
        }

        ReturnPort(session.Port);
    }

    // The furthest milestone says which link in the chain broke. The first case is by far the most common: it
    // is what an unpublished UDP port or an unreachable advertised address looks like from in here.
    private static string Diagnose(LiveFeedSession session) => session.Progress switch
    {
        SessionProgress.Negotiated =>
            $"no packet from the browser ever reached UDP port {session.Port}. The browser was offered " +
            $"{session.OfferedCandidates} and sent {session.RemoteCandidateCount} candidates of its own. Check that " +
            "an offered address is reachable from the browser (WebRtc:AdvertisedAddress) and that the port is " +
            "published 1:1 from the container",
        SessionProgress.RemoteReached =>
            "the browser reached the port but no ICE connectivity check succeeded; see the SIPSorcery warnings",
        SessionProgress.IceConnected => "ICE connected but the DTLS handshake never completed",
        _ => "the peer connected but no frame was sent; the feed produced no frames while it was open",
    };

    // "a=candidate:<foundation> <component> <transport> <priority> <address> <port> typ <type> ..." (RFC 8839).
    internal static string DescribeCandidates(string sdp)
    {
        var candidates = sdp.Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.StartsWith("a=candidate:", StringComparison.Ordinal))
            .Select(line => line.Split(' '))
            .Where(fields => fields.Length >= 8)
            .Select(fields => $"{fields[4]}:{fields[5]} {fields[7]}")
            .ToList();

        return candidates.Count == 0 ? "no candidates" : string.Join(", ", candidates);
    }

    private async Task<IPAddress?> ResolveAdvertisedAddressAsync()
    {
        var configured = _options.AdvertisedAddress.Trim();
        if (configured.Length == 0) { return null; }
        if (IPAddress.TryParse(configured, out var literal)) { return literal; }

        IPAddress[] addresses;
        try
        {
            using var timeout = new CancellationTokenSource(ResolveTimeout);
            addresses = await _resolver.ResolveAsync(configured, timeout.Token);
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or ArgumentException)
        {
            LogAdvertisedAddressLookupFailed(ex, configured);
            return null;
        }

        // IPv4 first: Docker's default networks have no IPv6, so the media socket inside the container is
        // IPv4-only and an IPv6 candidate could never carry media.
        var address = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                      ?? addresses.FirstOrDefault();
        if (address is null)
        {
            LogAdvertisedAddressUnresolved(configured);
        }

        return address;
    }

    private bool TryTakePort(out int port)
    {
        lock (_portLock)
        {
            return _freePorts.TryPop(out port);
        }
    }

    private void ReturnPort(int port)
    {
        lock (_portLock)
        {
            _freePorts.Push(port);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "WebRtc AdvertisedAddress {address} resolved to no addresses; only container-side candidates will be offered")]
    private partial void LogAdvertisedAddressUnresolved(string address);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "WebRtc AdvertisedAddress {address} could not be resolved; only container-side candidates will be offered")]
    private partial void LogAdvertisedAddressLookupFailed(Exception ex, string address);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Live feed session {sessionId} answer created in {elapsedMs} ms")]
    private partial void LogAnswerCreated(string sessionId, double elapsedMs);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "WebRtc AdvertisedAddress is not set; browsers are offered only the addresses this process can see, which inside a bridged container no browser can reach")]
    private partial void LogAdvertisedAddressNotSet();

    [LoggerMessage(Level = LogLevel.Information, Message = "Live feed session {sessionId} started for {feedId} on UDP port {port}, offering {candidates}")]
    private partial void LogSessionStarted(string sessionId, string feedId, int port, string candidates);

    [LoggerMessage(Level = LogLevel.Information, Message = "Live feed session {sessionId} received its first packet from the browser, from {remote}")]
    private partial void LogRemoteReached(string sessionId, IPEndPoint remote);

    [LoggerMessage(Level = LogLevel.Information, Message = "Live feed session {sessionId} ICE connected via {pair}")]
    private partial void LogIceConnected(string sessionId, string pair);

    [LoggerMessage(Level = LogLevel.Information, Message = "Live feed session {sessionId} peer connected (DTLS complete)")]
    private partial void LogPeerConnected(string sessionId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Live feed session {sessionId} sent its first frame")]
    private partial void LogFirstFrameSent(string sessionId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Live feed session {sessionId} ICE state {state}")]
    private partial void LogIceState(string sessionId, RTCIceConnectionState state);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Live feed session {sessionId} remote candidate {candidate}")]
    private partial void LogRemoteCandidate(string sessionId, string candidate);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Live feed session for {feedId} could not be started")]
    private partial void LogSessionStartFailed(Exception ex, string feedId);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Live feed session {sessionId} closed because {reason} after {seconds:0.0} s, {framesSent} frames sent")]
    private partial void LogSessionClosed(string sessionId, string reason, double seconds, long framesSent);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Live feed session {sessionId} closed because {reason} after {seconds:0.0} s without showing video: {diagnosis}")]
    private partial void LogSessionClosedWithoutVideo(string sessionId, string reason, double seconds, string diagnosis);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Live feed session {sessionId} abandoned during negotiation: {reason}")]
    private partial void LogSessionAbandoned(string sessionId, string reason);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Live feed session {sessionId} peer did not close cleanly")]
    private partial void LogPeerCloseFailed(Exception ex, string sessionId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Live feed session {sessionId} rejected a remote ICE candidate")]
    private partial void LogRemoteCandidateRejected(Exception ex, string sessionId);
}
