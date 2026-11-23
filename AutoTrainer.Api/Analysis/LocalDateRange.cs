namespace AutoTrainer.Api.Analysis;

// An inclusive range of local calendar dates, with Start <= End, and the UTC instants that bound it.
public readonly struct LocalDateRange
{
    // Local midnight is up to 14 h away from UTC, so the first and last calendar days of DateTime cannot be turned
    // into UTC bounds in every zone.
    public static readonly DateOnly MinDate = new(1, 1, 2);
    public static readonly DateOnly MaxDate = new(9999, 12, 30);

    private LocalDateRange(DateOnly start, DateOnly end)
    {
        Start = start;
        End = end;
    }

    public DateOnly Start { get; }
    public DateOnly End { get; }

    public int DayCount => End.DayNumber - Start.DayNumber + 1;

    // Reversed dates are swapped, as FindTrials.py does. False when either date is outside [MinDate, MaxDate].
    public static bool TryCreate(DateOnly a, DateOnly b, out LocalDateRange range)
    {
        var (start, end) = a <= b ? (a, b) : (b, a);
        range = new LocalDateRange(start, end);
        return start >= MinDate && end <= MaxDate;
    }

    public IEnumerable<DateOnly> Days()
    {
        for (var day = Start; day <= End; day = day.AddDays(1))
            yield return day;
    }

    public DateTime FromUtc(TimeZoneInfo zone) => LocalMidnightUtc(Start, zone);

    // Exclusive upper bound: local midnight at the start of the day after End.
    public DateTime ToUtc(TimeZoneInfo zone) => LocalMidnightUtc(End.AddDays(1), zone);

    public static DateOnly LocalDate(DateTime utc, TimeZoneInfo zone) =>
        // Values read back from SQLite are Unspecified; they are UTC by convention.
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone));

    // GetUtcOffset handles 23- and 25-hour days, and for a midnight skipped by a DST jump it returns the standard
    // offset, which lands on the first valid instant (pandas' nonexistent='shift_forward') instead of throwing.
    private static DateTime LocalMidnightUtc(DateOnly day, TimeZoneInfo zone)
    {
        var local = day.ToDateTime(TimeOnly.MinValue);
        return DateTime.SpecifyKind(local - zone.GetUtcOffset(local), DateTimeKind.Utc);
    }
}
