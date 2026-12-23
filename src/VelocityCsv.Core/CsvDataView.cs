using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace VelocityCsv.Core;

public enum SortDirection
{
    Ascending,
    Descending
}

public enum SortValueMode
{
    Auto,
    Numeric,
    TextIgnoreCase,
    TextCaseSensitive
}

public sealed record SortCriterion(
    int ColumnIndex,
    SortDirection Direction,
    SortValueMode Mode = SortValueMode.Auto);

public readonly record struct ViewTransformProgress(string Stage, long Processed, long Total);

/// <summary>
/// Non-destructive virtual view projection over a CsvDocument supporting
/// multi-column filtering (plain text, exact, negation, empty/non-empty, numeric &gt;/&lt;/=/!=, and /regex/)
/// and multi-column sorting (Auto numeric/date/text, Numeric, Case-Insensitive, Case-Sensitive)
/// across all CPU cores.
/// When no filter or sort is active, uses 0 bytes of extra RAM (O(1) identity mapping).
/// </summary>
public sealed class CsvDataView
{
    private readonly CsvDocument _doc;
    private readonly Dictionary<int, string> _columnFilterExpressions = [];
    private readonly List<SortCriterion> _sortCriteria = [];

    private long[]? _projectedDataRows; // null when IsIdentityView == true

    public CsvDataView(CsvDocument document)
    {
        _doc = document;
    }

    public CsvDocument Document => _doc;

    public bool HasActiveFilters => _columnFilterExpressions.Count > 0;
    public bool HasActiveSorts => _sortCriteria.Count > 0;
    public bool IsIdentityView => _projectedDataRows == null;

    public IReadOnlyDictionary<int, string> ColumnFilters => _columnFilterExpressions;
    public IReadOnlyList<SortCriterion> SortCriteria => _sortCriteria;

    public long ViewRowCount => _projectedDataRows?.LongLength ?? _doc.DataRowCount;

    public long ViewRowToDataRow(long viewRow)
    {
        long[]? map = _projectedDataRows;
        if (map == null)
        {
            return viewRow;
        }
        if ((ulong)viewRow >= (ulong)map.LongLength)
        {
            return Math.Clamp(viewRow, 0, Math.Max(0, _doc.DataRowCount - 1));
        }
        return map[viewRow];
    }

    public string GetCell(long viewRow, int column)
    {
        if (ViewRowCount == 0) return string.Empty;
        return _doc.GetCell(ViewRowToDataRow(viewRow), column);
    }

    public string[] GetRowCells(long viewRow)
    {
        if (ViewRowCount == 0) return [];
        return _doc.GetDataRowCells(ViewRowToDataRow(viewRow));
    }

    public void SetCell(long viewRow, int column, string newValue)
    {
        if (ViewRowCount == 0) return;
        _doc.SetCell(ViewRowToDataRow(viewRow), column, newValue);
    }

    public int SetCellsBatch(IReadOnlyList<(long ViewRow, int Column, string NewValue)> viewEdits, string description = "Edit Cells")
    {
        if (viewEdits.Count == 0) return 0;
        var docEdits = new List<(long DataRow, int Column, string NewValue)>(viewEdits.Count);
        foreach (var (vr, col, val) in viewEdits)
        {
            if (vr >= 0 && vr < ViewRowCount)
            {
                docEdits.Add((ViewRowToDataRow(vr), col, val));
            }
        }
        return _doc.SetCellsBatch(docEdits, description);
    }

    public string GetColumnFilter(int columnIndex)
        => _columnFilterExpressions.TryGetValue(columnIndex, out string? expr) ? expr : string.Empty;

    public void SetColumnFilter(int columnIndex, string? expression)
    {
        if (string.IsNullOrWhiteSpace(expression))
        {
            _columnFilterExpressions.Remove(columnIndex);
        }
        else
        {
            _columnFilterExpressions[columnIndex] = expression.Trim();
        }
    }

    public void ClearAllFilters() => _columnFilterExpressions.Clear();

    public void SetSortCriteria(IEnumerable<SortCriterion> criteria)
    {
        _sortCriteria.Clear();
        var seenCols = new HashSet<int>();
        foreach (var c in criteria)
        {
            if (c.ColumnIndex >= 0 && c.ColumnIndex < _doc.ColumnCount && seenCols.Add(c.ColumnIndex))
            {
                _sortCriteria.Add(c);
            }
        }
    }

    public void ClearAllSorts() => _sortCriteria.Clear();

    public void ResetAll()
    {
        _columnFilterExpressions.Clear();
        _sortCriteria.Clear();
        _projectedDataRows = null;
    }

