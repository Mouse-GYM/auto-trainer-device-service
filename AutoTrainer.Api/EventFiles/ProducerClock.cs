namespace AutoTrainer.Api.EventFiles;

// Converts the producer's naive local wall clock to UTC in the device-local zone. The file's str(datetime) drops
// the DST fold, so a time in the repeated fall-back hour cannot be placed (and one in the spring-forward gap
// cannot exist); either is a row problem and the row is skipped, about one hour a year.
internal sealed class ProducerClock(TimeZoneInfo zone)
{
    public bool TryToUtc(DateTime local, out DateTime utc, out string? problem, out bool ambiguous)
    {
        utc = default;
        ambiguous = false;
        var unspecified = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);

        if (zone.IsInvalidTime(unspecified))
        {
            problem = $"{local:yyyy-MM-dd HH:mm:ss.ffffff} does not exist in {zone.Id}";
            return false;
        }

        if (zone.IsAmbiguousTime(unspecified))
        {
            ambiguous = true;
            problem = $"{local:yyyy-MM-dd HH:mm:ss.ffffff} falls in the repeated hour in {zone.Id}; skipped";
            return false;
        }

        utc = TimeZoneInfo.ConvertTimeToUtc(unspecified, zone);
        problem = null;
        return true;
    }
}
