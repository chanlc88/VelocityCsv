using System.Buffers;
using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace VelocityCsv.Core;

public sealed record SearchOptions
{
    public string SearchPattern { get; init; } = string.Empty;
    public string ReplacementText { get; init; } = string.Empty;
    public bool UseRegex { get; init; } = false;
    public bool MatchCase { get; init; } = false;
    public bool WholeCell { get; init; } = false;
    public int? TargetColumn { get; init; } = null;
    public bool WrapAround { get; init; } = true;
}

public readonly record struct SearchMatch(long DataRow, int Column, string CellPreview);

public readonly record struct SearchProgress(long RowsScanned, long TotalRows, long MatchesFound);

public readonly record struct SearchSummary(
    long TotalMatches,
    IReadOnlyList<SearchMatch> SampleMatches,
    TimeSpan Elapsed);

public readonly record struct ReplaceSummary(
    long CellsModified,
    long OccurrencesReplaced,
    bool UsedStreamingSwap,
    TimeSpan Elapsed);

/// <summary>
/// High-throughput streaming & multi-core search and replace engine supporting
/// plain text and .NET Regular Expressions (with capture groups) over 10 GB+ CSV documents.
/// Uses ReadOnlySpan&lt;char&gt; matching to avoid heap string allocations on non-matching rows.
/// </summary>
public static class CsvSearchEngine
{
    public const int MaxUndoableReplaceCells = 500_000;

    public sealed class CompiledQuery
    {
        public SearchOptions Options { get; }
        public Regex? Regex { get; }
        public StringComparison Comparison { get; }

        internal CompiledQuery(SearchOptions options, Regex? regex)
        {
            Options = options;
            Regex = regex;
            Comparison = options.MatchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        }

        public bool IsMatch(ReadOnlySpan<char> cellSpan)
        {
            if (Regex != null)
            {
                return Regex.IsMatch(cellSpan);
            }

            ReadOnlySpan<char> needle = Options.SearchPattern.AsSpan();
            if (Options.WholeCell)
            {
                return cellSpan.Equals(needle, Comparison);
            }

            return cellSpan.IndexOf(needle, Comparison) >= 0;
        }

        public (bool Changed, string NewValue, int Replacements) ReplaceInCell(string currentValue)
        {
            if (Regex != null)
            {
                int count = 0;
                string updated = Regex.Replace(currentValue, m =>
                {
                    count++;
                    return m.Result(Options.ReplacementText);
                });
                bool changed = count > 0 && !string.Equals(currentValue, updated, StringComparison.Ordinal);
                return (changed, updated, count);
            }

            string needle = Options.SearchPattern;
            if (string.IsNullOrEmpty(needle))
            {
                return (false, currentValue, 0);
            }

            if (Options.WholeCell)
            {
                if (string.Equals(currentValue, needle, Comparison))
                {
                    bool changed = !string.Equals(currentValue, Options.ReplacementText, StringComparison.Ordinal);
                    return (changed, Options.ReplacementText, 1);
                }
                return (false, currentValue, 0);
            }

            int idx = currentValue.IndexOf(needle, Comparison);
            if (idx < 0)
            {
                return (false, currentValue, 0);
            }

            var sb = new StringBuilder(currentValue.Length + 16);
            int pos = 0;
            int occurrences = 0;
            while (idx >= 0)
            {
                sb.Append(currentValue, pos, idx - pos);
                sb.Append(Options.ReplacementText);
                occurrences++;
                pos = idx + needle.Length;
                idx = currentValue.IndexOf(needle, pos, Comparison);
            }
            sb.Append(currentValue, pos, currentValue.Length - pos);

            string result = sb.ToString();
            bool diff = !string.Equals(currentValue, result, StringComparison.Ordinal);
            return (diff, result, occurrences);
        }
    }