    /// <summary>
    /// Cycles sort state when clicking a column header:
    /// - Normal click: makes column the primary sort (Ascending -> Descending -> None).
    /// - Shift+Click (multiColumnAppend = true): adds column as next multi-sort level, or cycles Asc -> Desc -> Removed!
    /// </summary>
    public void ToggleColumnHeaderSort(int columnIndex, bool multiColumnAppend)
    {
        if (columnIndex < 0 || columnIndex >= _doc.ColumnCount) return;

        int existingIdx = _sortCriteria.FindIndex(s => s.ColumnIndex == columnIndex);

        if (!multiColumnAppend)
        {
            if (existingIdx == 0 && _sortCriteria.Count == 1)
            {
                SortCriterion current = _sortCriteria[0];
                if (current.Direction == SortDirection.Ascending)
                {
                    _sortCriteria[0] = current with { Direction = SortDirection.Descending };
                }
                else
                {
                    _sortCriteria.Clear();
                }
            }
            else
            {
                SortDirection nextDir = (existingIdx >= 0 && _sortCriteria[existingIdx].Direction == SortDirection.Ascending)
                    ? SortDirection.Descending
                    : SortDirection.Ascending;
                _sortCriteria.Clear();
                _sortCriteria.Add(new SortCriterion(columnIndex, nextDir));
            }
        }
        else
        {
            if (existingIdx < 0)
            {
                _sortCriteria.Add(new SortCriterion(columnIndex, SortDirection.Ascending));
            }
            else if (_sortCriteria[existingIdx].Direction == SortDirection.Ascending)
            {
                _sortCriteria[existingIdx] = _sortCriteria[existingIdx] with { Direction = SortDirection.Descending };
            }
            else
            {
                _sortCriteria.RemoveAt(existingIdx);
            }
        }
    }

    /// <summary>
    /// Keeps active column filter &amp; sort column indices aligned when a column is dragged to a new visual index.
    /// </summary>
    public void RemapAfterColumnMove(int fromIndex, int toIndex)
    {
        if (fromIndex == toIndex) return;

        if (_columnFilterExpressions.Count > 0)
        {
            var updatedFilters = new Dictionary<int, string>(_columnFilterExpressions.Count);
            foreach (var (col, expr) in _columnFilterExpressions)
            {
                updatedFilters[RemapMovedIndex(col, fromIndex, toIndex)] = expr;
            }
            _columnFilterExpressions.Clear();
            foreach (var (col, expr) in updatedFilters)
            {
                _columnFilterExpressions[col] = expr;
            }
        }

        for (int i = 0; i < _sortCriteria.Count; i++)
        {
            int remapped = RemapMovedIndex(_sortCriteria[i].ColumnIndex, fromIndex, toIndex);
            _sortCriteria[i] = _sortCriteria[i] with { ColumnIndex = remapped };
        }
    }

    private static int RemapMovedIndex(int index, int from, int to)
    {
        if (index == from) return to;
        if (from < to && index > from && index <= to) return index - 1;
        if (to < from && index >= to && index < from) return index + 1;
        return index;
    }

    /// <summary>
    /// Returns 1-based sort priority order and direction for a column header badge (or null if unsorted).
    /// </summary>
    public (int Priority1Based, SortDirection Direction)? GetColumnSortBadge(int columnIndex)
    {
        for (int i = 0; i < _sortCriteria.Count; i++)
        {
            if (_sortCriteria[i].ColumnIndex == columnIndex)
            {
                return (i + 1, _sortCriteria[i].Direction);
            }
        }
        return null;
    }

