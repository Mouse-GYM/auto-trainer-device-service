using AutoTrainer.Api.ApiTypes;
using AutoTrainer.Api.EventFiles;
using Xunit;

namespace AutoTrainer.Api.Tests.EventFiles;

public class EventFileRowTests
{
    private static EventFileColumns Columns(params string[] header)
    {
        Assert.True(EventFileColumns.TryCreate(new EventCsvRecord(1, header), out var columns, out _));
        return columns!;
    }

    private static readonly EventFileColumns Standard =
        Columns("Time", "Index", "EventId", "EventName", "Data", "Repeat");

    private static (bool Ok, EventFileRow? Row, ApiEventKind? Kind, string? Problem) Parse(EventFileColumns columns,
        params string[] fields)
    {
        var ok = EventFileRow.TryParse(new EventCsvRecord(2, fields), columns, out var row, out var kind, out var problem);
        return (ok, row, kind, problem);
    }

    [Fact]
    public void HeaderMapping_ReorderedAndExtraColumns_AndRepeatOptional()
    {
        var columns = Columns("Extra", "Data", "EventName", "EventId", "Index", "Time");
        var (ok, row, _, _) = Parse(columns, "x", "None", "ApiEventKind.dayStarted", "1811", "5",
            "2026-11-11 00:00:01.015999");

        Assert.True(ok);
        Assert.Equal((ApiEventKind.DayStarted, 5L, 0, "None"), (row!.Kind, row.Index, row.Repeat, row.Data));
        Assert.Null(columns.Repeat);
    }

    [Fact]
    public void MissingDataColumn_IsAFileProblem()
    {
        Assert.False(EventFileColumns.TryCreate(new EventCsvRecord(1, ["Time", "Index", "EventId", "EventName"]),
            out _, out var problem));
        Assert.Contains("Data", problem);
    }

    [Fact]
    public void Time_WithAndWithoutAFraction()
    {
        Assert.Equal(new DateTime(2026, 11, 11, 0, 0, 1).AddTicks(159990),
            Parse(Standard, "2026-11-11 00:00:01.015999", "1", "1811", "ApiEventKind.dayStarted", "None", "0").Row!.LocalTime);
        Assert.Equal(new DateTime(2026, 11, 11, 0, 0, 1),
            Parse(Standard, "2026-11-11 00:00:01", "1", "1811", "ApiEventKind.dayStarted", "None", "0").Row!.LocalTime);
    }

    [Fact]
    public void KindByName_WithEventIdMatches()
    {
        Assert.True(Parse(Standard, "2026-11-11 00:00:01", "1", "1811", "ApiEventKind.dayStarted", "None", "0").Row!
            .EventIdMatches);
        Assert.False(Parse(Standard, "2026-11-11 00:00:01", "1", "1", "ApiEventKind.dayStarted", "None", "0").Row!
            .EventIdMatches);
    }

    [Theory]
    [InlineData("ApiEventKind.noSuchKind")]
    [InlineData("ApiEventKind.1811")]
    [InlineData("")]
    public void UnknownOrNumericName_IsAProblem_WithNoKind(string name)
    {
        var (ok, _, kind, problem) = Parse(Standard, "2026-11-11 00:00:01", "1", "1811", name, "None", "0");

        Assert.False(ok);
        Assert.Null(kind);
        Assert.Contains("unknown event kind", problem);
    }

    [Theory]
    [InlineData("2026-11-11 00:00:01", "x", "1", "0")]
    [InlineData("2026-11-11 00:00:01", "1", "99999999999", "0")]
    [InlineData("2026-11-11 00:00:01", "1", "1811", "z")]
    [InlineData("11/11/2026", "1", "1811", "0")]
    public void MalformedScalars_AreRowProblems_CountedUnderTheKind(string time, string index, string eventId,
        string repeat)
    {
        var (ok, _, kind, problem) = Parse(Standard, time, index, eventId, "ApiEventKind.dayStarted", "None", repeat);

        Assert.False(ok);
        Assert.Equal(ApiEventKind.DayStarted, kind);
        Assert.NotNull(problem);
    }

    [Fact]
    public void ShortRecord_IsARowProblem()
    {
        var (ok, _, kind, problem) = Parse(Standard, "2026-11-11 00:00:01", "1", "1811", "ApiEventKind.dayStarted");

        Assert.False(ok);
        Assert.Equal(ApiEventKind.DayStarted, kind);
        Assert.Contains("Data", problem);
    }
}