    public static bool TryCompileQuery(SearchOptions options, out CompiledQuery? query, out string? errorMessage)
    {
        query = null;
        errorMessage = null;

        if (string.IsNullOrEmpty(options.SearchPattern))
        {
            errorMessage = "Enter a search pattern.";
            return false;
        }

        if (!options.UseRegex)
        {
            query = new CompiledQuery(options, null);
            return true;
        }

        string pattern = options.WholeCell
            ? $@"\A(?:{options.SearchPattern})\z"
            : options.SearchPattern;

        RegexOptions baseOpts = RegexOptions.Compiled | RegexOptions.CultureInvariant;
        if (!options.MatchCase)
        {
            baseOpts |= RegexOptions.IgnoreCase;
        }

        try
        {
            // Prefer linear-time SIMD-accelerated NonBacktracking engine when supported by pattern
            var fastRegex = new Regex(pattern, baseOpts | RegexOptions.NonBacktracking);
            query = new CompiledQuery(options, fastRegex);
            return true;
        }
        catch (NotSupportedException)
        {
            // Fallback for lookarounds / backreferences
            try
            {
                var fallbackRegex = new Regex(pattern, baseOpts, TimeSpan.FromSeconds(2));
                query = new CompiledQuery(options, fallbackRegex);
                return true;
            }
            catch (ArgumentException ex)
            {
                errorMessage = ex.Message;
                return false;
            }
        }
        catch (ArgumentException ex)
        {
            errorMessage = ex.Message;
            return false;
        }
    }

    public static (bool IsValid, bool MatchesSample, string PreviewOutput, string? Error) PreviewReplacement(
        string sampleCellText,
        SearchOptions options)
    {
        if (!TryCompileQuery(options, out CompiledQuery? query, out string? err) || query == null)
        {
            return (false, false, sampleCellText, err);
        }

        try
        {
            bool isMatch = query.IsMatch(sampleCellText.AsSpan());
            if (!isMatch)
            {
                return (true, false, sampleCellText, null);
            }

            var (_, replaced, _) = query.ReplaceInCell(sampleCellText);
            return (true, true, replaced, null);
        }
        catch (Exception ex)
        {
            return (false, false, sampleCellText, ex.Message);
        }
    }

    /// <summary>
    /// Streams forward or backward from startCoordinate to find the next matching cell.
    /// </summary>
    public static Task<SearchMatch?> FindNextAsync(
        CsvDocument doc,
        CompiledQuery query,
        CellCoordinate startFrom,
        bool searchForward = true,
        bool includeStartCell = false,
        IProgress<SearchProgress>? progress = null,
        CancellationToken ct = default)
    {
        return Task.Run<SearchMatch?>(() =>
        {
            long totalDataRows = doc.DataRowCount;
            int colCount = doc.ColumnCount;
            if (totalDataRows <= 0 || colCount <= 0)
            {
                return null;
            }

            long startRow = Math.Clamp(startFrom.DataRow, 0, totalDataRows - 1);
            int startCol = Math.Clamp(startFrom.Column, 0, colCount - 1);

            int? targetCol = query.Options.TargetColumn;
            if (targetCol.HasValue && (targetCol.Value < 0 || targetCol.Value >= colCount))
            {
                return null;
            }

            var scanner = new RowSpanScanner(doc);
            try
            {
                long scanned = 0;

                if (searchForward)
                {
                    // Pass 1: startRow..totalDataRows-1
                    for (long r = startRow; r < totalDataRows; r++)
                    {
                        ct.ThrowIfCancellationRequested();
                        int cMin = (r == startRow)
                            ? (includeStartCell ? startCol : startCol + 1)
                            : 0;
                        if (cMin < colCount)
                        {
                            SearchMatch? hit = scanner.FindInDataRow(r, query, cMin, colCount - 1, forward: true);
                            if (hit.HasValue)
                            {
                                return hit;
                            }
                        }
                        ReportScanProgress(progress, ++scanned, totalDataRows);
                    }

                    // Wrap-around Pass 2: 0..startRow
                    if (query.Options.WrapAround)
                    {
                        for (long r = 0; r <= startRow; r++)
                        {
                            ct.ThrowIfCancellationRequested();
                            int cMax = (r == startRow)
                                ? (includeStartCell ? startCol - 1 : startCol)
                                : colCount - 1;
                            if (cMax >= 0)
                            {
                                SearchMatch? hit = scanner.FindInDataRow(r, query, 0, cMax, forward: true);
                                if (hit.HasValue)
                                {
                                    return hit;
                                }
                            }
                            ReportScanProgress(progress, ++scanned, totalDataRows);
                        }
                    }
                }
                else
                {
                    // Backward Pass 1: startRow..0
                    for (long r = startRow; r >= 0; r--)
                    {
                        ct.ThrowIfCancellationRequested();
                        int cMax = (r == startRow)
                            ? (includeStartCell ? startCol : startCol - 1)
                            : colCount - 1;
                        if (cMax >= 0)
                        {
                            SearchMatch? hit = scanner.FindInDataRow(r, query, 0, cMax, forward: false);
                            if (hit.HasValue)
                            {
                                return hit;
                            }
                        }
                        ReportScanProgress(progress, ++scanned, totalDataRows);
                    }

                    // Backward Wrap-around Pass 2: totalDataRows-1..startRow
                    if (query.Options.WrapAround)
                    {
                        for (long r = totalDataRows - 1; r >= startRow; r--)
                        {
                            ct.ThrowIfCancellationRequested();
                            int cMin = (r == startRow)
                                ? (includeStartCell ? startCol + 1 : startCol)
                                : 0;
                            if (cMin < colCount)
                            {
                                SearchMatch? hit = scanner.FindInDataRow(r, query, cMin, colCount - 1, forward: false);
                                if (hit.HasValue)
                                {
                                    return hit;
                                }
                            }
                            ReportScanProgress(progress, ++scanned, totalDataRows);
                        }
                    }
                }

                return null;
            }
            finally
            {
                scanner.Dispose();
            }
        }, ct);
    }

