using System.Buffers;

namespace VelocityCsv.Core;

public readonly record struct IndexingProgress(long BytesProcessed, long TotalBytes, long RowsDiscovered, bool IsComplete);

public readonly record struct ByteSlice(long Offset, int Length);

/// <summary>
/// Memory-compact sparse row offset index using SIMD SearchValues scanning.
/// Stores 1 64-bit checkpoint every 256 rows (~3.1 MB RAM per 100,000,000 rows)
/// with a 16-block LRU cache for O(1) viewport access.
/// </summary>
public sealed class SparseRowIndex
{
    public const int StrideShift = 8;
    public const int Stride = 1 << StrideShift; // 256 rows per checkpoint
    private const int ScanChunkBytes = 16 * 1024 * 1024; // 16 MB SIMD window
    private const int MaxRowSliceBytes = 32 * 1024 * 1024; // Cap single row slice at 32 MB
    private const long MaxQuotedSpanBytes = 4 * 1024 * 1024; // Unclosed quote recovery safety cap

    private static readonly SearchValues<byte> NewlineOrQuoteValues = SearchValues.Create("\n\""u8);

    private readonly MappedFileSource _source;
    private readonly CsvDialect _dialect;
    private readonly object _sync = new();

    private long[] _checkpoints = new long[1024];
    private bool[] _checkpointAtFieldStart = new bool[1024];
    private int _checkpointCount;
    private long _rowCount;
    private long _indexedBytes;
    private bool _isComplete;

    // 16-entry LRU block cache mapping blockIndex -> start offsets of up to 257 rows (256 rows + end boundary)
    private sealed class CachedBlock
    {
        public long BlockIndex = -1;
        public long LastUsedTick;
        public int Count;
        public readonly long[] Offsets = new long[Stride + 1];
    }

    private readonly CachedBlock[] _blockCache;
    private long _accessTick;

    public SparseRowIndex(MappedFileSource source, CsvDialect dialect)
    {
        _source = source;
        _dialect = dialect;
        _blockCache = new CachedBlock[16];
        for (int i = 0; i < _blockCache.Length; i++)
        {
            _blockCache[i] = new CachedBlock();
        }
    }

    public long RowCount
    {
        get { lock (_sync) return _rowCount; }
    }

    public long IndexedBytes
    {
        get { lock (_sync) return _indexedBytes; }
    }

    public bool IsComplete
    {
        get { lock (_sync) return _isComplete; }
    }

    /// <summary>
    /// Synchronously indexes up to initialMaxBytes (e.g. 8 MB) for instant startup (<5 ms),
    /// returning true if the entire file was indexed, or false if remaining bytes need background indexing.
    /// </summary>
    private bool IsDialectUtf16 => _dialect.Encoding.CodePage is 1200 or 1201;
    private bool IsDialectUtf16Be => _dialect.Encoding.CodePage == 1201;

    private int EffectiveBomLength
    {
        get
        {
            if (_source.ByteLength >= 3 && _dialect.Encoding.CodePage == 65001)
            {
                var h3 = _source.GetSpan(0, 3);
                if (h3[0] == 0xEF && h3[1] == 0xBB && h3[2] == 0xBF) return 3;
            }
            if (_source.ByteLength >= 2)
            {
                var h2 = _source.GetSpan(0, 2);
                if (_dialect.Encoding.CodePage == 1200 && h2[0] == 0xFF && h2[1] == 0xFE) return 2;
                if (_dialect.Encoding.CodePage == 1201 && h2[0] == 0xFE && h2[1] == 0xFF) return 2;
            }
            return 0;
        }
    }

