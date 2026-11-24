using AutoTrainer.Api.EventFiles;
using Xunit;

namespace AutoTrainer.Api.Tests.EventFiles;

public class EventCsvReaderTests
{
    private static List<EventCsvRecord> Read(string text) => EventCsvReader.Read(new StringReader(text)).ToList();

    [Fact]
    public void ReadsTheProducersHeaderAndFirstRows()
    {
        const string text = "\"Time\",\"Index\",\"EventId\",\"EventName\",\"Data\",\"Repeat\"\n" +
            "\"2026-11-11 00:00:01.015999\",549851034278453,1811,\"ApiEventKind.dayStarted\",\"{'date': 1794380400.0, 'day_path': '/home/autotrainer/Documents/RawDataLocal/20261111/agx003'}\",0\n";

        var records = Read(text);

        Assert.Equal(["Time", "Index", "EventId", "EventName", "Data", "Repeat"], records[0].Fields);
        Assert.Equal(["2026-11-11 00:00:01.015999", "549851034278453", "1811", "ApiEventKind.dayStarted",
            "{'date': 1794380400.0, 'day_path': '/home/autotrainer/Documents/RawDataLocal/20261111/agx003'}", "0"],
            records[1].Fields);
        Assert.Equal((1, 2), (records[0].Line, records[1].Line));
    }

    [Fact]
    public void DoubledQuotes_AndBackslashEscapes_InQuotedAndUnquotedFields()
    {
        var record = Read("\"say \"\"hi\"\"\",\"a\\\\b\",\"c\\\"d\",x\\,y\n").Single();

        Assert.Equal(["say \"hi\"", "a\\b", "c\"d", "x,y"], record.Fields);
    }

    [Fact]
    public void CrlfAndLf_LineBreaksInsideQuotes_AndBlankLines()
    {
        var records = Read("a,b\r\n\r\n\"multi\nline\",c\n\nd,e");

        Assert.Equal(3, records.Count);
        Assert.Equal(["a", "b"], records[0].Fields);
        Assert.Equal(["multi\nline", "c"], records[1].Fields);
        Assert.Equal(3, records[1].Line);
        Assert.Equal(6, records[2].Line);
    }

    [Fact]
    public void StrayQuoteInAnUnquotedField_IsKept()
    {
        Assert.Equal(["ab\"c", "d"], Read("ab\"c,d\n").Single().Fields);
    }

    [Fact]
    public void UnterminatedQuote_ThrowsWithTheRecordsLine()
    {
        var ex = Assert.Throws<EventCsvException>(() => Read("a,b\n\"open,c\nmore"));
        Assert.Equal(2, ex.Line);
    }
}