    /// <summary>
    /// Scans the entire document across all CPU cores to count matches and collect up to maxSampleResults navigable hits.
    /// </summary>
    public static async Task<SearchSummary> FindAllAsync(
        CsvDocument doc,
        CompiledQuery query,
        int maxSampleResults = 1000,
        IProgress<SearchProgress>? progress = null,
        CancellationToken ct = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        if (!doc.IsIndexingComplete)
        {
            await doc.ContinueIndexingAsync(ct: ct).ConfigureAwait(false);
        }

        long totalDataRows = doc.DataRowCount;
        int colCount = doc.ColumnCount;
        if (totalDataRows <= 0 || colCount <= 0)
        {
            return new SearchSummary(0, [], sw.Elapsed);
        }

        const long ChunkSize = 8192;
        long chunkCount = (totalDataRows + ChunkSize - 1) / ChunkSize;

        long totalMatches = 0;
        long rowsScanned = 0;
        var sampleBag = new ConcurrentBag<SearchMatch>();
        int sampleCountApprox = 0;

        await Task.Run(() =>
        {
            Parallel.For(
                0L,
                chunkCount,
                new ParallelOptions
                {
                    CancellationToken = ct,
                    MaxDegreeOfParallelism = Environment.ProcessorCount
                },
                () => new RowSpanScanner(doc),
                (chunkIdx, _, localScanner) =>
                {
                    long rowStart = chunkIdx * ChunkSize;
                    long rowEnd = Math.Min(totalDataRows, rowStart + ChunkSize);
                    long localHits = localScanner.CollectMatchesInDataRange(
                        rowStart,
                        rowEnd,
                        query,
                        colCount,
                        sampleBag,
                        ref sampleCountApprox,
                        maxSampleResults);

                    long updatedMatches = Interlocked.Add(ref totalMatches, localHits);
                    long updatedScanned = Interlocked.Add(ref rowsScanned, rowEnd - rowStart);
                    if ((chunkIdx & 7) == 0)
                    {
                        progress?.Report(new SearchProgress(updatedScanned, totalDataRows, updatedMatches));
                    }

                    return localScanner;
                },
                localScanner => localScanner.Dispose());
        }, ct).ConfigureAwait(false);

        List<SearchMatch> orderedSamples = sampleBag
            .OrderBy(m => m.DataRow)
            .ThenBy(m => m.Column)
            .Take(maxSampleResults)
            .ToList();

        progress?.Report(new SearchProgress(totalDataRows, totalDataRows, totalMatches));
        sw.Stop();
        return new SearchSummary(totalMatches, orderedSamples, sw.Elapsed);
    }

    public static bool ReplaceSingleCell(CsvDocument doc, CellCoordinate cell, CompiledQuery query)
    {
        if (query.Options.TargetColumn is int targetCol && targetCol != cell.Column)
        {
            return false;
        }

        string current = doc.GetCell(cell.DataRow, cell.Column);
        var (changed, newVal, _) = query.ReplaceInCell(current);
        if (!changed)
        {
            return false;
        }

        doc.SetCell(cell.DataRow, cell.Column, newVal);
        return true;
    }

