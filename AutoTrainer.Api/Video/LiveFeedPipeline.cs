using System.Collections.Concurrent;
using AutoTrainer.Api.Contracts;
using AutoTrainer.Api.Options;

namespace AutoTrainer.Api.Video;

// Everything externally visible about a feed, published as one immutable snapshot so a reader never sees a
// half-updated set. AnnouncedLive is the last state raised through StatusChanged — the baseline for edge
// detection. It is not what discovery reports: it is not maintained while nobody is watching, so discovery
// recomputes freshness from LastSourceFrameUtc instead (IsFresh).
public sealed record LiveFeedState(DateTimeOffset? LastSourceFrameUtc, DateTimeOffset? LastEncodedFrameUtc,
    int? Width, int? Height, bool AnnouncedLive);

// One instance per feed: decodes each frame from its source once, encodes it once as VP8 and fans the encoded
// frame out to every subscribed peer.
//
// Ownership rule: the codec and the decoder's reusable bitmap are created, used and released only on the
// encode thread. Hub and peer-callback threads merely request teardown and keyframes; disposing an SKBitmap
// while the encode thread is drawing into it is an access violation, not an exception.
public partial class LiveFeedPipeline : IDisposable
{
    private static readonly TimeSpan StaleCheckPeriod = TimeSpan.FromSeconds(1);

    private readonly ILiveFrameSource _source;
    private readonly IVideoFrameDecoder _decoder;
    private readonly WebRtcOptions _options;
    private readonly TimeProvider _time;
    private readonly TimeSpan _staleAfter;
    private readonly ILogger<LiveFeedPipeline> _logger;

    private readonly ConcurrentDictionary<string, IWebRtcPeer> _subscribers = new();
    private readonly AutoResetEvent _signal = new(false);
    private readonly ITimer _staleTimer;

    // Guards every write to _state, subscriber-count transitions (which start and stop the staleness timer) and
    // the encode thread's creation. Readers of _state never take it.
    private readonly object _stateLock = new();
    private LiveFeedState _state = new(null, null, null, null, AnnouncedLive: false);
    private Thread? _thread;
    private volatile bool _stopping;

    // 1 while a frame is handed to the encode thread; a frame arriving meanwhile is dropped, never queued.
    private int _encoding;
    private string? _pendingPath;
    private int _keyFrameRequested;

    // Encode thread only.
    private VP8Codec? _codec;
    private int _codecWidth;
    private int _codecHeight;
    private long? _lastFrameTicks;

    public LiveFeedPipeline(string feedId, string displayName, ILiveFrameSource source, WebRtcOptions options,
        TimeProvider time, ILogger<LiveFeedPipeline> logger)
        : this(feedId, displayName, source, new SkiaFrameDecoder(options.DownscaleFactor), options, time, logger)
    {
    }

