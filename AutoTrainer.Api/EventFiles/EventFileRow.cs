using AutoTrainer.Api.ApiTypes;

namespace AutoTrainer.Api.EventFiles;

// One parsed row of an hourly event file. LocalTime is the producer's naive local wall clock, exact to the
// microsecond; Data is the raw Python repr of the event context.
internal sealed record EventFileRow(int Line, ApiEventKind Kind, bool EventIdMatches, DateTime LocalTime, long Index,
    string Data, int Repeat)
{
    private static readonly string[] TimeFormats = ["yyyy-MM-dd HH:mm:ss.ffffff", "yyyy-MM-dd HH:mm:ss"];

    // Never throws for a malformed row. `kind` is set as soon as EventName resolves, even when a later column fails,
    // so a malformed row is still counted under its kind. The kind comes from EventName, as the producer team's own
    // parser does; a differing EventId is reported but not fatal.
    public static bool TryParse(EventCsvRecord record, EventFileColumns columns, out EventFileRow? row,
        out ApiEventKind? kind, out string? problem)
    {
        row = null;
        kind = null;

        if (!columns.TryGet(record, columns.EventName, "EventName", out var eventName, out problem))
            return false;

        if (!TryResolveKind(eventName!, out var parsed))
        {
            problem = $"unknown event kind '{eventName}'";
            return false;
        }

        kind = parsed;

        if (!columns.TryGet(record, columns.EventId, "EventId", out var eventIdText, out problem)
            || !columns.TryGet(record, columns.Time, "Time", out var timeText, out problem)
            || !columns.TryGet(record, columns.Index, "Index", out var indexText, out problem)
            || !columns.TryGet(record, columns.Data, "Data", out var data, out problem))
            return false;

        if (!int.TryParse(eventIdText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var eventId))
            return Fail("EventId", eventIdText!, out problem);
        if (!DateTime.TryParseExact(timeText, TimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None,
                out var localTime))
            return Fail("Time", timeText!, out problem);
        if (!long.TryParse(indexText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
            return Fail("Index", indexText!, out problem);

        var repeat = 0;
        if (columns.Repeat is { } repeatColumn)
        {
            if (!columns.TryGet(record, repeatColumn, "Repeat", out var repeatText, out problem))
                return false;
            if (!int.TryParse(repeatText, NumberStyles.Integer, CultureInfo.InvariantCulture, out repeat))
                return Fail("Repeat", repeatText!, out problem);
        }

        row = new EventFileRow(record.Line, parsed, eventId == (int)parsed, localTime, index, data!, repeat);
        problem = null;
        return true;
    }

    // EventName is str(kind), "ApiEventKind.sessionStarted"; the member name after the last '.' resolves the kind.
    public static bool TryResolveKind(string eventName, out ApiEventKind kind)
    {
        kind = default;
        var name = eventName[(eventName.LastIndexOf('.') + 1)..];
        return name.Length > 0 && char.IsLetter(name[0]) && name.All(char.IsLetterOrDigit)
            && Enum.TryParse(name, ignoreCase: true, out kind) && Enum.IsDefined(kind);
    }

    private static bool Fail(string column, string text, out string? problem)
    {
        problem = $"{column} '{text}' does not parse";
        return false;
    }
}

// Column positions, by header name. Time, Index, EventId, EventName and Data are required; Repeat is optional.
internal sealed class EventFileColumns
{
    private EventFileColumns(int time, int index, int eventId, int eventName, int data, int? repeat)
    {
        Time = time;
        Index = index;
        EventId = eventId;
        EventName = eventName;
        Data = data;
        Repeat = repeat;
    }

    public int Time { get; }
    public int Index { get; }
    public int EventId { get; }
    public int EventName { get; }
    public int Data { get; }
    public int? Repeat { get; }

    public static bool TryCreate(EventCsvRecord header, out EventFileColumns? columns, out string? problem)
    {
        columns = null;
        var positions = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < header.Fields.Count; i++)
            positions.TryAdd(header.Fields[i], i);

        string[] required = ["Time", "Index", "EventId", "EventName", "Data"];
        var missing = required.Where(r => !positions.ContainsKey(r)).ToList();
        if (missing.Count > 0)
        {
            problem = $"header is missing {string.Join(", ", missing)}";
            return false;
        }

        columns = new EventFileColumns(positions["Time"], positions["Index"], positions["EventId"],
            positions["EventName"], positions["Data"], positions.TryGetValue("Repeat", out var r) ? r : null);
        problem = null;
        return true;
    }

    public bool TryGet(EventCsvRecord record, int column, string name, out string? value, out string? problem)
    {
        if (column < record.Fields.Count)
        {
            value = record.Fields[column];
            problem = null;
            return true;
        }

        value = null;
        problem = $"record has no {name} column";
        return false;
    }
}