    /// <summary>
    /// Replaces all matching cells across the entire document.
    /// Up to 500,000 cell changes are recorded in an instant Undoable overlay;
    /// massive multi-million-row replacements transparently stream to a temporary swap file
    /// so memory stays strictly bounded even on 20 GB files.
    /// </summary>
    public static async Task<ReplaceSummary> ReplaceAllAsync(
        CsvDocument doc,
        CompiledQuery query,
        IProgress<SearchProgress>? progress = null,
        CancellationToken ct = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        if (!doc.IsIndexingComplete)
        {
            await doc.ContinueIndexingAsync(ct: ct).ConfigureAwait(false);
        }

        long totalDataRows = doc.DataRowCount;
        int colCount = doc.ColumnCount;
        if (totalDataRows <= 0 || colCount <= 0)
        {
            return new ReplaceSummary(0, 0, false, sw.Elapsed);
        }

        int? targetCol = query.Options.TargetColumn;
        int cStart = targetCol ?? 0;
        int cEnd = targetCol.HasValue ? targetCol.Value + 1 : colCount;
        if (cStart < 0 || cStart >= colCount)
        {
            return new ReplaceSummary(0, 0, false, sw.Elapsed);
        }

        // Phase 1: Try fast undoable overlay collection up to MaxUndoableReplaceCells
        var pendingEdits = new List<(long DataRow, int Column, string NewValue)>(1024);
        long occurrences = 0;
        bool exceededOverlayBudget = false;

        await Task.Run(() =>
        {
            using var scanner = new RowSpanScanner(doc);
            for (long r = 0; r < totalDataRows; r++)
            {
                ct.ThrowIfCancellationRequested();

                if (scanner.RowMayContainMatch(r, query, cStart, cEnd - 1))
                {
                    string[] cells = doc.GetDataRowCells(r);
                    int maxC = Math.Min(cEnd, cells.Length);
                    for (int c = cStart; c < maxC; c++)
                    {
                        var (changed, updated, count) = query.ReplaceInCell(cells[c]);
                        if (changed)
                        {
                            pendingEdits.Add((r, c, updated));
                            occurrences += count;
                            if (pendingEdits.Count > MaxUndoableReplaceCells)
                            {
                                exceededOverlayBudget = true;
                                return;
                            }
                        }
                    }
                }

                if ((r & 32767) == 0)
                {
                    progress?.Report(new SearchProgress(r, totalDataRows, occurrences));
                }
            }
        }, ct).ConfigureAwait(false);

        if (!exceededOverlayBudget)
        {
            if (pendingEdits.Count > 0)
            {
                doc.SetCellsBatch(pendingEdits, $"Replace All ({pendingEdits.Count:N0} cells)");
            }
            progress?.Report(new SearchProgress(totalDataRows, totalDataRows, occurrences));
            sw.Stop();
            return new ReplaceSummary(pendingEdits.Count, occurrences, false, sw.Elapsed);
        }

        // Phase 2: Massive multi-GB replacement (> 500,000 cells) -> Stream directly to disk swap file
        pendingEdits.Clear();
        pendingEdits.TrimExcess();

        var (cellsModified, totalOccurrences) = await StreamMassiveReplaceToSwapAsync(doc, query, cStart, cEnd, progress, ct)
            .ConfigureAwait(false);

        sw.Stop();
        return new ReplaceSummary(cellsModified, totalOccurrences, true, sw.Elapsed);
    }

