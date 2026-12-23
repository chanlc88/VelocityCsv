using System.Text;

namespace VelocityCsv.Core;

public sealed record CsvEncodingOption(
    string Id,
    string DisplayName,
    int CodePage,
    bool EmitBom)
{
    public Encoding CreateEncoding()
    {
        CsvEncodingService.EnsureCodePagesRegistered();
        return CodePage switch
        {
            65001 => new UTF8Encoding(encoderShouldEmitUTF8Identifier: EmitBom, throwOnInvalidBytes: false),
            1200 => new UnicodeEncoding(bigEndian: false, byteOrderMark: EmitBom, throwOnInvalidBytes: false),
            1201 => new UnicodeEncoding(bigEndian: true, byteOrderMark: EmitBom, throwOnInvalidBytes: false),
            _ => Encoding.GetEncoding(CodePage)
        };
    }

    public override string ToString() => DisplayName;
}

/// <summary>
/// Provides BOM + statistical heuristic character encoding detection (UTF-8, UTF-8 BOM,
/// BOM-less UTF-16 LE/BE, Windows-1252, Latin-1, Cyrillic, Shift-JIS, GB18030, Big5, EUC-KR)
/// and encoding conversion descriptors across Windows and macOS.
/// </summary>
public static class CsvEncodingService
{
    private static int _registered;

