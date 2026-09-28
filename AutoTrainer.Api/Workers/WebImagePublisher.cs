namespace AutoTrainer.Api.Workers;

// Decides when a newly appeared web image may be published. Two independent proofs of completion, whichever
// comes first:
//  - the file passes the completeness check, polled from the moment it appears;
//  - the next file appears. The producer writes one file at a time, so it has finished the previous one.
// The second alone is what the watcher used to rely on, which puts every image a full capture interval behind.
//
// Claiming and publishing happen under one lock, so each image is published at most once and never after a
// newer one. Published handlers therefore run under that lock and must not block.
internal sealed class WebImagePublisher(Func<string, bool> isComplete, TimeProvider time)
{
    // The producer takes tens of milliseconds to write a frame; this makes the added latency a fraction of that.
    internal static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(10);

    // A file that never completes (the producer died mid-write) stops being polled. If a newer file ever
    // appears, the fallback publishes it anyway, as it always has.
    internal static readonly TimeSpan GiveUpAfter = TimeSpan.FromSeconds(10);

    private readonly object _lock = new();
    private string? _unpublished;

    public event Action<string>? Published;

    public void OnImageAppeared(string path)
    {
        lock (_lock)
        {
            if (_unpublished == path) { return; }

            if (_unpublished is { } finished)
            {
                Published?.Invoke(finished);
            }

            _unpublished = path;
        }

        _ = WaitForCompletionAsync(path);
    }

    private async Task WaitForCompletionAsync(string path)
    {
        var started = time.GetTimestamp();

        while (time.GetElapsedTime(started) < GiveUpAfter)
        {
            // Checked outside the lock so file I/O never holds up a newer image; the claim below re-checks.
            if (!IsUnpublished(path)) { return; }

            if (isComplete(path))
            {
                lock (_lock)
                {
                    if (_unpublished != path) { return; }

                    _unpublished = null;
                    Published?.Invoke(path);
                }

                return;
            }

            await Task.Delay(PollInterval, time);
        }
    }

    private bool IsUnpublished(string path)
    {
        lock (_lock)
        {
            return _unpublished == path;
        }
    }
}