    private static async Task<(long CellsModified, long Occurrences)> StreamMassiveReplaceToSwapAsync(
        CsvDocument doc,
        CompiledQuery query,
        int colStart,
        int colEnd,
        IProgress<SearchProgress>? progress,
        CancellationToken ct)
    {
        string baseDir = !string.IsNullOrEmpty(doc.FilePath)
            ? (Path.GetDirectoryName(doc.FilePath) ?? Path.GetTempPath())
            : Path.GetTempPath();

        string swapPath = Path.Combine(baseDir, $".velocity_swap_{Guid.NewGuid():N}.csv");
        long cellsModified = 0;
        long totalOccurrences = 0;

        try
        {
            await Task.Run(() =>
            {
                CsvDialect dialect = doc.Dialect;
                long totalDocRows = doc.TotalDocumentRows;
                int colCount = doc.ColumnCount;
                bool hasHeader = dialect.HasHeaderRow;

                using var outStream = new FileStream(
                    swapPath,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 256 * 1024,
                    FileOptions.SequentialScan);

                if (dialect.EmitBom)
                {
                    byte[] preamble = dialect.Encoding.GetPreamble();
                    if (preamble.Length > 0)
                    {
                        outStream.Write(preamble);
                    }
                }

                var sb = new StringBuilder(1024);
                using var scanner = new RowSpanScanner(doc);

                for (long docRow = 0; docRow < totalDocRows; docRow++)
                {
                    ct.ThrowIfCancellationRequested();

                    if (hasHeader && docRow == 0)
                    {
                        string[] headerCells = doc.GetDocumentRowCells(0);
                        CsvRowParser.WriteRow(headerCells, dialect, outStream, sb, colCount);
                        continue;
                    }

                    long dataRow = hasHeader ? docRow - 1 : docRow;
                    string[] rowCells = doc.GetDataRowCells(dataRow);

                    int limit = Math.Min(colEnd, rowCells.Length);
                    for (int c = colStart; c < limit; c++)
                    {
                        var (changed, updated, count) = query.ReplaceInCell(rowCells[c]);
                        if (changed)
                        {
                            rowCells[c] = updated;
                            cellsModified++;
                            totalOccurrences += count;
                        }
                    }

                    CsvRowParser.WriteRow(rowCells, dialect, outStream, sb, colCount);

                    if ((dataRow & 32767) == 0)
                    {
                        progress?.Report(new SearchProgress(dataRow, totalDocRows, totalOccurrences));
                    }
                }

                outStream.Flush();
            }, ct).ConfigureAwait(false);

            doc.SwapToTransformedBackingFile(swapPath);
            await doc.ContinueIndexingAsync(ct: ct).ConfigureAwait(false);
            return (cellsModified, totalOccurrences);
        }
        catch
        {
            try
            {
                if (File.Exists(swapPath))
                {
                    File.Delete(swapPath);
                }
            }
            catch
            {
                // Ignore swap cleanup error
            }
            throw;
        }
    }

    private static void ReportScanProgress(IProgress<SearchProgress>? progress, long scanned, long total)
    {
        if (progress != null && (scanned & 32767) == 0)
        {
            progress.Report(new SearchProgress(scanned, total, 0));
        }
    }

    /// <summary>
    /// Thread-local zero-allocation row scanner backed by rented char[] buffers.
    /// Reads unmodified physical rows directly from MappedFileSource into Span&lt;char&gt;
    /// without allocating strings unless a match is found.
    /// </summary>
    private sealed class RowSpanScanner : IDisposable
    {
        private readonly CsvDocument _doc;
        private char[] _lineBuffer;
        private char[] _unescapeBuffer;

        public RowSpanScanner(CsvDocument doc)
        {
            _doc = doc;
            _lineBuffer = ArrayPool<char>.Shared.Rent(64 * 1024);
            _unescapeBuffer = ArrayPool<char>.Shared.Rent(16 * 1024);
        }

        public SearchMatch? FindInDataRow(long dataRow, CompiledQuery query, int minCol, int maxCol, bool forward)
        {
            if (query.Options.TargetColumn is int target)
            {
                if (target < minCol || target > maxCol)
                {
                    return null;
                }
                minCol = target;
                maxCol = target;
            }

            if (_doc.TryDecodeUnmodifiedPhysicalDataRow(dataRow, ref _lineBuffer, out int charLen, out char delim, out char quote))
            {
                return ScanSpanFieldsForFirstMatch(dataRow, _lineBuffer.AsSpan(0, charLen), delim, quote, query, minCol, maxCol, forward);
            }

            // Fallback for edited/inserted rows or structural column remap
            string[] cells = _doc.GetDataRowCells(dataRow);
            int hi = Math.Min(maxCol, cells.Length - 1);
            if (forward)
            {
                for (int c = minCol; c <= hi; c++)
                {
                    if (query.IsMatch(cells[c].AsSpan()))
                    {
                        return new SearchMatch(dataRow, c, TruncatePreview(cells[c]));
                    }
                }
            }
            else
            {
                for (int c = hi; c >= minCol; c--)
                {
                    if (query.IsMatch(cells[c].AsSpan()))
                    {
                        return new SearchMatch(dataRow, c, TruncatePreview(cells[c]));
                    }
                }
            }

            return null;
        }

        public bool RowMayContainMatch(long dataRow, CompiledQuery query, int minCol, int maxCol)
        {
            return FindInDataRow(dataRow, query, minCol, maxCol, forward: true).HasValue;
        }