    internal LiveFeedPipeline(string feedId, string displayName, ILiveFrameSource source,
        IVideoFrameDecoder decoder, WebRtcOptions options, TimeProvider time, ILogger<LiveFeedPipeline> logger)
    {
        FeedId = feedId;
        DisplayName = displayName;
        _source = source;
        _decoder = decoder;
        _options = options;
        _time = time;
        _staleAfter = TimeSpan.FromSeconds(Math.Max(1, options.StaleAfterSeconds));
        _logger = logger;

        // Created stopped; it only runs while there is at least one subscriber.
        _staleTimer = time.CreateTimer(_ => CheckStale(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

        _source.FrameReady += OnFrameReady;
    }

    public string FeedId { get; }

    public string DisplayName { get; }

    public LiveFeedState Snapshot => Volatile.Read(ref _state);

    public int ViewerCount => _subscribers.Count;

    public event Action<LiveFeedStatusDto>? StatusChanged;

    internal bool EncodeInFlight => Volatile.Read(ref _encoding) != 0;

    internal bool KeyFramePending => Volatile.Read(ref _keyFrameRequested) != 0;

    public bool IsFresh(DateTimeOffset? lastSourceFrameUtc) =>
        lastSourceFrameUtc is { } last && _time.GetUtcNow() - last <= _staleAfter;

    public void AddSubscriber(string sessionId, IWebRtcPeer peer)
    {
        lock (_stateLock)
        {
            if (_stopping) { return; }

            _subscribers[sessionId] = peer;

            if (_subscribers.Count == 1)
            {
                _staleTimer.Change(StaleCheckPeriod, StaleCheckPeriod);
            }

            if (_thread is null)
            {
                _thread = new Thread(EncodeLoop)
                {
                    IsBackground = true,
                    Name = $"live-feed-{FeedId}",
                    Priority = ThreadPriority.BelowNormal   // must yield to acquisition on the Orin
                };
                _thread.Start();
            }
        }

        _signal.Set();
    }

    // Disposes nothing: the encode thread releases the codec and bitmap itself once it sees no subscribers.
    public void RemoveSubscriber(string sessionId)
    {
        lock (_stateLock)
        {
            if (_subscribers.TryRemove(sessionId, out _) && _subscribers.IsEmpty && !_stopping)
            {
                _staleTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }
        }

        _signal.Set();
    }

    // Safe from any thread: only records the request. The encode thread applies it immediately before the next
    // encode, and the flag survives codec construction and rebuilds.
    public void ForceKeyFrame() => Interlocked.Exchange(ref _keyFrameRequested, 1);

    internal void OnFrameReady(string path)
    {
        try
        {
            // Before any gate, so discovery can answer truthfully with nobody watching.
            RecordSourceFrame();

            // The subscriber check comes before the decode: the decode is the expensive step.
            if (_subscribers.IsEmpty || Interlocked.CompareExchange(ref _encoding, 1, 0) != 0)
            {
                return;
            }

            Volatile.Write(ref _pendingPath, path);
            _signal.Set();
        }
        catch (Exception ex)
        {
            LogFrameHandlerError(ex, FeedId);
        }
    }

    // Frame-source thread, first thing in the frame handler.
    internal void RecordSourceFrame()
    {
        lock (_stateLock)
        {
            var now = _time.GetUtcNow();
            var previous = _state;

            // A gap longer than the stale window means the feed was stale just before this frame, whether or
            // not the timer announced it: with nobody watching there is no timer, and a client that read "not
            // live" from discovery must still be told of the recovery.
            var becameLive = !previous.AnnouncedLive
                || previous.LastSourceFrameUtc is not { } last
                || now - last > _staleAfter;

            Volatile.Write(ref _state, previous with { LastSourceFrameUtc = now, AnnouncedLive = true });

            if (becameLive)
            {
                StatusChanged?.Invoke(new LiveFeedStatusDto(FeedId, true, now));
            }
        }
    }

    // Encode thread, after a successful encode.
    internal void RecordEncodedFrame(int width, int height)
    {
        lock (_stateLock)
        {
            Volatile.Write(ref _state,
                _state with { LastEncodedFrameUtc = _time.GetUtcNow(), Width = width, Height = height });
        }
    }

    // Staleness timer tick. Only an absent frame goes unannounced by the frame handler, so only the timer
    // announces stale. StatusChanged is raised inside the lock so event order matches state order; its handler
    // must not block.
    private void CheckStale()
    {
        lock (_stateLock)
        {
            var previous = _state;
            if (previous.AnnouncedLive && previous.LastSourceFrameUtc is { } last
                && _time.GetUtcNow() - last > _staleAfter)
            {
                Volatile.Write(ref _state, previous with { AnnouncedLive = false });
                StatusChanged?.Invoke(new LiveFeedStatusDto(FeedId, false, last));
            }
        }
    }

    // The single construction path for every codec, first and rebuilt, so the configured settings cannot be
    // applied in one path and missed in another. internal virtual is the test seam.
    internal virtual VP8Codec CreateCodec() => new()
    {
        // VP8Codec defaults to 30. Without this the stream is not all-keyframe and join latency grows.
        KeyframeIntervalFrames = Math.Max(1, _options.KeyframeIntervalFrames),
        BaseQIndex = Math.Clamp(_options.BaseQIndex, 0, 127)
    };

    private void EncodeLoop()
    {
        while (true)
        {
            _signal.WaitOne();

            if (_stopping) { break; }

            var path = Interlocked.Exchange(ref _pendingPath, null);
            try
            {
                if (_subscribers.IsEmpty)
                {
                    Park();
                }
                else if (path is not null)
                {
                    EncodeFrame(path);
                }
            }
            catch (Exception ex)
            {
                LogEncodeError(ex, FeedId);
            }
            finally
            {
                if (path is not null)
                {
                    Volatile.Write(ref _encoding, 0);
                }
            }
        }

        Park();
    }

    private void Park()
    {
        _codec?.Dispose();
        _codec = null;
        _decoder.Release();
        _lastFrameTicks = null;
    }

    private void EncodeFrame(string path)
    {
        DecodedFrame? decoded;
        try
        {
            decoded = _decoder.Decode(path);
        }
        catch (Exception ex)
        {
            LogDecodeFailed(ex, path);
            return;
        }

        if (decoded is not { } frame)
        {
            // Expected for the occasional PNG caught mid-write by the unguarded rescan path; wait for the next.
            LogFrameUndecodable(path);
            return;
        }

        if (_codec is null || frame.Width != _codecWidth || frame.Height != _codecHeight)
        {
            if (_codec is not null)
            {
                LogEncoderReinitialised(FeedId, _codecWidth, _codecHeight, frame.Width, frame.Height);
                _codec.Dispose();
            }

            _codec = CreateCodec();
            (_codecWidth, _codecHeight) = (frame.Width, frame.Height);

            // VP8 takes a mid-stream resolution change on a keyframe without renegotiation.
            _codec.ForceKeyFrame();
        }

        if (Interlocked.Exchange(ref _keyFrameRequested, 0) == 1)
        {
            _codec.ForceKeyFrame();
        }

        // Not EncodeVideoFaster: it throws NotImplementedException in this codec.
        var encoded = _codec.EncodeVideo(frame.Width, frame.Height, frame.Bgra, VideoPixelFormatsEnum.Bgra,
            VideoCodecsEnum.VP8);

        if (encoded is null || encoded.Length == 0)
        {
            return;
        }

        var durationRtpUnits = NextDurationRtpUnits();

        RecordEncodedFrame(frame.Width, frame.Height);

        foreach (var peer in _subscribers.Values)
        {
            try
            {
                peer.SendVideo(durationRtpUnits, encoded);
            }
            catch (Exception ex)
            {
                LogSendFailed(ex, FeedId);
            }
        }
    }

    // The duration sent with frame N sets the RTP timestamp of frame N+1 (SendVp8Frame stamps the current
    // timestamp, then advances it), so it has to be a prediction: the most recently observed gap.
    private uint NextDurationRtpUnits()
    {
        var now = _time.GetTimestamp();
        uint durationRtpUnits;

        if (_lastFrameTicks is not { } last)
        {
            // Never derive this from a zero tick count: timestamps run from an arbitrary epoch, so the elapsed
            // time would clamp to 10 s and place the second frame ten seconds after the first.
            durationRtpUnits = (uint)Math.Max(1, _options.NominalFrameIntervalMs) * 90;
        }
        else
        {
            var elapsedMs = (uint)Math.Min(_time.GetElapsedTime(last, now).TotalMilliseconds, uint.MaxValue);
            durationRtpUnits = Math.Clamp(elapsedMs, 1u, 10000u) * 90;   // 90 kHz clock
        }

        _lastFrameTicks = now;
        return durationRtpUnits;
    }

    public void Dispose()
    {
        _source.FrameReady -= OnFrameReady;

        Thread? thread;
        lock (_stateLock)
        {
            _stopping = true;
            thread = _thread;
            _staleTimer.Dispose();
        }

        _signal.Set();

        // Only dispose the signal once the encode thread is known to have exited, or its next wait would throw
        // on a background thread and take the process down.
        if (thread is null || thread.Join(TimeSpan.FromSeconds(5)))
        {
            _signal.Dispose();
        }

        GC.SuppressFinalize(this);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Live feed {feedId} frame handler failed")]
    private partial void LogFrameHandlerError(Exception ex, string feedId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Live feed {feedId} encode failed")]
    private partial void LogEncodeError(Exception ex, string feedId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Could not decode frame {path}")]
    private partial void LogDecodeFailed(Exception ex, string path);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Frame {path} is not a decodable image yet; waiting for the next")]
    private partial void LogFrameUndecodable(string path);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Live feed {feedId} frame size changed from {oldWidth}x{oldHeight} to {newWidth}x{newHeight}; encoder rebuilt")]
    private partial void LogEncoderReinitialised(string feedId, int oldWidth, int oldHeight, int newWidth, int newHeight);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Live feed {feedId} failed to send a frame to one peer")]
    private partial void LogSendFailed(Exception ex, string feedId);
}