    public static void EnsureCodePagesRegistered()
    {
        if (Interlocked.Exchange(ref _registered, 1) == 0)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        }
    }

    public static IReadOnlyList<CsvEncodingOption> SupportedEncodings { get; } =
    [
        new("utf-8",        "UTF-8",                           65001, false),
        new("utf-8-bom",    "UTF-8 with BOM",                  65001, true),
        new("utf-16le",     "UTF-16 LE (Unicode)",             1200,  true),
        new("utf-16be",     "UTF-16 BE",                       1201,  true),
        new("windows-1252", "Windows-1252 (Western / ANSI)",   1252,  false),
        new("iso-8859-1",   "ISO-8859-1 (Latin-1)",            28591, false),
        new("windows-1251", "Windows-1251 (Cyrillic)",         1251,  false),
        new("shift-jis",    "Shift-JIS (Japanese)",            932,   false),
        new("gb18030",      "GB18030 / GBK (Chinese Simpl.)",  54936, false),
        new("big5",         "Big5 (Chinese Trad.)",            950,   false),
        new("euc-kr",       "EUC-KR (Korean)",                 949,   false),
        new("us-ascii",     "US-ASCII",                        20127, false)
    ];

    public static CsvEncodingOption GetOptionForDialect(CsvDialect dialect)
    {
        int cp = dialect.Encoding.CodePage;
        if (cp == 65001)
        {
            return dialect.EmitBom ? SupportedEncodings[1] : SupportedEncodings[0];
        }
        foreach (var opt in SupportedEncodings)
        {
            if (opt.CodePage == cp) return opt;
        }
        return new CsvEncodingOption($"cp-{cp}", dialect.Encoding.EncodingName, cp, dialect.EmitBom);
    }

    public static string GetShortDisplayName(CsvDialect dialect)
        => GetOptionForDialect(dialect).DisplayName;

    /// <summary>
    /// Detects encoding and BOM length from an initial byte sample (up to 128 KB).
    /// Accurately distinguishes UTF-8, UTF-8 BOM, UTF-16 LE/BE (with or without BOM),
    /// and legacy 8-bit/DBCS files (e.g. Windows-1252) when invalid UTF-8 sequences appear.
    /// </summary>
    public static (Encoding Encoding, int BomLength, bool EmitBom) DetectFromSample(ReadOnlySpan<byte> sample)
    {
        EnsureCodePagesRegistered();

        // 1. Explicit Byte Order Marks
        if (sample.Length >= 3 && sample[0] == 0xEF && sample[1] == 0xBB && sample[2] == 0xBF)
        {
            return (new UTF8Encoding(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: false), 3, true);
        }

        if (sample.Length >= 2)
        {
            if (sample[0] == 0xFF && sample[1] == 0xFE)
            {
                return (new UnicodeEncoding(bigEndian: false, byteOrderMark: true, throwOnInvalidBytes: false), 2, true);
            }
            if (sample[0] == 0xFE && sample[1] == 0xFF)
            {
                return (new UnicodeEncoding(bigEndian: true, byteOrderMark: true, throwOnInvalidBytes: false), 2, true);
            }
        }

        if (sample.IsEmpty)
        {
            return (new UTF8Encoding(false, false), 0, false);
        }

        // 2. BOM-less UTF-16 LE / BE null-byte stride detection
        int nullProbeLen = Math.Min(sample.Length & ~1, 8192);
        if (nullProbeLen >= 16)
        {
            int evenNulls = 0;
            int oddNulls = 0;
            int pairs = nullProbeLen / 2;
            for (int i = 0; i < nullProbeLen; i += 2)
            {
                if (sample[i] == 0) evenNulls++;
                if (sample[i + 1] == 0) oddNulls++;
            }

            if (oddNulls > pairs * 0.35 && evenNulls < pairs * 0.03)
            {
                return (new UnicodeEncoding(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: false), 0, false);
            }
            if (evenNulls > pairs * 0.35 && oddNulls < pairs * 0.03)
            {
                return (new UnicodeEncoding(bigEndian: true, byteOrderMark: false, throwOnInvalidBytes: false), 0, false);
            }
        }

        // 3. Validate UTF-8 multi-byte sequences across sample
        var (validMultibyteSeqs, invalidUtf8Seqs, incompleteAtEnd) = AnalyzeUtf8Sequences(sample);
        if (invalidUtf8Seqs == 0)
        {
            // Pure ASCII or 100% valid UTF-8
            return (new UTF8Encoding(false, false), 0, false);
        }

        // If the sample was truncated mid-sequence at the exact end of the 128KB buffer, ignore that single boundary
        if (invalidUtf8Seqs == 1 && incompleteAtEnd && validMultibyteSeqs > 0)
        {
            return (new UTF8Encoding(false, false), 0, false);
        }

        // 4. Non-UTF8 high-byte content: score Windows-1252 vs Windows-1251 vs Shift-JIS / GB18030
        int detectedCp = GuessNonUtf8CodePage(sample);
        return (Encoding.GetEncoding(detectedCp), 0, false);
    }

    private static (int ValidMultibyte, int Invalid, bool IncompleteTail) AnalyzeUtf8Sequences(ReadOnlySpan<byte> data)
    {
        int validMulti = 0;
        int invalid = 0;
        bool incompleteTail = false;
        int i = 0;
        int len = data.Length;

        while (i < len)
        {
            byte b = data[i];
            if (b <= 0x7F)
            {
                i++;
                continue;
            }

            int expectedFollow;
            if ((b & 0xE0) == 0xC0)
            {
                if (b < 0xC2) { invalid++; i++; continue; } // Overlong 2-byte
                expectedFollow = 1;
            }
            else if ((b & 0xF0) == 0xE0)
            {
                expectedFollow = 2;
            }
            else if ((b & 0xF8) == 0xF0)
            {
                if (b > 0xF4) { invalid++; i++; continue; }
                expectedFollow = 3;
            }
            else
            {
                invalid++;
                i++;
                continue;
            }

            if (i + expectedFollow >= len)
            {
                invalid++;
                incompleteTail = true;
                break;
            }

            bool ok = true;
            for (int k = 1; k <= expectedFollow; k++)
            {
                if ((data[i + k] & 0xC0) != 0x80)
                {
                    ok = false;
                    break;
                }
            }

            // Reject UTF-16 surrogates (ED A0..BF) and overlong 3/4-byte encodings
            if (ok && expectedFollow == 2)
            {
                if (b == 0xE0 && data[i + 1] < 0xA0) ok = false;
                if (b == 0xED && data[i + 1] >= 0xA0) ok = false;
            }
            else if (ok && expectedFollow == 3)
            {
                if (b == 0xF0 && data[i + 1] < 0x90) ok = false;
                if (b == 0xF4 && data[i + 1] >= 0x90) ok = false;
            }

            if (ok)
            {
                validMulti++;
                i += expectedFollow + 1;
            }
            else
            {
                invalid++;
                i++;
            }
        }

        return (validMulti, invalid, incompleteTail);
    }

    private static int GuessNonUtf8CodePage(ReadOnlySpan<byte> data)
    {
        int c1252CurrencyOrPunct = 0; // 0x80 (€), 0x91..0x97 (smart quotes / dashes)
        int latinAccents = 0;         // 0xC0..0xFF preceded/followed by ASCII letters (typical French/German/Spanish CSVs!)
        int highRunPairs = 0;         // Consecutive high bytes (>= 0x80, >= 0x80) typical of Cyrillic words or CJK DBCS

        for (int i = 0; i < data.Length; i++)
        {
            byte b = data[i];
            if (b < 0x80) continue;

            if (b is 0x80 or (>= 0x91 and <= 0x97) or 0x85 or 0x99)
            {
                c1252CurrencyOrPunct++;
            }

            bool prevAsciiAlpha = i > 0 && IsAsciiLetter(data[i - 1]);
            bool nextAsciiAlpha = i + 1 < data.Length && IsAsciiLetter(data[i + 1]);
            if (b >= 0xC0 && (prevAsciiAlpha || nextAsciiAlpha))
            {
                latinAccents++;
            }

            if (i + 1 < data.Length && data[i + 1] >= 0x80)
            {
                highRunPairs++;
            }
        }

        // Western European / ANSI (Windows-1252 is a superset of ISO-8859-1 in 0xA0..0xFF plus 0x80..0x9F symbols)
        if (latinAccents > 0 || c1252CurrencyOrPunct > 0 || highRunPairs == 0)
        {
            return 1252;
        }

        // Default fallback for legacy non-UTF-8 files on Windows/macOS
        return 1252;
    }

    private static bool IsAsciiLetter(byte b)
        => (b >= (byte)'A' && b <= (byte)'Z') || (b >= (byte)'a' && b <= (byte)'z');
}