        public long CollectMatchesInDataRange(
            long startRow,
            long endRow,
            CompiledQuery query,
            int colCount,
            ConcurrentBag<SearchMatch> samples,
            ref int sampleCountApprox,
            int maxSamples)
        {
            int minCol = query.Options.TargetColumn ?? 0;
            int maxCol = query.Options.TargetColumn ?? (colCount - 1);
            if (minCol < 0 || minCol >= colCount)
            {
                return 0;
            }

            Span<ByteSlice> batchSlices = stackalloc ByteSlice[256];
            long totalHits = 0;
            long cursor = startRow;

            while (cursor < endRow)
            {
                int want = (int)Math.Min(256, endRow - cursor);
                int got = _doc.TryGetUnmodifiedPhysicalRowSlices(cursor, want, batchSlices, out Encoding enc, out char delim, out char quote);

                if (got > 0)
                {
                    for (int i = 0; i < got; i++)
                    {
                        ByteSlice slice = batchSlices[i];
                        ReadOnlySpan<byte> raw = _doc.GetRawSourceSpan(slice);
                        int maxChars = enc.GetMaxCharCount(raw.Length);
                        if (_lineBuffer.Length < maxChars)
                        {
                            ArrayPool<char>.Shared.Return(_lineBuffer);
                            _lineBuffer = ArrayPool<char>.Shared.Rent(Math.Max(maxChars, _lineBuffer.Length * 2));
                        }
                        int charLen = raw.IsEmpty ? 0 : enc.GetChars(raw, _lineBuffer);
                        totalHits += ScanSpanFieldsAllMatches(
                            cursor + i,
                            _lineBuffer.AsSpan(0, charLen),
                            delim,
                            quote,
                            query,
                            minCol,
                            maxCol,
                            samples,
                            ref sampleCountApprox,
                            maxSamples);
                    }
                    cursor += got;
                }
                else
                {
                    totalHits += CollectMatchesInDataRow(cursor, query, colCount, samples, ref sampleCountApprox, maxSamples);
                    cursor++;
                }
            }

            return totalHits;
        }

        public int CollectMatchesInDataRow(
            long dataRow,
            CompiledQuery query,
            int colCount,
            ConcurrentBag<SearchMatch> samples,
            ref int sampleCountApprox,
            int maxSamples)
        {
            int minCol = query.Options.TargetColumn ?? 0;
            int maxCol = query.Options.TargetColumn ?? (colCount - 1);
            if (minCol < 0 || minCol >= colCount)
            {
                return 0;
            }

            if (_doc.TryDecodeUnmodifiedPhysicalDataRow(dataRow, ref _lineBuffer, out int charLen, out char delim, out char quote))
            {
                return ScanSpanFieldsAllMatches(
                    dataRow,
                    _lineBuffer.AsSpan(0, charLen),
                    delim,
                    quote,
                    query,
                    minCol,
                    maxCol,
                    samples,
                    ref sampleCountApprox,
                    maxSamples);
            }

            string[] cells = _doc.GetDataRowCells(dataRow);
            int hi = Math.Min(maxCol, cells.Length - 1);
            int hits = 0;
            for (int c = minCol; c <= hi; c++)
            {
                if (query.IsMatch(cells[c].AsSpan()))
                {
                    hits++;
                    if (Volatile.Read(ref sampleCountApprox) < maxSamples)
                    {
                        int cur = Interlocked.Increment(ref sampleCountApprox);
                        if (cur <= maxSamples)
                        {
                            samples.Add(new SearchMatch(dataRow, c, TruncatePreview(cells[c])));
                        }
                    }
                }
            }
            return hits;
        }

        private SearchMatch? ScanSpanFieldsForFirstMatch(
            long dataRow,
            ReadOnlySpan<char> line,
            char delim,
            char quote,
            CompiledQuery query,
            int minCol,
            int maxCol,
            bool forward)
        {
            line = StripNewlines(line);
            int pos = 0;
            int col = 0;
            SearchMatch? lastBackwardHit = null;

            while (pos <= line.Length && col <= maxCol)
            {
                ReadOnlySpan<char> field = ReadNextFieldSpan(line, ref pos, delim, quote);
                if (col >= minCol && query.IsMatch(field))
                {
                    var match = new SearchMatch(dataRow, col, TruncatePreview(field));
                    if (forward)
                    {
                        return match;
                    }
                    lastBackwardHit = match;
                }
                col++;
                if (pos > line.Length)
                {
                    break;
                }
            }

            return lastBackwardHit;
        }