    public bool IndexInitial(
        long initialMaxBytes = 8 * 1024 * 1024,
        Action<long>? onRowsBatchAdded = null)
    {
        int bomLen = EffectiveBomLength;
        if (_source.ByteLength <= bomLen)
        {
            lock (_sync)
            {
                _rowCount = 0;
                _indexedBytes = _source.ByteLength;
                _isComplete = true;
            }
            return true;
        }

        if (IsDialectUtf16)
        {
            IndexAllUtf16(bomLen, onRowsBatchAdded, progress: null, CancellationToken.None);
            return true;
        }

        long startOffset = bomLen;
        lock (_sync)
        {
            _checkpoints[0] = startOffset;
            _checkpointAtFieldStart[0] = true;
            _checkpointCount = 1;
            _rowCount = 0;
            _indexedBytes = startOffset;
            _isComplete = false;
        }

        long limit = Math.Min(_source.ByteLength, startOffset + initialMaxBytes);
        var state = new ScanState(startOffset);
        ScanUtf8Segment(ref state, limit, onRowsBatchAdded, progress: null, CancellationToken.None);

        if (state.Position >= _source.ByteLength)
        {
            FinalizeScan(ref state, onRowsBatchAdded);
            return true;
        }

        // Save resume state for ContinueIndexingAsync
        _resumeState = state;
        return false;
    }

    private ScanState _resumeState;

    public Task ContinueIndexingAsync(
        Action<long>? onRowsBatchAdded = null,
        IProgress<IndexingProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (IsComplete)
        {
            progress?.Report(new IndexingProgress(_source.ByteLength, _source.ByteLength, RowCount, true));
            return Task.CompletedTask;
        }

        return Task.Run(() =>
        {
            var state = _resumeState;
            ScanUtf8Segment(ref state, _source.ByteLength, onRowsBatchAdded, progress, ct);
            if (!ct.IsCancellationRequested)
            {
                FinalizeScan(ref state, onRowsBatchAdded);
                progress?.Report(new IndexingProgress(_source.ByteLength, _source.ByteLength, RowCount, true));
            }
        }, ct);
    }

    private struct ScanState(long startPos)
    {
        public long Position = startPos;
        public long CurrentRowStart = startPos;
        public long QuoteOpenedAt = -1;
        public bool InQuotes = false;
        public int SkipNextBytes = 0;
        public long DiscoveredRows = 0;
    }