    /// <summary>
    /// Executes multi-core filtering and multi-column key-extracted parallel sorting.
    /// </summary>
    public async Task RebuildAsync(
        IProgress<ViewTransformProgress>? progress = null,
        CancellationToken ct = default)
    {
        // Prune out-of-range column indices
        int colCount = _doc.ColumnCount;
        foreach (int k in _columnFilterExpressions.Keys.Where(k => k < 0 || k >= colCount).ToList())
        {
            _columnFilterExpressions.Remove(k);
        }
        _sortCriteria.RemoveAll(s => s.ColumnIndex < 0 || s.ColumnIndex >= colCount);

        if (_columnFilterExpressions.Count == 0 && _sortCriteria.Count == 0)
        {
            _projectedDataRows = null;
            return;
        }

        if (!_doc.IsIndexingComplete)
        {
            progress?.Report(new ViewTransformProgress("Finishing file index...", _doc.IndexedBytes, _doc.OriginalFileSizeBytes));
            await _doc.ContinueIndexingAsync(ct: ct).ConfigureAwait(false);
        }

        long totalRows = _doc.DataRowCount;
        if (totalRows <= 0)
        {
            _projectedDataRows = [];
            return;
        }

        // Compile filter predicates
        CompiledColumnFilter[] filters = _columnFilterExpressions
            .OrderBy(kv => kv.Key)
            .Select(kv => CompiledColumnFilter.Compile(kv.Key, kv.Value))
            .ToArray();

        SortCriterion[] sorts = _sortCriteria.ToArray();

        long[] result = await Task.Run(() =>
        {
            // STEP 1: Multi-Core Zero-Alloc Filter Scan (or direct sequence if only sorting)
            long[] candidateRows;
            if (filters.Length == 0)
            {
                candidateRows = new long[totalRows];
                for (long i = 0; i < totalRows; i++)
                {
                    candidateRows[i] = i;
                }
            }
            else
            {
                candidateRows = RunParallelFilterPass(totalRows, colCount, filters, progress, ct);
            }

            // STEP 2: Multi-Core Multi-Column Key-Extracted Sort
            if (sorts.Length > 0 && candidateRows.Length > 1)
            {
                RunParallelMultiColumnSort(candidateRows, sorts, progress, ct);
            }

            return candidateRows;
        }, ct).ConfigureAwait(false);

        _projectedDataRows = result;
    }