        private int ScanSpanFieldsAllMatches(
            long dataRow,
            ReadOnlySpan<char> line,
            char delim,
            char quote,
            CompiledQuery query,
            int minCol,
            int maxCol,
            ConcurrentBag<SearchMatch> samples,
            ref int sampleCountApprox,
            int maxSamples)
        {
            line = StripNewlines(line);
            int pos = 0;
            int col = 0;
            int hits = 0;

            while (pos <= line.Length && col <= maxCol)
            {
                ReadOnlySpan<char> field = ReadNextFieldSpan(line, ref pos, delim, quote);
                if (col >= minCol && query.IsMatch(field))
                {
                    hits++;
                    if (Volatile.Read(ref sampleCountApprox) < maxSamples)
                    {
                        int cur = Interlocked.Increment(ref sampleCountApprox);
                        if (cur <= maxSamples)
                        {
                            samples.Add(new SearchMatch(dataRow, col, TruncatePreview(field)));
                        }
                    }
                }
                col++;
                if (pos > line.Length)
                {
                    break;
                }
            }

            return hits;
        }

        private ReadOnlySpan<char> ReadNextFieldSpan(ReadOnlySpan<char> line, ref int pos, char delim, char quote)
        {
            int len = line.Length;
            if (pos == len)
            {
                pos = len + 1;
                return ReadOnlySpan<char>.Empty;
            }

            if (line[pos] == quote)
            {
                pos++; // skip opening quote
                int start = pos;
                bool hasEscaped = false;

                while (pos < len)
                {
                    if (line[pos] == quote)
                    {
                        if (pos + 1 < len && line[pos + 1] == quote)
                        {
                            hasEscaped = true;
                            pos += 2;
                            continue;
                        }
                        break;
                    }
                    pos++;
                }

                ReadOnlySpan<char> inner = line[start..pos];
                if (pos < len && line[pos] == quote)
                {
                    pos++;
                }

                // Skip until next delimiter
                while (pos < len && line[pos] != delim)
                {
                    pos++;
                }
                pos = (pos == len) ? len + 1 : pos + 1;

                if (!hasEscaped)
                {
                    return inner;
                }

                EnsureUnescapeCapacity(inner.Length);
                int dst = 0;
                for (int i = 0; i < inner.Length; i++)
                {
                    char c = inner[i];
                    _unescapeBuffer[dst++] = c;
                    if (c == quote && i + 1 < inner.Length && inner[i + 1] == quote)
                    {
                        i++;
                    }
                }
                return _unescapeBuffer.AsSpan(0, dst);
            }
            else
            {
                int rel = line[pos..].IndexOf(delim);
                if (rel < 0)
                {
                    ReadOnlySpan<char> tail = line[pos..];
                    pos = len + 1;
                    return tail;
                }

                ReadOnlySpan<char> slice = line.Slice(pos, rel);
                pos += rel + 1;
                return slice;
            }
        }

        private void EnsureUnescapeCapacity(int needed)
        {
            if (_unescapeBuffer.Length >= needed)
            {
                return;
            }
            ArrayPool<char>.Shared.Return(_unescapeBuffer);
            _unescapeBuffer = ArrayPool<char>.Shared.Rent(Math.Max(needed, _unescapeBuffer.Length * 2));
        }

        private static ReadOnlySpan<char> StripNewlines(ReadOnlySpan<char> s)
        {
            if (!s.IsEmpty && s[^1] == '\n') s = s[..^1];
            if (!s.IsEmpty && s[^1] == '\r') s = s[..^1];
            return s;
        }

        private static string TruncatePreview(ReadOnlySpan<char> text)
        {
            const int MaxLen = 120;
            return text.Length <= MaxLen ? text.ToString() : string.Concat(text[..MaxLen], "…");
        }

        public void Dispose()
        {
            if (_lineBuffer.Length > 0)
            {
                ArrayPool<char>.Shared.Return(_lineBuffer);
                _lineBuffer = [];
            }
            if (_unescapeBuffer.Length > 0)
            {
                ArrayPool<char>.Shared.Return(_unescapeBuffer);
                _unescapeBuffer = [];
            }
        }
    }
}
