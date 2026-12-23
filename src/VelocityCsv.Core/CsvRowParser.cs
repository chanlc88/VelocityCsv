using System.Buffers;
using System.Text;

namespace VelocityCsv.Core;

/// <summary>
/// High-speed RFC 4180 CSV parser and serializer supporting UTF-8 and UTF-16 slices,
/// quoted fields, escaped quotes, and multiline cell values.
/// </summary>
public static class CsvRowParser
{
    public static string[] ParseRow(ReadOnlySpan<byte> rawRowBytes, CsvDialect dialect)
    {
        if (rawRowBytes.IsEmpty)
        {
            return [];
        }

        if (dialect.Encoding.CodePage is 1200 or 1201)
        {
            string decoded = dialect.Encoding.GetString(rawRowBytes);
            return ParseRowText(decoded.AsSpan(), dialect.Delimiter, dialect.Quote);
        }

        return ParseUtf8Row(rawRowBytes, dialect.Delimiter, dialect.Quote, dialect.Encoding);
    }

    public static string[] ParseRowText(ReadOnlySpan<char> text, char delimiter, char quote = '"')
    {
        text = StripTrailingNewlineChars(text);
        if (text.IsEmpty)
        {
            return [""];
        }

        var fields = new List<string>(16);
        int i = 0;
        int len = text.Length;

        while (i <= len)
        {
            if (i == len)
            {
                // Trailing delimiter produced an empty final field
                fields.Add(string.Empty);
                break;
            }

            if (text[i] == quote)
            {
                i++; // skip opening quote
                int start = i;
                bool hasEscapedQuote = false;

                while (i < len)
                {
                    if (text[i] == quote)
                    {
                        if (i + 1 < len && text[i + 1] == quote)
                        {
                            hasEscapedQuote = true;
                            i += 2;
                            continue;
                        }
                        break;
                    }
                    i++;
                }

                ReadOnlySpan<char> content = text[start..i];
                if (i < len && text[i] == quote)
                {
                    i++; // skip closing quote
                }

                // Consume any trailing characters before next delimiter
                int extraStart = i;
                while (i < len && text[i] != delimiter)
                {
                    i++;
                }

                string value = hasEscapedQuote
                    ? UnescapeQuotes(content, quote)
                    : content.ToString();

                if (i > extraStart)
                {
                    value += text[extraStart..i].ToString();
                }

                fields.Add(value);

                if (i == len)
                {
                    break;
                }
                i++; // skip delimiter
            }
            else
            {
                int nextDelim = text[i..].IndexOf(delimiter);
                if (nextDelim < 0)
                {
                    fields.Add(text[i..].ToString());
                    break;
                }

                fields.Add(text.Slice(i, nextDelim).ToString());
                i += nextDelim + 1;
            }
        }

        return fields.ToArray();
    }

    private static string[] ParseUtf8Row(ReadOnlySpan<byte> bytes, char delimiterChar, char quoteChar, Encoding encoding)
    {
        bytes = StripTrailingNewlineBytes(bytes);
        if (bytes.IsEmpty)
        {
            return [""];
        }

        // Fast ASCII delimiter/quote byte path (covers ',', '\t', ';', '|', '"')
        if (delimiterChar > 127 || quoteChar > 127)
        {
            return ParseRowText(encoding.GetString(bytes).AsSpan(), delimiterChar, quoteChar);
        }

        byte delim = (byte)delimiterChar;
        byte quote = (byte)quoteChar;

        // Count rough field capacity
        var fields = new List<string>(16);
        int i = 0;
        int len = bytes.Length;

        while (i <= len)
        {
            if (i == len)
            {
                fields.Add(string.Empty);
                break;
            }

            if (bytes[i] == quote)
            {
                i++; // skip opening quote
                int start = i;
                bool hasEscapedQuote = false;

                while (i < len)
                {
                    int rel = bytes[i..].IndexOf(quote);
                    if (rel < 0)
                    {
                        i = len;
                        break;
                    }
                    i += rel;
                    if (i + 1 < len && bytes[i + 1] == quote)
                    {
                        hasEscapedQuote = true;
                        i += 2;
                        continue;
                    }
                    break;
                }

                ReadOnlySpan<byte> content = bytes[start..i];
                if (i < len && bytes[i] == quote)
                {
                    i++; // skip closing quote
                }

                int extraStart = i;
                while (i < len && bytes[i] != delim)
                {
                    i++;
                }

                string value = hasEscapedQuote
                    ? UnescapeUtf8Quotes(content, quote, encoding)
                    : (content.IsEmpty ? string.Empty : encoding.GetString(content));

                if (i > extraStart)
                {
                    value += encoding.GetString(bytes[extraStart..i]);
                }

                fields.Add(value);

                if (i == len)
                {
                    break;
                }
                i++; // skip delimiter
            }
            else
            {
                int nextDelim = bytes[i..].IndexOf(delim);
                if (nextDelim < 0)
                {
                    ReadOnlySpan<byte> tail = bytes[i..];
                    fields.Add(tail.IsEmpty ? string.Empty : encoding.GetString(tail));
                    break;
                }

                ReadOnlySpan<byte> slice = bytes.Slice(i, nextDelim);
                fields.Add(slice.IsEmpty ? string.Empty : encoding.GetString(slice));
                i += nextDelim + 1;
            }
        }

        return fields.ToArray();
    }

