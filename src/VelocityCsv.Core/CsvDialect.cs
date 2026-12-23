using System.Text;

namespace VelocityCsv.Core;

public sealed record CsvDialect
{
    public char Delimiter { get; init; } = ',';
    public char Quote { get; init; } = '"';
    public bool HasHeaderRow { get; init; } = true;
    public Encoding Encoding { get; init; } = new UTF8Encoding(false, false);
    public bool EmitBom { get; init; } = false;
    public string NewLine { get; init; } = "\r\n";

    public static CsvDialect Default => new();

    public static CsvDialect AutoDetect(MappedFileSource source, string? fileExtension = null)
    {
        if (source.ByteLength <= source.BomLength)
        {
            char extDelim = string.Equals(fileExtension, ".tsv", StringComparison.OrdinalIgnoreCase) ? '\t' : ',';
            return new CsvDialect
            {
                Delimiter = extDelim,
                Encoding = source.DetectedEncoding,
                EmitBom = source.BomLength > 0,
                NewLine = "\r\n"
            };
        }

        int sampleBytes = (int)Math.Min(64 * 1024, source.ByteLength - source.BomLength);
        if (source.IsUtf16 && (sampleBytes & 1) != 0)
        {
            sampleBytes--;
        }

        ReadOnlySpan<byte> sampleSpan = source.GetSpan(source.BomLength, sampleBytes);
        string sampleText = source.DetectedEncoding.GetString(sampleSpan);

        // Detect dominant line ending
        string newLine = "\n";
        int lfIdx = sampleText.IndexOf('\n');
        if (lfIdx > 0 && sampleText[lfIdx - 1] == '\r')
        {
            newLine = "\r\n";
        }
        else if (lfIdx < 0 && Environment.NewLine == "\r\n")
        {
            newLine = "\r\n";
        }

        // Split up to 25 quote-aware logical lines from sampleText
        List<string> lines = ExtractSampleLogicalLines(sampleText, '"', maxLines: 25);

        char[] candidates = [',', '\t', ';', '|'];
        char bestDelimiter = string.Equals(fileExtension, ".tsv", StringComparison.OrdinalIgnoreCase) ? '\t' : ',';
        double bestScore = -1;

        foreach (char candidate in candidates)
        {
            double score = ScoreDelimiter(lines, candidate, '"');
            if (score > bestScore)
            {
                bestScore = score;
                bestDelimiter = candidate;
            }
        }

        return new CsvDialect
        {
            Delimiter = bestDelimiter,
            Quote = '"',
            HasHeaderRow = true,
            Encoding = source.DetectedEncoding,
            EmitBom = source.BomLength > 0,
            NewLine = newLine
        };
    }

    private static List<string> ExtractSampleLogicalLines(string text, char quote, int maxLines)
    {
        var lines = new List<string>(maxLines);
        bool inQuotes = false;
        int lineStart = 0;

        for (int i = 0; i < text.Length && lines.Count < maxLines; i++)
        {
            char c = text[i];
            if (c == quote)
            {
                if (inQuotes && i + 1 < text.Length && text[i + 1] == quote)
                {
                    i++;
                }
                else
                {
                    inQuotes = !inQuotes;
                }
            }
            else if (c == '\n' && !inQuotes)
            {
                int len = i - lineStart;
                if (len > 0 && text[lineStart + len - 1] == '\r')
                {
                    len--;
                }
                if (len > 0)
                {
                    lines.Add(text.Substring(lineStart, len));
                }
                lineStart = i + 1;
            }
        }

        if (lines.Count == 0 && text.Length > 0)
        {
            lines.Add(text.TrimEnd('\r', '\n'));
        }

        return lines;
    }

    private static double ScoreDelimiter(List<string> lines, char delimiter, char quote)
    {
        if (lines.Count == 0)
        {
            return 0;
        }

        Span<int> counts = stackalloc int[lines.Count];
        int nonZeroLines = 0;
        long sum = 0;

        for (int l = 0; l < lines.Count; l++)
        {
            string line = lines[l];
            bool inQuotes = false;
            int delims = 0;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (c == quote)
                {
                    if (inQuotes && i + 1 < line.Length && line[i + 1] == quote)
                    {
                        i++;
                    }
                    else
                    {
                        inQuotes = !inQuotes;
                    }
                }
                else if (c == delimiter && !inQuotes)
                {
                    delims++;
                }
            }

            counts[l] = delims;
            if (delims > 0)
            {
                nonZeroLines++;
                sum += delims;
            }
        }

        if (nonZeroLines == 0)
        {
            return 0;
        }

        double avg = (double)sum / lines.Count;
        double variance = 0;
        for (int l = 0; l < lines.Count; l++)
        {
            double diff = counts[l] - avg;
            variance += diff * diff;
        }
        variance /= lines.Count;

        // Reward consistent non-zero column counts across rows
        double consistency = 1.0 / (1.0 + variance);
        double coverage = (double)nonZeroLines / lines.Count;
        return avg * consistency * coverage * 10.0 + coverage;
    }

    public static string GetExcelColumnName(int columnIndex)
    {
        int dividend = columnIndex + 1;
        Span<char> chars = stackalloc char[16];
        int pos = chars.Length;

        while (dividend > 0)
        {
            int modulo = (dividend - 1) % 26;
            chars[--pos] = (char)('A' + modulo);
            dividend = (dividend - modulo) / 26;
        }

        return new string(chars[pos..]);
    }
}