    private void ScanUtf8Segment(
        ref ScanState state,
        long targetEndOffset,
        Action<long>? onRowsBatchAdded,
        IProgress<IndexingProgress>? progress,
        CancellationToken ct)
    {
        byte delim = _dialect.Delimiter <= 127 ? (byte)_dialect.Delimiter : (byte)',';
        byte quote = _dialect.Quote <= 127 ? (byte)_dialect.Quote : (byte)'"';
        bool standardQuote = quote == (byte)'"';

        long fileLen = _source.ByteLength;
        long lastReportedRows = state.DiscoveredRows;

        while (state.Position < targetEndOffset)
        {
            ct.ThrowIfCancellationRequested();

            int chunkLen = (int)Math.Min(ScanChunkBytes, targetEndOffset - state.Position);
            ReadOnlySpan<byte> chunk = _source.GetSpan(state.Position, chunkLen);

            int idx = state.SkipNextBytes;
            state.SkipNextBytes = 0;
            while (idx < chunk.Length)
            {
                if (!state.InQuotes && standardQuote)
                {
                    // Fast SIMD jump to next '\n' or '"'
                    int rel = chunk[idx..].IndexOfAny(NewlineOrQuoteValues);
                    if (rel < 0)
                    {
                        idx = chunk.Length;
                        break;
                    }

                    idx += rel;
                    byte b = chunk[idx];
                    long absPos = state.Position + idx;

                    if (b == (byte)'\n')
                    {
                        long nextRowStart = absPos + 1;
                        RecordRowCompleted(ref state, nextRowStart);
                        idx++;
                    }
                    else // b == '"'
                    {
                        // Check if this quote is at the start of a field (start of row or preceded by delimiter)
                        bool opensQuote = absPos == state.CurrentRowStart
                            || (absPos > state.CurrentRowStart && _source.GetByte(absPos - 1) == delim);

                        if (opensQuote)
                        {
                            state.InQuotes = true;
                            state.QuoteOpenedAt = absPos;
                        }
                        idx++;
                    }
                }
                else if (state.InQuotes)
                {
                    // Unclosed quote safety recovery for dirty multi-GB files
                    if (state.Position + idx - state.QuoteOpenedAt > MaxQuotedSpanBytes)
                    {
                        state.InQuotes = false;
                        continue;
                    }

                    int rel = chunk[idx..].IndexOf(quote);
                    if (rel < 0)
                    {
                        idx = chunk.Length;
                        break;
                    }

                    idx += rel;
                    long absPos = state.Position + idx;

                    // Check for doubled quote ""
                    bool isEscaped = (absPos + 1 < fileLen) && _source.GetByte(absPos + 1) == quote;
                    if (isEscaped)
                    {
                        idx += 2;
                        if (idx > chunk.Length)
                        {
                            state.SkipNextBytes = idx - chunk.Length;
                            idx = chunk.Length;
                        }
                    }
                    else
                    {
                        state.InQuotes = false;
                        idx++;
                    }
                }
                else
                {
                    // Non-standard quote character fallback
                    byte b = chunk[idx];
                    long absPos = state.Position + idx;
                    if (b == (byte)'\n')
                    {
                        RecordRowCompleted(ref state, absPos + 1);
                    }
                    else if (b == quote)
                    {
                        bool opensQuote = absPos == state.CurrentRowStart
                            || (absPos > state.CurrentRowStart && _source.GetByte(absPos - 1) == delim);
                        if (opensQuote)
                        {
                            state.InQuotes = true;
                            state.QuoteOpenedAt = absPos;
                        }
                    }
                    idx++;
                }
            }

            state.Position += chunkLen;

            lock (_sync)
            {
                _indexedBytes = state.Position;
            }

            if (state.DiscoveredRows - lastReportedRows >= 50_000)
            {
                lastReportedRows = state.DiscoveredRows;
                onRowsBatchAdded?.Invoke(state.DiscoveredRows);
                progress?.Report(new IndexingProgress(state.Position, fileLen, state.DiscoveredRows, false));
            }
        }

        if (state.DiscoveredRows != lastReportedRows)
        {
            onRowsBatchAdded?.Invoke(state.DiscoveredRows);
            progress?.Report(new IndexingProgress(state.Position, fileLen, state.DiscoveredRows, false));
        }
    }

    private void RecordRowCompleted(ref ScanState state, long nextRowStart)
    {
        state.DiscoveredRows++;
        state.CurrentRowStart = nextRowStart;

        lock (_sync)
        {
            _rowCount = state.DiscoveredRows;

            // If nextRowStart is before EOF and lands on a Stride multiple, store checkpoint
            if ((state.DiscoveredRows & (Stride - 1)) == 0 && nextRowStart < _source.ByteLength)
            {
                int cpIdx = (int)(state.DiscoveredRows >> StrideShift);
                EnsureCheckpointCapacity(cpIdx + 1);
                _checkpoints[cpIdx] = nextRowStart;
                _checkpointAtFieldStart[cpIdx] = true;
                if (cpIdx + 1 > _checkpointCount)
                {
                    _checkpointCount = cpIdx + 1;
                }
            }
        }
    }

    private void FinalizeScan(ref ScanState state, Action<long>? onRowsBatchAdded)
    {
        // If there are trailing bytes after the last '\n', count the final unterminated row
        if (state.CurrentRowStart < _source.ByteLength)
        {
            state.DiscoveredRows++;
        }

        lock (_sync)
        {
            _rowCount = state.DiscoveredRows;
            _indexedBytes = _source.ByteLength;
            _isComplete = true;
        }

        onRowsBatchAdded?.Invoke(state.DiscoveredRows);
    }