    private static ReadOnlySpan<byte> StripTrailingNewlineBytes(ReadOnlySpan<byte> span)
    {
        if (!span.IsEmpty && span[^1] == (byte)'\n')
        {
            span = span[..^1];
        }
        if (!span.IsEmpty && span[^1] == (byte)'\r')
        {
            span = span[..^1];
        }
        return span;
    }

    private static ReadOnlySpan<char> StripTrailingNewlineChars(ReadOnlySpan<char> span)
    {
        if (!span.IsEmpty && span[^1] == '\n')
        {
            span = span[..^1];
        }
        if (!span.IsEmpty && span[^1] == '\r')
        {
            span = span[..^1];
        }
        return span;
    }

    private static string UnescapeQuotes(ReadOnlySpan<char> content, char quote)
    {
        var sb = new StringBuilder(content.Length);
        for (int i = 0; i < content.Length; i++)
        {
            char c = content[i];
            sb.Append(c);
            if (c == quote && i + 1 < content.Length && content[i + 1] == quote)
            {
                i++;
            }
        }
        return sb.ToString();
    }

    private static string UnescapeUtf8Quotes(ReadOnlySpan<byte> content, byte quote, Encoding encoding)
    {
        byte[] rented = ArrayPool<byte>.Shared.Rent(content.Length);
        try
        {
            int dst = 0;
            for (int i = 0; i < content.Length; i++)
            {
                byte b = content[i];
                rented[dst++] = b;
                if (b == quote && i + 1 < content.Length && content[i + 1] == quote)
                {
                    i++;
                }
            }
            return encoding.GetString(rented.AsSpan(0, dst));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public static void FormatRow(IReadOnlyList<string> fields, CsvDialect dialect, StringBuilder sb, int minColumns = 0)
    {
        int count = Math.Max(fields.Count, minColumns);
        char delim = dialect.Delimiter;
        char quote = dialect.Quote;

        for (int i = 0; i < count; i++)
        {
            if (i > 0)
            {
                sb.Append(delim);
            }

            string val = i < fields.Count ? (fields[i] ?? string.Empty) : string.Empty;
            if (val.Length == 0)
            {
                continue;
            }

            bool needsQuoting = false;
            for (int c = 0; c < val.Length; c++)
            {
                char ch = val[c];
                if (ch == delim || ch == quote || ch == '\r' || ch == '\n')
                {
                    needsQuoting = true;
                    break;
                }
            }

            if (!needsQuoting)
            {
                sb.Append(val);
            }
            else
            {
                sb.Append(quote);
                for (int c = 0; c < val.Length; c++)
                {
                    char ch = val[c];
                    if (ch == quote)
                    {
                        sb.Append(quote);
                    }
                    sb.Append(ch);
                }
                sb.Append(quote);
            }
        }

        sb.Append(dialect.NewLine);
    }

    public static void WriteRow(IReadOnlyList<string> fields, CsvDialect dialect, Stream destination, StringBuilder reusableSb, int minColumns = 0)
    {
        reusableSb.Clear();
        FormatRow(fields, dialect, reusableSb, minColumns);

        int maxBytes = dialect.Encoding.GetMaxByteCount(reusableSb.Length);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(maxBytes);
        try
        {
            string line = reusableSb.ToString();
            int written = dialect.Encoding.GetBytes(line.AsSpan(), buffer);
            destination.Write(buffer, 0, written);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
