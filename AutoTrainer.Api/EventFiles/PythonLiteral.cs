using System.Buffers;
using System.Text;
using System.Text.RegularExpressions;

namespace AutoTrainer.Api.EventFiles;

internal sealed class PythonLiteralException(string message, int position) : FormatException(message)
{
    public int Position { get; } = position;
}

// Turns an event file's Data column (Python's repr of the event context) into exactly the JSON the wire carries:
// the RPC path sends humps.camelize(prepare_for_serialization(event)), so keys are camelized at every depth, enums
// become their value, UUIDs strings, tuples arrays, dataclasses mappings, and NaN and ±inf null.
internal static partial class PythonLiteral
{
    private const int MaxDepth = 64;

    // Null for a top-level None (the event carried no context); otherwise the JSON element.
    public static JsonElement? ToJson(string repr)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            var parser = new Parser(repr, writer);
            parser.ParseDocument();
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.ValueKind == JsonValueKind.Null ? null : document.RootElement.Clone();
    }

    // Mirrors humps.camelize: a key with no lower-case letter, or of digits only, is left alone; otherwise the first
    // character is lower-cased unless the first two are upper case, and each run of '-'/'_' after a non-separator is
    // dropped with the following character upper-cased.
    public static string Camelize(string key)
    {
        if (key.Length == 0 || IsUpper(key) || key.All(char.IsDigit))
            return key;

        var s = IsUpper(key[..Math.Min(2, key.Length)]) ? key : char.ToLowerInvariant(key[0]) + key[1..];
        return SeparatorRun().Replace(s, m => char.ToUpperInvariant(m.Value[^1]).ToString());
    }

    // Python's str.isupper: at least one cased character, and none in lower case.
    private static bool IsUpper(string s) =>
        s.Any(c => char.IsUpper(c) || char.IsLower(c)) && !s.Any(char.IsLower);

    [GeneratedRegex(@"(?<=[^\-_])[\-_]+[^\-_]")]
    private static partial Regex SeparatorRun();

    private sealed class Parser(string text, Utf8JsonWriter writer)
    {
        private int _pos;

        public void ParseDocument()
        {
            SkipWhitespace();
            ParseValue(0);
            SkipWhitespace();
            if (_pos != text.Length)
                throw Error("Unexpected trailing input");
        }

        private void ParseValue(int depth)
        {
            if (depth > MaxDepth)
                throw Error("Nesting is too deep");

            SkipWhitespace();
            if (_pos >= text.Length)
                throw Error("Unexpected end of input");

            var c = text[_pos];
            switch (c)
            {
                case '\'' or '"':
                    writer.WriteStringValue(ReadString());
                    return;
                case '[':
                    ParseSequence(']', depth);
                    return;
                case '(':
                    ParseSequence(')', depth);
                    return;
                case '{':
                    ParseDict(depth);
                    return;
                case '<':
                    ParseEnum(depth, asKey: false);
                    return;
                case '-' or '+' or '.' or (>= '0' and <= '9'):
                    WriteNumber();
                    return;
            }

            if (char.IsLetter(c) || c == '_')
            {
                ParseNameValue(depth);
                return;
            }

            throw Error($"Unexpected character '{c}'");
        }

        private void ParseNameValue(int depth)
        {
            var start = _pos;
            var name = ReadDottedName();

            switch (name)
            {
                case "None":
                    writer.WriteNullValue();
                    return;
                case "True":
                    writer.WriteBooleanValue(true);
                    return;
                case "False":
                    writer.WriteBooleanValue(false);
                    return;
                case "nan" or "inf":
                    writer.WriteNullValue();
                    return;
            }

            SkipWhitespace();
            if (_pos >= text.Length || text[_pos] != '(')
                throw Error($"Unexpected name '{name}'", start);

            if (name == "UUID")
            {
                _pos++;
                SkipWhitespace();
                if (_pos >= text.Length || text[_pos] is not ('\'' or '"'))
                    throw Error("UUID(...) must hold a string", start);
                writer.WriteStringValue(ReadString());
                Expect(')');
                return;
            }

            // A dataclass repr: Name(field=value, ...). asdict turns it into a mapping.
            _pos++;
            writer.WriteStartObject();
            while (true)
            {
                SkipWhitespace();
                if (TryConsume(')'))
                    break;

                var fieldStart = _pos;
                var field = ReadDottedName();
                if (field.Length == 0 || field.Contains('.'))
                    throw Error($"Call '{name}(...)' is not a dataclass repr", fieldStart);

                SkipWhitespace();
                if (!TryConsume('='))
                    throw Error($"Call '{name}(...)' is not a dataclass repr", fieldStart);

                writer.WritePropertyName(Camelize(field));
                ParseValue(depth + 1);

                SkipWhitespace();
                if (TryConsume(')'))
                    break;
                Expect(',');
            }

            writer.WriteEndObject();
        }

        private void ParseSequence(char close, int depth)
        {
            _pos++;
            writer.WriteStartArray();
            while (true)
            {
                SkipWhitespace();
                if (TryConsume(close))
                    break;

                ParseValue(depth + 1);

                SkipWhitespace();
                if (TryConsume(close))
                    break;
                Expect(',');
            }

            writer.WriteEndArray();
        }

        private void ParseDict(int depth)
        {
            _pos++;
            writer.WriteStartObject();
            while (true)
            {
                SkipWhitespace();
                if (TryConsume('}'))
                    break;

                writer.WritePropertyName(ReadKey(depth));
                SkipWhitespace();
                Expect(':');
                ParseValue(depth + 1);

                SkipWhitespace();
                if (TryConsume('}'))
                    break;
                Expect(',');
            }

            writer.WriteEndObject();
        }

        // A string key is camelized. A scalar key is written the way json.dumps writes dict keys: number text,
        // true/false/null, or an enum's value.
        private string ReadKey(int depth)
        {
            SkipWhitespace();
            if (_pos >= text.Length)
                throw Error("Unexpected end of input");

            var c = text[_pos];
            if (c is '\'' or '"')
                return Camelize(ReadString());
            if (c == '<')
                return ParseEnum(depth, asKey: true)!;
            if (c is '-' or '+' or '.' or (>= '0' and <= '9'))
                return ReadNumberText();

            var start = _pos;
            return ReadDottedName() switch
            {
                "None" => "null",
                "True" => "true",
                "False" => "false",
                var other => throw Error($"Unsupported dict key '{other}'", start)
            };
        }

        // <Name.Member: value>. The name runs up to the ': ' before the value.
        private string? ParseEnum(int depth, bool asKey)
        {
            var start = _pos;
            var separator = text.IndexOf(": ", _pos, StringComparison.Ordinal);
            if (separator < 0)
                throw Error("Enum repr has no ': '", start);

            _pos = separator + 2;
            SkipWhitespace();

            string? key = null;
            if (asKey)
            {
                var c = _pos < text.Length ? text[_pos] : '\0';
                key = c is '\'' or '"' ? ReadString() : ReadNumberText();
            }
            else
            {
                ParseValue(depth + 1);
            }

            SkipWhitespace();
            Expect('>');
            return key;
        }

        private void WriteNumber()
        {
            var start = _pos;
            if (text[_pos] == '-' && Peek(1) == 'i')
            {
                _pos++;
                if (ReadDottedName() != "inf")
                    throw Error("Malformed number", start);
                writer.WriteNullValue();
                return;
            }

            writer.WriteRawValue(ReadNumberText(), skipInputValidation: false);
        }

        private string ReadNumberText()
        {
            var start = _pos;
            if (_pos < text.Length && text[_pos] is '-' or '+')
                _pos++;

            var digits = 0;
            while (_pos < text.Length && char.IsAsciiDigit(text[_pos])) { _pos++; digits++; }

            if (_pos < text.Length && text[_pos] == '.')
            {
                _pos++;
                while (_pos < text.Length && char.IsAsciiDigit(text[_pos])) { _pos++; digits++; }
            }

            if (digits == 0)
                throw Error("Malformed number", start);

            if (_pos < text.Length && text[_pos] is 'e' or 'E')
            {
                _pos++;
                if (_pos < text.Length && text[_pos] is '-' or '+')
                    _pos++;
                var exponentDigits = 0;
                while (_pos < text.Length && char.IsAsciiDigit(text[_pos])) { _pos++; exponentDigits++; }
                if (exponentDigits == 0)
                    throw Error("Malformed number", start);
            }

            var number = text[start.._pos];

            // JSON has no leading '+', no bare '.5' and no '1.'; Python's repr produces none of them either.
            if (number.StartsWith('+') || number.StartsWith('.') || number.StartsWith("-.") || number.Contains(".e")
                || number.Contains(".E") || number.EndsWith('.'))
                throw Error($"Unsupported number '{number}'", start);

            return number;
        }

        private string ReadString()
        {
            var start = _pos;
            var quote = text[_pos++];
            var sb = new StringBuilder();

            while (true)
            {
                if (_pos >= text.Length)
                    throw Error("String is not closed", start);

                var c = text[_pos++];
                if (c == quote)
                    return sb.ToString();

                if (c != '\\')
                {
                    sb.Append(c);
                    continue;
                }

                if (_pos >= text.Length)
                    throw Error("String is not closed", start);

                var e = text[_pos++];
                switch (e)
                {
                    case '\\': sb.Append('\\'); break;
                    case '\'': sb.Append('\''); break;
                    case '"': sb.Append('"'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'a': sb.Append('\a'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'v': sb.Append('\v'); break;
                    case '0': sb.Append('\0'); break;
                    case 'x': sb.Append(ReadCodePoint(2)); break;
                    case 'u': sb.Append(ReadCodePoint(4)); break;
                    case 'U': sb.Append(ReadCodePoint(8)); break;
                    default: throw Error($"Unsupported escape '\\{e}'", _pos - 2);
                }
            }
        }

        private string ReadCodePoint(int length)
        {
            if (_pos + length > text.Length
                || !int.TryParse(text.AsSpan(_pos, length), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture,
                    out var value))
                throw Error("Malformed escape");

            _pos += length;
            return char.ConvertFromUtf32(value);
        }

        private string ReadDottedName()
        {
            var start = _pos;
            while (_pos < text.Length && (char.IsLetterOrDigit(text[_pos]) || text[_pos] is '_' or '.'))
                _pos++;
            return text[start.._pos];
        }

        private char Peek(int offset) => _pos + offset < text.Length ? text[_pos + offset] : '\0';

        private bool TryConsume(char c)
        {
            if (_pos < text.Length && text[_pos] == c)
            {
                _pos++;
                return true;
            }

            return false;
        }

        private void Expect(char c)
        {
            SkipWhitespace();
            if (!TryConsume(c))
                throw Error($"Expected '{c}'");
        }

        private void SkipWhitespace()
        {
            while (_pos < text.Length && char.IsWhiteSpace(text[_pos]))
                _pos++;
        }

        private PythonLiteralException Error(string message, int? at = null) =>
            new($"{message} at position {at ?? _pos}.", at ?? _pos);
    }
}