    private void IndexAllUtf16(
        int bomLength,
        Action<long>? onRowsBatchAdded,
        IProgress<IndexingProgress>? progress,
        CancellationToken ct)
    {
        bool bigEndian = IsDialectUtf16Be;
        long pos = bomLength;
        long fileLen = _source.ByteLength;
        char quote = _dialect.Quote;
        char delim = _dialect.Delimiter;

        lock (_sync)
        {
            _checkpoints[0] = pos;
            _checkpointCount = 1;
        }

        bool inQuotes = false;
        long rowStart = pos;
        long rows = 0;

        const int ChunkBytes = 4 * 1024 * 1024;
        while (pos + 1 < fileLen)
        {
            ct.ThrowIfCancellationRequested();
            int len = (int)Math.Min(ChunkBytes, fileLen - pos);
            len &= ~1; // keep 2-byte alignment
            if (len <= 0) break;

            ReadOnlySpan<byte> chunk = _source.GetSpan(pos, len);
            for (int i = 0; i + 1 < chunk.Length; i += 2)
            {
                char ch = bigEndian
                    ? (char)((chunk[i] << 8) | chunk[i + 1])
                    : (char)(chunk[i] | (chunk[i + 1] << 8));

                long absPos = pos + i;
                if (!inQuotes)
                {
                    if (ch == '\n')
                    {
                        long nextStart = absPos + 2;
                        rows++;
                        rowStart = nextStart;
                        lock (_sync)
                        {
                            _rowCount = rows;
                            if ((rows & (Stride - 1)) == 0 && nextStart < fileLen)
                            {
                                int cpIdx = (int)(rows >> StrideShift);
                                EnsureCheckpointCapacity(cpIdx + 1);
                                _checkpoints[cpIdx] = nextStart;
                                _checkpointCount = Math.Max(_checkpointCount, cpIdx + 1);
                            }
                        }
                    }
                    else if (ch == quote)
                    {
                        bool opensQuote = absPos == rowStart;
                        if (!opensQuote && absPos >= rowStart + 2)
                        {
                            byte b0 = _source.GetByte(absPos - 2);
                            byte b1 = _source.GetByte(absPos - 1);
                            char prev = bigEndian ? (char)((b0 << 8) | b1) : (char)(b0 | (b1 << 8));
                            opensQuote = prev == delim;
                        }
                        if (opensQuote)
                        {
                            inQuotes = true;
                        }
                    }
                }
                else if (ch == quote)
                {
                    bool escaped = false;
                    if (absPos + 3 < fileLen)
                    {
                        byte b0 = _source.GetByte(absPos + 2);
                        byte b1 = _source.GetByte(absPos + 3);
                        char next = bigEndian ? (char)((b0 << 8) | b1) : (char)(b0 | (b1 << 8));
                        if (next == quote)
                        {
                            escaped = true;
                            i += 2;
                        }
                    }
                    if (!escaped)
                    {
                        inQuotes = false;
                    }
                }
            }

            pos += len;
            progress?.Report(new IndexingProgress(pos, fileLen, rows, false));
        }

        if (rowStart < fileLen)
        {
            rows++;
        }

        lock (_sync)
        {
            _rowCount = rows;
            _indexedBytes = fileLen;
            _isComplete = true;
        }

        onRowsBatchAdded?.Invoke(rows);
        progress?.Report(new IndexingProgress(fileLen, fileLen, rows, true));
    }

