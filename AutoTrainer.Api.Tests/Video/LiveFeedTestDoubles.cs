using System.Collections.Concurrent;
using System.Net;
using AutoTrainer.Api.Options;
using AutoTrainer.Api.Video;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SIPSorcery.Net;
using Vpx.Net;
using Xunit;

namespace AutoTrainer.Api.Tests.Video;

// A clock the test advances by hand. Timers never fire on their own: FireTimers runs every started timer's
// callback on the calling thread, so a test decides exactly when the staleness check happens.
internal sealed class ManualTimeProvider : TimeProvider
{
    private readonly object _sync = new();
    private readonly List<ManualTimer> _timers = [];
    private DateTimeOffset _now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private long _ticks = TimeSpan.TicksPerDay;

    public override DateTimeOffset GetUtcNow()
    {
        lock (_sync) { return _now; }
    }

    public override long GetTimestamp()
    {
        lock (_sync) { return _ticks; }
    }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public void Advance(TimeSpan by)
    {
        lock (_sync)
        {
            _now += by;
            _ticks += by.Ticks;
        }
    }

    public int RunningTimerCount
    {
        get { lock (_sync) { return _timers.Count(t => t.IsRunning); } }
    }

    public void FireTimers()
    {
        List<ManualTimer> running;
        lock (_sync) { running = _timers.Where(t => t.IsRunning).ToList(); }

        foreach (var timer in running)
        {
            timer.Fire();
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(callback, state, dueTime);
        lock (_sync) { _timers.Add(timer); }
        return timer;
    }

    private sealed class ManualTimer(TimerCallback callback, object? state, TimeSpan dueTime) : ITimer
    {
        private volatile bool _running = dueTime != Timeout.InfiniteTimeSpan;
        private volatile bool _disposed;

        public bool IsRunning => _running && !_disposed;

        public void Fire() => callback(state);

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            _running = dueTime != Timeout.InfiniteTimeSpan;
            return !_disposed;
        }

        public void Dispose() => _disposed = true;

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

internal sealed class FakeFrameSource : ILiveFrameSource
{
    public event Action<string>? FrameReady;

    public int SubscriberCount => FrameReady?.GetInvocationList().Length ?? 0;

    public void Raise(string path) => FrameReady?.Invoke(path);
}

// Returns tightly packed BGRA of the configured size. Block holds the encode thread inside Decode, which is how
// tests keep an encode "in flight".
internal sealed class FakeDecoder : IVideoFrameDecoder
{
    private int _decodeCount;
    private int _releaseCount;

    public int Width { get; set; } = 16;

    public int Height { get; set; } = 16;

    public Func<string, bool>? Fails { get; set; }

    public ManualResetEventSlim? Block { get; set; }

    public ManualResetEventSlim Entered { get; } = new(false);

    public int DecodeCount => Volatile.Read(ref _decodeCount);

    public int ReleaseCount => Volatile.Read(ref _releaseCount);

    public ConcurrentBag<string?> ReleaseThreadNames { get; } = [];

    public DecodedFrame? Decode(string path)
    {
        Interlocked.Increment(ref _decodeCount);
        Entered.Set();
        Block?.Wait(TimeSpan.FromSeconds(10));

        if (Fails?.Invoke(path) == true)
        {
            return null;
        }

        var bgra = new byte[Width * Height * 4];
        Array.Fill(bgra, (byte)0x80);
        return new DecodedFrame(bgra, Width, Height);
    }

    public void Release()
    {
        Interlocked.Increment(ref _releaseCount);
        ReleaseThreadNames.Add(Thread.CurrentThread.Name);
    }
}

internal sealed class FakePeer : IWebRtcPeer
{
    private readonly BlockingCollection<(uint Duration, byte[] Frame)> _frames = new();

    public int Port { get; init; }

    public SetDescriptionResultEnum OfferResult { get; set; } = SetDescriptionResultEnum.OK;

    public Action? OnCreateAnswer { get; set; }

    public string AnswerSdp { get; set; } = "answer-sdp";

    public List<(string Candidate, string? SdpMid, ushort MLineIndex)> RemoteCandidates { get; } = [];

    public List<(IPAddress Address, ushort Port)> LocalCandidates { get; } = [];

    public int CloseCount { get; private set; }

    public int DisposeCount { get; private set; }

    public event Action<RTCPeerConnectionState>? ConnectionStateChanged;

    public event Action? KeyFrameRequested;

    public event Action<RTCIceConnectionState>? IceConnectionStateChanged;

    public event Action<IPEndPoint>? RemoteReached;

    public event Action? FirstFrameSent;

    public long FramesSent { get; set; }

    public string? SelectedCandidatePair { get; set; }

    public SetDescriptionResultEnum SetRemoteOffer(string sdp) => OfferResult;

    public string CreateAnswerSdp()
    {
        OnCreateAnswer?.Invoke();
        return AnswerSdp;
    }

    public void AddRemoteIceCandidate(string candidate, string? sdpMid, ushort sdpMLineIndex) =>
        RemoteCandidates.Add((candidate, sdpMid, sdpMLineIndex));

    public void AddLocalHostCandidate(IPAddress address, ushort port) => LocalCandidates.Add((address, port));

    public void SendVideo(uint durationRtpUnits, byte[] encodedFrame) => _frames.Add((durationRtpUnits, encodedFrame));

    // Mirrors RTCPeerConnection, which raises closed from inside Close.
    public void Close(string reason)
    {
        CloseCount++;
        ConnectionStateChanged?.Invoke(RTCPeerConnectionState.closed);
    }

    public void Dispose() => DisposeCount++;

    public void RaiseState(RTCPeerConnectionState state) => ConnectionStateChanged?.Invoke(state);

    public void RaiseKeyFrameRequested() => KeyFrameRequested?.Invoke();

    public void RaiseIceState(RTCIceConnectionState state) => IceConnectionStateChanged?.Invoke(state);

    public void RaiseRemoteReached(IPEndPoint remote) => RemoteReached?.Invoke(remote);

    public void RaiseFirstFrameSent() => FirstFrameSent?.Invoke();

    public (uint Duration, byte[] Frame) NextFrame()
    {
        Assert.True(_frames.TryTake(out var frame, TimeSpan.FromSeconds(10)), "no frame was sent to the peer");
        return frame;
    }

    public int PendingFrameCount => _frames.Count;
}

internal sealed class FakePeerFactory : IWebRtcPeerFactory
{
    public List<FakePeer> Created { get; } = [];

    public Exception? Throws { get; set; }

    // Runs before the peer is handed back, i.e. while the session is still Negotiating with no peer assigned.
    public Action<int>? OnCreate { get; set; }

    public Action<FakePeer>? Configure { get; set; }

    public IWebRtcPeer Create(int bindPort)
    {
        OnCreate?.Invoke(bindPort);

        if (Throws is not null)
        {
            throw Throws;
        }

        var peer = new FakePeer { Port = bindPort };
        Configure?.Invoke(peer);
        Created.Add(peer);
        return peer;
    }
}

// Records every codec the pipeline builds, through the same factory production uses.
internal sealed class RecordingPipeline(string feedId, ILiveFrameSource source, IVideoFrameDecoder decoder,
    WebRtcOptions options, TimeProvider time)
    : LiveFeedPipeline(feedId, feedId, source, decoder, options, time, NullLogger<LiveFeedPipeline>.Instance)
{
    public ConcurrentQueue<VP8Codec> Codecs { get; } = new();

    internal override VP8Codec CreateCodec()
    {
        var codec = base.CreateCodec();
        Codecs.Enqueue(codec);
        return codec;
    }
}

internal static class LiveFeedTest
{
    // RFC 6386 §9.1: bit 0 of the frame tag is 0 for a key frame.
    public static bool IsKeyFrame(byte[] frame) => (frame[0] & 1) == 0;

    public static void WaitUntilIdle(LiveFeedPipeline pipeline) =>
        Assert.True(SpinWait.SpinUntil(() => !pipeline.EncodeInFlight, TimeSpan.FromSeconds(10)),
            "the encode gate was never released");

    // Raises one frame and waits until the encode thread has sent it and released the gate.
    public static (uint Duration, byte[] Frame) Deliver(LiveFeedPipeline pipeline, FakeFrameSource source,
        FakePeer peer, string path = "frame.png")
    {
        WaitUntilIdle(pipeline);
        source.Raise(path);
        var frame = peer.NextFrame();
        WaitUntilIdle(pipeline);
        return frame;
    }
}

internal sealed class FakeHostAddressResolver : IHostAddressResolver
{
    public IPAddress[] Result { get; set; } = [];

    public Exception? Failure { get; set; }

    public List<string> Lookups { get; } = [];

    public Task<IPAddress[]> ResolveAsync(string hostName, CancellationToken cancellationToken)
    {
        Lookups.Add(hostName);
        return Failure is null ? Task.FromResult(Result) : Task.FromException<IPAddress[]>(Failure);
    }
}

internal sealed class RecordingLogger<T> : ILogger<T>
{
    private readonly ConcurrentQueue<(LogLevel Level, string Message)> _entries = new();

    public IReadOnlyList<(LogLevel Level, string Message)> Entries => [.. _entries];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) => _entries.Enqueue((logLevel, formatter(state, exception)));

    public string Single(LogLevel level, string containing) =>
        Assert.Single(Entries, e => e.Level == level && e.Message.Contains(containing, StringComparison.Ordinal)).Message;
}
