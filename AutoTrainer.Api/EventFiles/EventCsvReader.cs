using System.Text;

namespace AutoTrainer.Api.EventFiles;

// One record of an event file. Line is the 1-based line the record starts on.
internal sealed record EventCsvRecord(int Line, IReadOnlyList<string> Fields);

internal sealed class EventCsvException(int line, string message) : Exception(message)
{
    public int Line { get; } = line;
}

// Reads the dialect the producer's FileEventPlugin writes with Python's csv module: quotechar '"', escapechar '\',
// QUOTE_NONNUMERIC (numbers unquoted) and doublequote. Inside quotes "" is a quote and line breaks are data; a
// backslash makes the next character literal in quoted and unquoted fields alike; a stray quote inside an unquoted
// field is kept, as Python's non-strict reader does.
internal static class EventCsvReader
{
    public static IEnumerable<EventCsvRecord> Read(TextReader reader)
    {
        var line = 1;
        var recordLine = 1;
        var fields = new List<string>();
        var field = new StringBuilder();
        var inQuotes = false;
        var atFieldStart = true;
        var hasContent = false;

        while (true)
        {
            var c = reader.Read();

            if (c == -1)
            {
                if (inQuotes)
                    throw new EventCsvException(recordLine, "Quoted field is not closed before the end of the file.");

                if (hasContent)
                {
                    fields.Add(field.ToString());
                    yield return new EventCsvRecord(recordLine, fields);
                }

                yield break;
            }

            var ch = (char)c;

            if (inQuotes)
            {
                switch (ch)
                {
                    case '"' when reader.Peek() == '"':
                        reader.Read();
                        field.Append('"');
                        break;
                    case '"':
                        inQuotes = false;
                        break;
                    case '\\':
                        field.Append(ReadEscaped(reader, ref line, recordLine));
                        break;
                    default:
                        if (ch == '\n')
                            line++;
                        field.Append(ch);
                        break;
                }

                continue;
            }

            switch (ch)
            {
                case ',':
                    fields.Add(field.ToString());
                    field.Clear();
                    atFieldStart = true;
                    hasContent = true;
                    break;

                case '\r' when reader.Peek() == '\n':
                    break;

                case '\r':
                case '\n':
                    if (hasContent)
                    {
                        fields.Add(field.ToString());
                        yield return new EventCsvRecord(recordLine, fields);
                        fields = [];
                        field.Clear();
                    }

                    line++;
                    recordLine = line;
                    atFieldStart = true;
                    hasContent = false;
                    break;

                case '"' when atFieldStart:
                    inQuotes = true;
                    atFieldStart = false;
                    hasContent = true;
                    break;

                case '\\':
                    field.Append(ReadEscaped(reader, ref line, recordLine));
                    atFieldStart = false;
                    hasContent = true;
                    break;

                default:
                    field.Append(ch);
                    atFieldStart = false;
                    hasContent = true;
                    break;
            }
        }
    }

    private static char ReadEscaped(TextReader reader, ref int line, int recordLine)
    {
        var next = reader.Read();
        if (next == -1)
            throw new EventCsvException(recordLine, "Escape character at the end of the file.");
        if (next == '\n')
            line++;
        return (char)next;
    }
}
