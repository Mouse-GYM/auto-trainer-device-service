namespace AutoTrainer.Api.Contracts;

// Two timestamps, deliberately. LastSourceFrameUtc is when the producer last wrote a frame and is what
// IsAvailable/IsLive are derived from; it advances even with no viewer and even if every decode fails.
// LastEncodedFrameUtc is when a frame was last successfully encoded and sent, and is null until that happens.
// Width/Height are the padded, encoded dimensions (a multiple of 16), null until the first encode.
public sealed record LiveFeedDescriptor(string FeedId, string DisplayName, bool IsAvailable, bool IsLive,
    DateTimeOffset? LastSourceFrameUtc, DateTimeOffset? LastEncodedFrameUtc,
    int? Width, int? Height, int ViewerCount, int MaxViewers);

public sealed record LiveFeedStatusDto(string FeedId, bool IsLive, DateTimeOffset? LastSourceFrameUtc);

public sealed record LiveFeedOffer(string FeedId, string Sdp);

public sealed record LiveFeedAnswer(string FeedId, string SessionId, string Sdp);

public enum LiveFeedStartStatus
{
    Ok,
    Disabled,
    UnknownFeed,
    AtCapacity,
    InvalidOffer,
    Failed
}

// Session start has five expected failure modes and none of them is exceptional, so the result carries the
// outcome rather than throwing. Answer is non-null if and only if Status is Ok.
public sealed record LiveFeedStartResult(LiveFeedStartStatus Status, string? Message, LiveFeedAnswer? Answer)
{
    public static LiveFeedStartResult Success(LiveFeedAnswer answer) => new(LiveFeedStartStatus.Ok, null, answer);

    public static LiveFeedStartResult Failure(LiveFeedStartStatus status, string message) =>
        new(status, message, null);
}

// Candidate and SdpMLineIndex are nullable because browsers signal end-of-candidates with a null or empty
// candidate and a null index. A non-nullable ushort would fail SignalR deserialization before any guard
// inside the hub method could run.
public sealed record LiveFeedIceCandidate(string SessionId, string? Candidate, string? SdpMid, ushort? SdpMLineIndex);
