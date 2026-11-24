namespace AutoTrainer.Api.Data;

// The single rounding both the live path and the event-file path use, so one event gets one OccurredAt.
public static class EventTime
{
    // ApiEvent.When is the producer's datetime.now().timestamp(): whole seconds plus microsecond / 1e6. The double
    // is within 0.12 µs of that sum, so rounding recovers the exact microsecond the event file prints. Rounding
    // When * 1000 directly instead lands on the other side of an exact half about once in two thousand events.
    public static DateTime FromEpoch(double epochSeconds)
    {
        var seconds = Math.Floor(epochSeconds);
        var micros = (long)Math.Round((epochSeconds - seconds) * 1_000_000);
        return RoundToMilliseconds(
            DateTime.UnixEpoch.AddTicks((long)seconds * TimeSpan.TicksPerSecond + micros * 10));
    }

    // Half to even on ticks.
    public static DateTime RoundToMilliseconds(DateTime utc)
    {
        const long tick = TimeSpan.TicksPerMillisecond;
        var ms = Math.DivRem(utc.Ticks, tick, out var remainder);
        if (remainder > tick / 2 || (remainder == tick / 2 && (ms & 1) == 1))
            ms++;
        return new DateTime(ms * tick, DateTimeKind.Utc);
    }
}
