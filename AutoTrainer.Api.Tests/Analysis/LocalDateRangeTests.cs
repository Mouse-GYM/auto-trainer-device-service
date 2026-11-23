using AutoTrainer.Api.Analysis;
using Xunit;

namespace AutoTrainer.Api.Tests.Analysis;

public class LocalDateRangeTests
{
    private static readonly TimeZoneInfo UtcMinus7 =
        TimeZoneInfo.CreateCustomTimeZone("UTC-7", TimeSpan.FromHours(-7), "UTC-7", "UTC-7");

    private static readonly TimeZoneInfo Denver = TimeZoneInfo.FindSystemTimeZoneById("America/Denver");

    private static LocalDateRange Range(DateOnly a, DateOnly b)
    {
        Assert.True(LocalDateRange.TryCreate(a, b, out var range));
        return range;
    }

    private static DateTime Utc(int year, int month, int day, int hour) => new(year, month, day, hour, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void TryCreate_SwapsReversedDates()
    {
        var range = Range(new DateOnly(2026, 11, 6), new DateOnly(2026, 11, 4));

        Assert.Equal(new DateOnly(2026, 11, 4), range.Start);
        Assert.Equal(new DateOnly(2026, 11, 6), range.End);
        Assert.Equal(3, range.DayCount);
        Assert.Equal([new DateOnly(2026, 11, 4), new DateOnly(2026, 11, 5), new DateOnly(2026, 11, 6)], range.Days());
    }

    [Fact]
    public void SingleDay_HasOneDay()
    {
        var day = new DateOnly(2026, 11, 4);
        var range = Range(day, day);

        Assert.Equal(1, range.DayCount);
        Assert.Equal([day], range.Days());
    }

    [Fact]
    public void TryCreate_RejectsDatesWhoseBoundsCannotBeRepresented()
    {
        Assert.False(LocalDateRange.TryCreate(new DateOnly(1, 1, 1), new DateOnly(2026, 1, 1), out _));
        Assert.False(LocalDateRange.TryCreate(new DateOnly(2026, 1, 1), new DateOnly(9999, 12, 31), out _));
        Assert.True(LocalDateRange.TryCreate(LocalDateRange.MinDate, LocalDateRange.MaxDate, out _));
    }

    [Fact]
    public void FixedZone_BoundsAreLocalMidnights()
    {
        var day = new DateOnly(2026, 11, 4);
        var range = Range(day, day);

        var from = range.FromUtc(UtcMinus7);
        var to = range.ToUtc(UtcMinus7);

        Assert.Equal(Utc(2026, 11, 4, 7), from);
        Assert.Equal(Utc(2026, 11, 5, 7), to);
        Assert.Equal(DateTimeKind.Utc, from.Kind);
        Assert.Equal(DateTimeKind.Utc, to.Kind);
    }

    [Fact]
    public void FallBackDay_Is25Hours()
    {
        var day = new DateOnly(2026, 11, 1);
        var range = Range(day, day);

        Assert.Equal(Utc(2026, 11, 1, 6), range.FromUtc(Denver));
        Assert.Equal(Utc(2026, 11, 2, 7), range.ToUtc(Denver));
    }

    [Fact]
    public void SpringForwardDay_Is23Hours()
    {
        var day = new DateOnly(2026, 3, 8);
        var range = Range(day, day);

        Assert.Equal(Utc(2026, 3, 8, 7), range.FromUtc(Denver));
        Assert.Equal(Utc(2026, 3, 9, 6), range.ToUtc(Denver));
    }

    [Fact]
    public void MidnightSkippedByDst_ShiftsForwardInsteadOfThrowing()
    {
        var rule = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(DateTime.MinValue.Date, DateTime.MaxValue.Date,
            TimeSpan.FromHours(1),
            TimeZoneInfo.TransitionTime.CreateFixedDateRule(new DateTime(1, 1, 1, 0, 0, 0), 3, 10),
            TimeZoneInfo.TransitionTime.CreateFixedDateRule(new DateTime(1, 1, 1, 2, 0, 0), 10, 1));
        var zone = TimeZoneInfo.CreateCustomTimeZone("MidnightGap", TimeSpan.Zero, "MidnightGap", "Std", "Dst", [rule]);
        var day = new DateOnly(2026, 3, 10);

        var from = Range(day, day).FromUtc(zone);

        // 00:00Z is 01:00 local daylight time, the first instant that exists that day.
        Assert.Equal(Utc(2026, 3, 10, 0), from);
    }

    [Theory]
    [InlineData(DateTimeKind.Utc)]
    [InlineData(DateTimeKind.Unspecified)]
    public void LocalDate_TreatsInputAsUtc(DateTimeKind kind)
    {
        var value = new DateTime(2026, 11, 5, 5, 0, 0, kind);

        Assert.Equal(new DateOnly(2026, 11, 4), LocalDateRange.LocalDate(value, UtcMinus7));
    }
}