    /// <summary>
    /// Streams the currently visible filtered &amp; sorted rows to a new CSV file.
    /// </summary>
    public Task ExportVisibleRowsAsync(
        string targetPath,
        IProgress<SaveProgress>? progress = null,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            CsvDialect dialect = _doc.Dialect;
            int colCount = _doc.ColumnCount;
            long rowCount = ViewRowCount;

            using var outStream = new FileStream(
                targetPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 256 * 1024,
                FileOptions.SequentialScan);

            if (dialect.EmitBom)
            {
                byte[] preamble = dialect.Encoding.GetPreamble();
                if (preamble.Length > 0) outStream.Write(preamble);
            }

            var sb = new StringBuilder(1024);
            if (dialect.HasHeaderRow)
            {
                CsvRowParser.WriteRow(_doc.GetColumnHeaders(), dialect, outStream, sb, colCount);
            }

            for (long vr = 0; vr < rowCount; vr++)
            {
                ct.ThrowIfCancellationRequested();
                string[] cells = GetRowCells(vr);
                CsvRowParser.WriteRow(cells, dialect, outStream, sb, colCount);
                if ((vr & 32767) == 0)
                {
                    progress?.Report(new SaveProgress(vr, rowCount));
                }
            }

            outStream.Flush();
            progress?.Report(new SaveProgress(rowCount, rowCount));
        }, ct);
    }

    // ===================== PARALLEL ZERO-ALLOC FILTER ENGINE =====================

    private long[] RunParallelFilterPass(
        long totalRows,
        int colCount,
        CompiledColumnFilter[] filters,
        IProgress<ViewTransformProgress>? progress,
        CancellationToken ct)
    {
        const long ChunkSize = 8192;
        int chunkCount = (int)((totalRows + ChunkSize - 1) / ChunkSize);
        var chunkResults = new List<long>?[chunkCount];
        int maxFilterCol = filters.Max(f => f.ColumnIndex);
        long processedRows = 0;

        Parallel.For(
            0,
            chunkCount,
            new ParallelOptions
            {
                CancellationToken = ct,
                MaxDegreeOfParallelism = Environment.ProcessorCount
            },
            () => (LineBuf: ArrayPool<char>.Shared.Rent(64 * 1024), UnescBuf: ArrayPool<char>.Shared.Rent(16 * 1024)),
            (chunkIdx, _, state) =>
            {
                char[] lineBuf = state.LineBuf;
                char[] unescBuf = state.UnescBuf;

                long startRow = (long)chunkIdx * ChunkSize;
                long endRow = Math.Min(totalRows, startRow + ChunkSize);
                var hits = new List<long>(256);
                Span<ByteSlice> slices = stackalloc ByteSlice[256];

                long cursor = startRow;
                while (cursor < endRow)
                {
                    int want = (int)Math.Min(256, endRow - cursor);
                    int got = _doc.TryGetUnmodifiedPhysicalRowSlices(cursor, want, slices, out Encoding enc, out char delim, out char quote);
                    if (got > 0)
                    {
                        for (int i = 0; i < got; i++)
                        {
                            ReadOnlySpan<byte> raw = _doc.GetRawSourceSpan(slices[i]);
                            int maxChars = enc.GetMaxCharCount(raw.Length);
                            if (lineBuf.Length < maxChars)
                            {
                                ArrayPool<char>.Shared.Return(lineBuf);
                                lineBuf = ArrayPool<char>.Shared.Rent(Math.Max(maxChars, lineBuf.Length * 2));
                            }
                            int charLen = raw.IsEmpty ? 0 : enc.GetChars(raw, lineBuf);
                            if (RowSpanMatchesAllFilters(lineBuf.AsSpan(0, charLen), delim, quote, filters, maxFilterCol, ref unescBuf))
                            {
                                hits.Add(cursor + i);
                            }
                        }
                        cursor += got;
                    }
                    else
                    {
                        string[] cells = _doc.GetDataRowCells(cursor);
                        bool ok = true;
                        for (int f = 0; f < filters.Length; f++)
                        {
                            int col = filters[f].ColumnIndex;
                            ReadOnlySpan<char> val = col < cells.Length ? cells[col].AsSpan() : ReadOnlySpan<char>.Empty;
                            if (!filters[f].Matches(val))
                            {
                                ok = false;
                                break;
                            }
                        }
                        if (ok) hits.Add(cursor);
                        cursor++;
                    }
                }

                chunkResults[chunkIdx] = hits;
                long done = Interlocked.Add(ref processedRows, endRow - startRow);
                if ((chunkIdx & 7) == 0)
                {
                    progress?.Report(new ViewTransformProgress("Filtering rows...", done, totalRows));
                }

                return (lineBuf, unescBuf);
            },
            state =>
            {
                ArrayPool<char>.Shared.Return(state.LineBuf);
                ArrayPool<char>.Shared.Return(state.UnescBuf);
            });

        // Flatten ordered chunk results into a single contiguous long[]
        long totalHits = 0;
        for (int i = 0; i < chunkCount; i++)
        {
            totalHits += chunkResults[i]?.Count ?? 0;
        }

        var merged = new long[totalHits];
        long dst = 0;
        for (int i = 0; i < chunkCount; i++)
        {
            List<long>? list = chunkResults[i];
            if (list == null || list.Count == 0) continue;
            for (int j = 0; j < list.Count; j++)
            {
                merged[dst++] = list[j];
            }
        }

        return merged;
    }

    private static bool RowSpanMatchesAllFilters(
        ReadOnlySpan<char> line,
        char delim,
        char quote,
        CompiledColumnFilter[] sortedFilters,
        int maxFilterCol,
        ref char[] unescapeBuf)
    {
        if (!line.IsEmpty && line[^1] == '\n') line = line[..^1];
        if (!line.IsEmpty && line[^1] == '\r') line = line[..^1];

        int pos = 0;
        int col = 0;
        int fIdx = 0;

        while (fIdx < sortedFilters.Length && col <= maxFilterCol)
        {
            ReadOnlySpan<char> field = pos <= line.Length
                ? ReadNextFieldSpan(line, ref pos, delim, quote, ref unescapeBuf)
                : ReadOnlySpan<char>.Empty;

            while (fIdx < sortedFilters.Length && sortedFilters[fIdx].ColumnIndex == col)
            {
                if (!sortedFilters[fIdx].Matches(field))
                {
                    return false;
                }
                fIdx++;
            }

            col++;
        }

        return fIdx == sortedFilters.Length;
    }

    private static ReadOnlySpan<char> ReadNextFieldSpan(
        ReadOnlySpan<char> line,
        ref int pos,
        char delim,
        char quote,
        ref char[] unescapeBuf)
    {
        int len = line.Length;
        if (pos == len)
        {
            pos = len + 1;
            return ReadOnlySpan<char>.Empty;
        }

        if (line[pos] == quote)
        {
            pos++;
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
            if (pos < len && line[pos] == quote) pos++;
            while (pos < len && line[pos] != delim) pos++;
            pos = (pos == len) ? len + 1 : pos + 1;

            if (!hasEscaped) return inner;

            if (unescapeBuf.Length < inner.Length)
            {
                ArrayPool<char>.Shared.Return(unescapeBuf);
                unescapeBuf = ArrayPool<char>.Shared.Rent(Math.Max(inner.Length, unescapeBuf.Length * 2));
            }

            int dst = 0;
            for (int i = 0; i < inner.Length; i++)
            {
                char c = inner[i];
                unescapeBuf[dst++] = c;
                if (c == quote && i + 1 < inner.Length && inner[i + 1] == quote) i++;
            }
            return unescapeBuf.AsSpan(0, dst);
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

    // ===================== PARALLEL MULTI-COLUMN SORT ENGINE =====================

    private readonly struct ExtractedCellKey
    {
        public readonly double NumValue;
        public readonly string TextValue;
        public readonly byte Kind; // 0 = NonEmptyNumericOrDate, 1 = NonEmptyText, 2 = Empty

        public ExtractedCellKey(double num, string text, byte kind)
        {
            NumValue = num;
            TextValue = text;
            Kind = kind;
        }

        public static ExtractedCellKey Extract(ReadOnlySpan<char> span, SortValueMode mode)
        {
            ReadOnlySpan<char> trimmed = span.Trim();
            if (trimmed.IsEmpty)
            {
                return new ExtractedCellKey(0, string.Empty, 2);
            }

            if (mode is SortValueMode.Auto or SortValueMode.Numeric)
            {
                if (TryParseNumericOrIsoDate(trimmed, out double num))
                {
                    return new ExtractedCellKey(num, mode == SortValueMode.Numeric ? string.Empty : trimmed.ToString(), 0);
                }
                if (mode == SortValueMode.Numeric)
                {
                    // Non-numeric strings sort after valid numbers when Numeric mode is forced
                    return new ExtractedCellKey(0, trimmed.ToString(), 1);
                }
            }

            return new ExtractedCellKey(0, trimmed.ToString(), 1);
        }
    }

    private struct RowSortRecord
    {
        public long DataRow;
        public ExtractedCellKey Primary;
        public ExtractedCellKey[]? TieBreakers;
    }

    private void RunParallelMultiColumnSort(
        long[] candidateRows,
        SortCriterion[] sorts,
        IProgress<ViewTransformProgress>? progress,
        CancellationToken ct)
    {
        int count = candidateRows.Length;
        var records = new RowSortRecord[count];
        int maxSortCol = sorts.Max(s => s.ColumnIndex);
        int extraLevels = sorts.Length - 1;
        long extracted = 0;

        const int BatchSize = 4096;
        int batchCount = (count + BatchSize - 1) / BatchSize;

        // 1. Parallel Key Extraction across all CPU cores
        Parallel.For(
            0,
            batchCount,
            new ParallelOptions
            {
                CancellationToken = ct,
                MaxDegreeOfParallelism = Environment.ProcessorCount
            },
            () => (LineBuf: ArrayPool<char>.Shared.Rent(64 * 1024), UnescBuf: ArrayPool<char>.Shared.Rent(16 * 1024)),
            (bIdx, _, state) =>
            {
                char[] lineBuf = state.LineBuf;
                char[] unescBuf = state.UnescBuf;
                int start = bIdx * BatchSize;
                int end = Math.Min(count, start + BatchSize);
                Span<ByteSlice> singleSlice = stackalloc ByteSlice[1];

                for (int i = start; i < end; i++)
                {
                    long dataRow = candidateRows[i];
                    ExtractedCellKey primary;
                    ExtractedCellKey[]? ties = extraLevels > 0 ? new ExtractedCellKey[extraLevels] : null;

                    int got = _doc.TryGetUnmodifiedPhysicalRowSlices(dataRow, 1, singleSlice, out Encoding enc, out char delim, out char quote);
                    if (got == 1)
                    {
                        ReadOnlySpan<byte> raw = _doc.GetRawSourceSpan(singleSlice[0]);
                        int maxChars = enc.GetMaxCharCount(raw.Length);
                        if (lineBuf.Length < maxChars)
                        {
                            ArrayPool<char>.Shared.Return(lineBuf);
                            lineBuf = ArrayPool<char>.Shared.Rent(Math.Max(maxChars, lineBuf.Length * 2));
                        }
                        int charLen = raw.IsEmpty ? 0 : enc.GetChars(raw, lineBuf);
                        ExtractSortKeysFromSpan(lineBuf.AsSpan(0, charLen), delim, quote, sorts, maxSortCol, ref unescBuf, out primary, ties);
                    }
                    else
                    {
                        string[] cells = _doc.GetDataRowCells(dataRow);
                        primary = ExtractFromArray(cells, sorts[0]);
                        if (ties != null)
                        {
                            for (int t = 0; t < extraLevels; t++)
                            {
                                ties[t] = ExtractFromArray(cells, sorts[t + 1]);
                            }
                        }
                    }

                    records[i] = new RowSortRecord
                    {
                        DataRow = dataRow,
                        Primary = primary,
                        TieBreakers = ties
                    };
                }

                long done = Interlocked.Add(ref extracted, end - start);
                if ((bIdx & 15) == 0)
                {
                    progress?.Report(new ViewTransformProgress("Extracting sort keys...", done, count));
                }

                return (lineBuf, unescBuf);
            },
            state =>
            {
                ArrayPool<char>.Shared.Return(state.LineBuf);
                ArrayPool<char>.Shared.Return(state.UnescBuf);
            });

        // 2. Parallel Merge Sort across all CPU cores
        progress?.Report(new ViewTransformProgress("Sorting rows...", count / 2, count));
        var comparer = new MultiColumnRecordComparer(sorts);
        ParallelMergeSort(records, comparer, ct);

        for (int i = 0; i < count; i++)
        {
            candidateRows[i] = records[i].DataRow;
        }
        progress?.Report(new ViewTransformProgress("Sort complete", count, count));
    }

    private static ExtractedCellKey ExtractFromArray(string[] cells, SortCriterion criterion)
    {
        ReadOnlySpan<char> val = criterion.ColumnIndex < cells.Length
            ? cells[criterion.ColumnIndex].AsSpan()
            : ReadOnlySpan<char>.Empty;
        return ExtractedCellKey.Extract(val, criterion.Mode);
    }

    private static void ExtractSortKeysFromSpan(
        ReadOnlySpan<char> line,
        char delim,
        char quote,
        SortCriterion[] sorts,
        int maxSortCol,
        ref char[] unescapeBuf,
        out ExtractedCellKey primary,
        ExtractedCellKey[]? ties)
    {
        if (!line.IsEmpty && line[^1] == '\n') line = line[..^1];
        if (!line.IsEmpty && line[^1] == '\r') line = line[..^1];

        primary = new ExtractedCellKey(0, string.Empty, 2);
        if (ties != null)
        {
            for (int t = 0; t < ties.Length; t++)
            {
                ties[t] = new ExtractedCellKey(0, string.Empty, 2);
            }
        }

        int pos = 0;
        int col = 0;
        while (pos <= line.Length && col <= maxSortCol)
        {
            ReadOnlySpan<char> field = ReadNextFieldSpan(line, ref pos, delim, quote, ref unescapeBuf);
            if (sorts[0].ColumnIndex == col)
            {
                primary = ExtractedCellKey.Extract(field, sorts[0].Mode);
            }
            if (ties != null)
            {
                for (int t = 0; t < ties.Length; t++)
                {
                    if (sorts[t + 1].ColumnIndex == col)
                    {
                        ties[t] = ExtractedCellKey.Extract(field, sorts[t + 1].Mode);
                    }
                }
            }
            col++;
        }
    }

    private sealed class MultiColumnRecordComparer(SortCriterion[] criteria) : IComparer<RowSortRecord>
    {
        public int Compare(RowSortRecord x, RowSortRecord y)
        {
            int cmp = CompareKeys(in x.Primary, in y.Primary, criteria[0]);
            if (cmp != 0) return cmp;

            if (x.TieBreakers != null && y.TieBreakers != null)
            {
                for (int i = 0; i < x.TieBreakers.Length; i++)
                {
                    cmp = CompareKeys(in x.TieBreakers[i], in y.TieBreakers[i], criteria[i + 1]);
                    if (cmp != 0) return cmp;
                }
            }

            // Deterministic stable tie-breaker preserving original relative document row order
            return x.DataRow.CompareTo(y.DataRow);
        }

        private static int CompareKeys(in ExtractedCellKey a, in ExtractedCellKey b, SortCriterion crit)
        {
            // Empty cells always sink to the bottom regardless of Ascending vs Descending!
            if (a.Kind == 2 && b.Kind == 2) return 0;
            if (a.Kind == 2) return 1;
            if (b.Kind == 2) return -1;

            int rawCmp;
            if (a.Kind == 0 && b.Kind == 0)
            {
                rawCmp = a.NumValue.CompareTo(b.NumValue);
            }
            else if (crit.Mode == SortValueMode.Numeric && (a.Kind == 0) != (b.Kind == 0))
            {
                // In explicit Numeric mode, valid numbers precede non-numeric text
                rawCmp = a.Kind == 0 ? -1 : 1;
            }
            else
            {
                StringComparison strComp = crit.Mode == SortValueMode.TextCaseSensitive
                    ? StringComparison.Ordinal
                    : StringComparison.OrdinalIgnoreCase;
                rawCmp = string.Compare(a.TextValue, b.TextValue, strComp);
            }

            return crit.Direction == SortDirection.Descending ? -rawCmp : rawCmp;
        }
    }

    private static void ParallelMergeSort(RowSortRecord[] array, IComparer<RowSortRecord> comparer, CancellationToken ct)
    {
        if (array.Length < 32_768 || Environment.ProcessorCount <= 1)
        {
            Array.Sort(array, comparer);
            return;
        }

        var aux = new RowSortRecord[array.Length];
        int maxDepth = (int)Math.Log2(Environment.ProcessorCount) + 1;
        SortRangeParallel(array, aux, 0, array.Length, comparer, maxDepth, ct);
    }

    private static void SortRangeParallel(
        RowSortRecord[] arr,
        RowSortRecord[] aux,
        int left,
        int rightExclusive,
        IComparer<RowSortRecord> comparer,
        int depthRemaining,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        int len = rightExclusive - left;
        if (len <= 16_384 || depthRemaining <= 0)
        {
            Array.Sort(arr, left, len, comparer);
            return;
        }

        int mid = left + (len >> 1);
        Parallel.Invoke(
            () => SortRangeParallel(arr, aux, left, mid, comparer, depthRemaining - 1, ct),
            () => SortRangeParallel(arr, aux, mid, rightExclusive, comparer, depthRemaining - 1, ct));

        // Merge [left..mid) and [mid..rightExclusive) using aux
        Array.Copy(arr, left, aux, left, len);
        int i = left;
        int j = mid;
        int k = left;

        while (i < mid && j < rightExclusive)
        {
            if (comparer.Compare(aux[i], aux[j]) <= 0)
                arr[k++] = aux[i++];
            else
                arr[k++] = aux[j++];
        }
        while (i < mid) arr[k++] = aux[i++];
        while (j < rightExclusive) arr[k++] = aux[j++];
    }

    internal static bool TryParseNumericOrIsoDate(ReadOnlySpan<char> span, out double value)
    {
        value = 0;
        if (span.IsEmpty) return false;

        // Strip leading currency symbols ($ € £ ¥)
        if (span[0] is '$' or '€' or '£' or '¥')
        {
            span = span[1..].TrimStart();
            if (span.IsEmpty) return false;
        }

        if (double.TryParse(span, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out value))
        {
            return !double.IsNaN(value);
        }

        // Fast ISO-8601 date check (e.g. 2026-12-23 or 2026-12-23T07:21:10Z) -> sort chronologically by Ticks!
        if (span.Length >= 10 && span[4] == '-' && span[7] == '-' && char.IsAsciiDigit(span[0]))
        {
            if (DateTimeOffset.TryParse(span, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset dto))
            {
                value = dto.UtcTicks;
                return true;
            }
        }

        return false;
    }

    // ===================== COMPILED FILTER EXPRESSION PARSER =====================

    private sealed class CompiledColumnFilter
    {
        public int ColumnIndex { get; }
        private readonly Func<ReadOnlySpan<char>, bool> _predicate;
        private readonly Regex? _regex;
        private readonly string? _needle;
        private readonly double _cmpNumber;
        private readonly FilterOp _op;

        private enum FilterOp
        {
            Contains,
            NotContains,
            EqualsText,
            NotEqualsText,
            IsEmpty,
            IsNotEmpty,
            Regex,
            Greater,
            GreaterOrEqual,
            Less,
            LessOrEqual,
            NumericEqual,
            NumericNotEqual
        }

        private CompiledColumnFilter(
            int col,
            FilterOp op,
            string? needle = null,
            double cmpNumber = 0,
            Regex? regex = null)
        {
            ColumnIndex = col;
            _op = op;
            _needle = needle;
            _cmpNumber = cmpNumber;
            _regex = regex;
            _predicate = _ => true;
        }

        public bool Matches(ReadOnlySpan<char> cell)
        {
            switch (_op)
            {
                case FilterOp.IsEmpty:
                    return cell.IsWhiteSpace();
                case FilterOp.IsNotEmpty:
                    return !cell.IsWhiteSpace();
                case FilterOp.Contains:
                    return cell.IndexOf(_needle.AsSpan(), StringComparison.OrdinalIgnoreCase) >= 0;
                case FilterOp.NotContains:
                    return cell.IndexOf(_needle.AsSpan(), StringComparison.OrdinalIgnoreCase) < 0;
                case FilterOp.EqualsText:
                    return cell.Trim().Equals(_needle.AsSpan(), StringComparison.OrdinalIgnoreCase);
                case FilterOp.NotEqualsText:
                    return !cell.Trim().Equals(_needle.AsSpan(), StringComparison.OrdinalIgnoreCase);
                case FilterOp.Regex:
                    return _regex!.IsMatch(cell);
                case FilterOp.Greater:
                    return TryParseNumericOrIsoDate(cell.Trim(), out double g) && g > _cmpNumber;
                case FilterOp.GreaterOrEqual:
                    return TryParseNumericOrIsoDate(cell.Trim(), out double ge) && ge >= _cmpNumber;
                case FilterOp.Less:
                    return TryParseNumericOrIsoDate(cell.Trim(), out double l) && l < _cmpNumber;
                case FilterOp.LessOrEqual:
                    return TryParseNumericOrIsoDate(cell.Trim(), out double le) && le <= _cmpNumber;
                case FilterOp.NumericEqual:
                    return TryParseNumericOrIsoDate(cell.Trim(), out double eq) && Math.Abs(eq - _cmpNumber) < 1e-9;
                case FilterOp.NumericNotEqual:
                    return TryParseNumericOrIsoDate(cell.Trim(), out double ne) && Math.Abs(ne - _cmpNumber) >= 1e-9;
                default:
                    return true;
            }
        }

        public static CompiledColumnFilter Compile(int col, string rawExpr)
        {
            string expr = rawExpr.Trim();

            if (expr.Equals("(empty)", StringComparison.OrdinalIgnoreCase) || expr is "=\"\"" or "''")
            {
                return new CompiledColumnFilter(col, FilterOp.IsEmpty);
            }
            if (expr.Equals("(not empty)", StringComparison.OrdinalIgnoreCase) || expr is "!=\"\"" or "!''" or "*")
            {
                return new CompiledColumnFilter(col, FilterOp.IsNotEmpty);
            }

            // /regex/ or /regex/i
            if (expr.Length >= 2 && expr[0] == '/')
            {
                bool caseSensitive = false;
                string pattern;
                if (expr.EndsWith("/i", StringComparison.OrdinalIgnoreCase) && expr.Length > 3)
                {
                    pattern = expr[1..^2];
                }
                else if (expr.EndsWith("/c", StringComparison.OrdinalIgnoreCase) && expr.Length > 3)
                {
                    pattern = expr[1..^2];
                    caseSensitive = true;
                }
                else if (expr[^1] == '/')
                {
                    pattern = expr[1..^1];
                }
                else
                {
                    pattern = expr[1..];
                }

                RegexOptions ro = RegexOptions.Compiled | RegexOptions.CultureInvariant;
                if (!caseSensitive) ro |= RegexOptions.IgnoreCase;
                try
                {
                    return new CompiledColumnFilter(col, FilterOp.Regex, regex: new Regex(pattern, ro | RegexOptions.NonBacktracking));
                }
                catch
                {
                    try
                    {
                        return new CompiledColumnFilter(col, FilterOp.Regex, regex: new Regex(pattern, ro, TimeSpan.FromSeconds(2)));
                    }
                    catch
                    {
                        return new CompiledColumnFilter(col, FilterOp.Contains, needle: expr);
                    }
                }
            }

            // Numeric & comparison operators: >=, <=, !=, ==, >, <, =, !
            if (expr.StartsWith(">=", StringComparison.Ordinal) &&
                TryParseNumericOrIsoDate(expr[2..].Trim(), out double geVal))
            {
                return new CompiledColumnFilter(col, FilterOp.GreaterOrEqual, cmpNumber: geVal);
            }
            if (expr.StartsWith("<=", StringComparison.Ordinal) &&
                TryParseNumericOrIsoDate(expr[2..].Trim(), out double leVal))
            {
                return new CompiledColumnFilter(col, FilterOp.LessOrEqual, cmpNumber: leVal);
            }
            if (expr.StartsWith("!=", StringComparison.Ordinal))
            {
                string rhs = expr[2..].Trim();
                if (TryParseNumericOrIsoDate(rhs, out double neVal))
                    return new CompiledColumnFilter(col, FilterOp.NumericNotEqual, cmpNumber: neVal);
                return new CompiledColumnFilter(col, FilterOp.NotEqualsText, needle: rhs);
            }
            if (expr.StartsWith("==", StringComparison.Ordinal))
            {
                string rhs = expr[2..].Trim();
                return new CompiledColumnFilter(col, FilterOp.EqualsText, needle: rhs);
            }
            if (expr.StartsWith('>') && TryParseNumericOrIsoDate(expr[1..].Trim(), out double gVal))
            {
                return new CompiledColumnFilter(col, FilterOp.Greater, cmpNumber: gVal);
            }
            if (expr.StartsWith('<') && TryParseNumericOrIsoDate(expr[1..].Trim(), out double lVal))
            {
                return new CompiledColumnFilter(col, FilterOp.Less, cmpNumber: lVal);
            }
            if (expr.StartsWith('='))
            {
                string rhs = expr[1..].Trim();
                if (TryParseNumericOrIsoDate(rhs, out double eqVal))
                    return new CompiledColumnFilter(col, FilterOp.NumericEqual, cmpNumber: eqVal);
                return new CompiledColumnFilter(col, FilterOp.EqualsText, needle: rhs);
            }
            if (expr.StartsWith('!') && expr.Length > 1)
            {
                return new CompiledColumnFilter(col, FilterOp.NotContains, needle: expr[1..].Trim());
            }

            return new CompiledColumnFilter(col, FilterOp.Contains, needle: expr);
        }
    }
}