    /// <summary>
    /// Resolves the exact (Offset, Length) byte slice for any physical row in O(1) amortized time.
    /// </summary>
    public ByteSlice GetRowSlice(long physicalRow)
    {
        long blockIndex = physicalRow >> StrideShift;
        int offsetInBlock = (int)(physicalRow & (Stride - 1));

        long checkpointOffset;
        long totalRowsSnapshot;

        lock (_sync)
        {
            if (physicalRow < 0 || physicalRow >= _rowCount)
            {
                throw new ArgumentOutOfRangeException(nameof(physicalRow),
                    $"Row {physicalRow} is outside indexed range [0..{_rowCount}).");
            }

            // Check LRU block cache first
            long tick = ++_accessTick;
            for (int i = 0; i < _blockCache.Length; i++)
            {
                var entry = _blockCache[i];
                if (entry.BlockIndex == blockIndex && offsetInBlock < entry.Count)
                {
                    entry.LastUsedTick = tick;
                    long s = entry.Offsets[offsetInBlock];
                    long e = entry.Offsets[offsetInBlock + 1];
                    return new ByteSlice(s, (int)Math.Min(MaxRowSliceBytes, e - s));
                }
            }

            checkpointOffset = _checkpoints[blockIndex];
            totalRowsSnapshot = _rowCount;
        }

        // Decode up to Stride rows starting from checkpointOffset
        int rowsToDecode = (int)Math.Min(Stride, totalRowsSnapshot - (blockIndex << StrideShift));
        Span<long> decodedOffsets = stackalloc long[Stride + 1];
        int decodedCount = DecodeBlockOffsets(checkpointOffset, rowsToDecode, decodedOffsets);

        lock (_sync)
        {
            // Store in LRU slot (only cache full blocks or when indexing is complete so partial blocks don't go stale)
            if (decodedCount == Stride || _isComplete)
            {
                CachedBlock victim = _blockCache[0];
                for (int i = 1; i < _blockCache.Length; i++)
                {
                    if (_blockCache[i].LastUsedTick < victim.LastUsedTick)
                    {
                        victim = _blockCache[i];
                    }
                }

                victim.BlockIndex = blockIndex;
                victim.LastUsedTick = ++_accessTick;
                victim.Count = decodedCount;
                decodedOffsets[..(decodedCount + 1)].CopyTo(victim.Offsets);
            }
        }

        int clampedIdx = Math.Min(offsetInBlock, decodedCount - 1);
        long start = decodedOffsets[clampedIdx];
        long end = decodedOffsets[clampedIdx + 1];
        return new ByteSlice(start, (int)Math.Min(MaxRowSliceBytes, end - start));
    }

    private int DecodeBlockOffsets(long startOffset, int targetRows, Span<long> offsets)
    {
        offsets[0] = startOffset;
        if (targetRows <= 0)
        {
            return 0;
        }

        long fileLen = _source.ByteLength;
        if (IsDialectUtf16)
        {
            return DecodeBlockOffsetsUtf16(startOffset, targetRows, offsets);
        }

        byte delim = _dialect.Delimiter <= 127 ? (byte)_dialect.Delimiter : (byte)',';
        byte quote = _dialect.Quote <= 127 ? (byte)_dialect.Quote : (byte)'"';
        bool standardQuote = quote == (byte)'"';

        long pos = startOffset;
        long currentRowStart = startOffset;
        long quoteOpenedAt = -1;
        bool inQuotes = false;
        int skipNextBytes = 0;
        int found = 0;

        while (pos < fileLen && found < targetRows)
        {
            int windowLen = (int)Math.Min(256 * 1024, fileLen - pos);
            ReadOnlySpan<byte> window = _source.GetSpan(pos, windowLen);
            int idx = skipNextBytes;
            skipNextBytes = 0;

            while (idx < window.Length && found < targetRows)
            {
                if (!inQuotes && standardQuote)
                {
                    int rel = window[idx..].IndexOfAny(NewlineOrQuoteValues);
                    if (rel < 0)
                    {
                        idx = window.Length;
                        break;
                    }
                    idx += rel;
                    long absPos = pos + idx;
                    if (window[idx] == (byte)'\n')
                    {
                        currentRowStart = absPos + 1;
                        offsets[++found] = currentRowStart;
                        idx++;
                    }
                    else
                    {
                        bool opensQuote = absPos == currentRowStart
                            || (absPos > currentRowStart && _source.GetByte(absPos - 1) == delim);
                        if (opensQuote)
                        {
                            inQuotes = true;
                            quoteOpenedAt = absPos;
                        }
                        idx++;
                    }
                }
                else if (inQuotes)
                {
                    if (pos + idx - quoteOpenedAt > MaxQuotedSpanBytes)
                    {
                        inQuotes = false;
                        continue;
                    }

                    int rel = window[idx..].IndexOf(quote);
                    if (rel < 0)
                    {
                        idx = window.Length;
                        break;
                    }
                    idx += rel;
                    long absPos = pos + idx;
                    if (absPos + 1 < fileLen && _source.GetByte(absPos + 1) == quote)
                    {
                        idx += 2;
                        if (idx > window.Length)
                        {
                            skipNextBytes = idx - window.Length;
                            idx = window.Length;
                        }
                    }
                    else
                    {
                        inQuotes = false;
                        idx++;
                    }
                }
                else
                {
                    long absPos = pos + idx;
                    byte b = window[idx];
                    if (b == (byte)'\n')
                    {
                        currentRowStart = absPos + 1;
                        offsets[++found] = currentRowStart;
                    }
                    else if (b == quote)
                    {
                        bool opensQuote = absPos == currentRowStart
                            || (absPos > currentRowStart && _source.GetByte(absPos - 1) == delim);
                        if (opensQuote)
                        {
                            inQuotes = true;
                            quoteOpenedAt = absPos;
                        }
                    }
                    idx++;
                }
            }

            pos += windowLen;
        }

        if (found < targetRows && currentRowStart < fileLen)
        {
            offsets[++found] = fileLen;
        }

        return found;
    }

    private int DecodeBlockOffsetsUtf16(long startOffset, int targetRows, Span<long> offsets)
    {
        bool bigEndian = IsDialectUtf16Be;
        long fileLen = _source.ByteLength;
        char quote = _dialect.Quote;
        char delim = _dialect.Delimiter;

        long pos = startOffset;
        long rowStart = startOffset;
        bool inQuotes = false;
        int found = 0;

        while (pos + 1 < fileLen && found < targetRows)
        {
            int len = (int)Math.Min(128 * 1024, fileLen - pos) & ~1;
            if (len <= 0) break;

            ReadOnlySpan<byte> chunk = _source.GetSpan(pos, len);
            for (int i = 0; i + 1 < chunk.Length && found < targetRows; i += 2)
            {
                char ch = bigEndian
                    ? (char)((chunk[i] << 8) | chunk[i + 1])
                    : (char)(chunk[i] | (chunk[i + 1] << 8));

                long absPos = pos + i;
                if (!inQuotes)
                {
                    if (ch == '\n')
                    {
                        rowStart = absPos + 2;
                        offsets[++found] = rowStart;
                    }
                    else if (ch == quote)
                    {
                        bool opensQuote = absPos == rowStart;
                        if (!opensQuote && absPos >= rowStart + 2)
                        {
                            byte b0 = _source.GetByte(absPos - 2);
                            byte b1 = _source.GetByte(absPos - 1);
                            char prev = bigEndian ? (char)((b0 << 8) | b1) : (char)(b0 | (b1 << 8));
                            opensQuote = prev == delim;
                        }
                        if (opensQuote) inQuotes = true;
                    }
                }
                else if (ch == quote)
                {
                    bool escaped = false;
                    if (absPos + 3 < fileLen)
                    {
                        byte b0 = _source.GetByte(absPos + 2);
                        byte b1 = _source.GetByte(absPos + 3);
                        char next = bigEndian ? (char)((b0 << 8) | b1) : (char)(b0 | (b1 << 8));
                        if (next == quote)
                        {
                            escaped = true;
                            i += 2;
                        }
                    }
                    if (!escaped) inQuotes = false;
                }
            }
            pos += len;
        }

        if (found < targetRows && rowStart < fileLen)
        {
            offsets[++found] = fileLen;
        }

        return found;
    }

    private void EnsureCheckpointCapacity(int needed)
    {
        if (needed <= _checkpoints.Length)
        {
            return;
        }

        int newCap = Math.Max(needed, _checkpoints.Length * 2);
        Array.Resize(ref _checkpoints, newCap);
        Array.Resize(ref _checkpointAtFieldStart, newCap);
    }
}
