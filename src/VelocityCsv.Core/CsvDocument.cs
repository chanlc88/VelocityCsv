using System.Text;

namespace VelocityCsv.Core;

public readonly record struct SaveProgress(long RowsWritten, long TotalRows);

public readonly record struct CellCoordinate(long DataRow, int Column);

public readonly record struct ColumnDescriptor(int ColumnId, int? SourcePhysicalColumn, string FallbackName);

public sealed record UndoHistoryItem(int StepsCount, string Description, DateTime Timestamp);

internal readonly record struct RowIdentity(bool IsPhysical, long Id);

internal sealed class RowPiece
{
    public bool IsPhysical { get; init; }
    public long PhysicalStart { get; init; }
    public long Count { get; set; }
    public bool IsTrailingPhysicalTail { get; set; }
    public List<long>? InsertedRowIds { get; init; }

    public static RowPiece CreatePhysical(long start, long count, bool isTail = false) => new()
    {
        IsPhysical = true,
        PhysicalStart = start,
        Count = count,
        IsTrailingPhysicalTail = isTail
    };

    public static RowPiece CreateInserted(List<long> rowIds) => new()
    {
        IsPhysical = false,
        Count = rowIds.Count,
        InsertedRowIds = rowIds
    };

    public RowPiece Clone() => IsPhysical
        ? CreatePhysical(PhysicalStart, Count, IsTrailingPhysicalTail)
        : CreateInserted(new List<long>(InsertedRowIds!));
}

/// <summary>
/// Represents an open CSV document backed by a 64-bit memory-mapped file, sparse row index,
/// row piece-table (for O(log N) inserts/deletes on 100M+ rows), sparse cell edit overlay,
/// multi-level Undo/Redo, and fast block-copy streaming save.
/// </summary>
public sealed class CsvDocument : IDisposable
{
    private readonly object _lock = new();
    private MappedFileSource _source;
    private SparseRowIndex _index;
    private CsvDialect _dialect;
    private CsvDialect _originalFileDialect;
    private Encoding _targetSaveEncoding;
    private bool _targetSaveEmitBom;

    private List<RowPiece> _pieces = [];
    private long[] _piecePrefixSums = []; // cumulative start docRow of each piece
    private long _totalDocRows;

    private List<ColumnDescriptor> _columns = [];
    private int _nextColumnId;
    private int _physicalColumnWatermark;
    private long _nextInsertedRowId = 1;

    private readonly Dictionary<long, Dictionary<int, string>> _physicalCellOverrides = [];
    private readonly Dictionary<long, Dictionary<int, string>> _insertedRowCells = [];

    // 128-slot parsed physical row cache for fast viewport rendering & column scans
    private readonly record struct CachedParsedRow(long PhysicalRow, string[] Fields);
    private readonly CachedParsedRow[] _parsedRowCache = new CachedParsedRow[128];

    private readonly Stack<IEditAction> _undoStack = new();
    private readonly Stack<IEditAction> _redoStack = new();
    private bool _hasUnsavedSwapBacking;
    private int _savedUndoDepth;
    private bool _disposed;

    public string? FilePath { get; private set; }
    public long OriginalFileSizeBytes => _source.ByteLength;
    public bool IsIndexingComplete => _index.IsComplete;
    public long IndexedBytes => _index.IndexedBytes;

    public CsvDialect Dialect
    {
        get { lock (_lock) return _dialect; }
    }

    public bool HasHeaderRow
    {
        get { lock (_lock) return _dialect.HasHeaderRow; }
        set
        {
            lock (_lock)
            {
                _dialect = _dialect with { HasHeaderRow = value };
            }
        }
    }

    public long TotalDocumentRows
    {
        get { lock (_lock) return _totalDocRows; }
    }

    public long DataRowCount
    {
        get
        {
            lock (_lock)
            {
                return _dialect.HasHeaderRow ? Math.Max(0, _totalDocRows - 1) : _totalDocRows;
            }
        }
    }

    public int ColumnCount
    {
        get { lock (_lock) return _columns.Count; }
    }

    public bool IsDirty
    {
        get
        {
            lock (_lock)
            {
                bool encodingPendingConversion =
                    _targetSaveEncoding.CodePage != _dialect.Encoding.CodePage ||
                    _targetSaveEmitBom != _dialect.EmitBom;
                return _hasUnsavedSwapBacking || encodingPendingConversion || _undoStack.Count != _savedUndoDepth;
            }
        }
    }

    public CsvEncodingOption CurrentSourceEncodingOption
    {
        get { lock (_lock) return CsvEncodingService.GetOptionForDialect(_dialect); }
    }

    public CsvEncodingOption TargetSaveEncodingOption
    {
        get
        {
            lock (_lock)
            {
                var saveDialect = _dialect with { Encoding = _targetSaveEncoding, EmitBom = _targetSaveEmitBom };
                return CsvEncodingService.GetOptionForDialect(saveDialect);
            }
        }
    }

    public bool HasPendingEncodingConversion
    {
        get
        {
            lock (_lock)
            {
                return _targetSaveEncoding.CodePage != _dialect.Encoding.CodePage ||
                       _targetSaveEmitBom != _dialect.EmitBom;
            }
        }
    }

    public bool CanUndo
    {
        get { lock (_lock) return _undoStack.Count > 0; }
    }

    public bool CanRedo
    {
        get { lock (_lock) return _redoStack.Count > 0; }
    }

    public string? UndoDescription
    {
        get { lock (_lock) return _undoStack.Count > 0 ? _undoStack.Peek().Description : null; }
    }

    public string? RedoDescription
    {
        get { lock (_lock) return _redoStack.Count > 0 ? _redoStack.Peek().Description : null; }
    }

    public int UndoCount
    {
        get { lock (_lock) return _undoStack.Count; }
    }

    public int RedoCount
    {
        get { lock (_lock) return _redoStack.Count; }
    }

    public IReadOnlyList<UndoHistoryItem> GetUndoHistory(int maxItems = 100)
    {
        lock (_lock)
        {
            var items = new List<UndoHistoryItem>(Math.Min(maxItems, _undoStack.Count));
            int step = 1;
            foreach (IEditAction act in _undoStack)
            {
                items.Add(new UndoHistoryItem(step++, act.Description, act.Timestamp));
                if (items.Count >= maxItems) break;
            }
            return items;
        }
    }

    public IReadOnlyList<UndoHistoryItem> GetRedoHistory(int maxItems = 100)
    {
        lock (_lock)
        {
            var items = new List<UndoHistoryItem>(Math.Min(maxItems, _redoStack.Count));
            int step = 1;
            foreach (IEditAction act in _redoStack)
            {
                items.Add(new UndoHistoryItem(step++, act.Description, act.Timestamp));
                if (items.Count >= maxItems) break;
            }
            return items;
        }
    }

    private CsvDocument(string? filePath, MappedFileSource source, CsvDialect dialect)
    {
        FilePath = filePath;
        _source = source;
        _dialect = dialect;
        _originalFileDialect = dialect;
        _targetSaveEncoding = dialect.Encoding;
        _targetSaveEmitBom = dialect.EmitBom;
        _index = new SparseRowIndex(source, dialect);
        ClearParsedRowCache();
    }

    public static CsvDocument CreateNew(int columns = 6, int initialDataRows = 25, bool hasHeader = true)
    {
        var source = MappedFileSource.CreateEmpty();
        var dialect = CsvDialect.Default with { HasHeaderRow = hasHeader };
        var doc = new CsvDocument(null, source, dialect);
        doc._index.IndexInitial();

        for (int c = 0; c < columns; c++)
        {
            string name = CsvDialect.GetExcelColumnName(c);
            doc._columns.Add(new ColumnDescriptor(doc._nextColumnId++, null, name));
        }

        int totalRows = initialDataRows + (hasHeader ? 1 : 0);
        var ids = new List<long>(totalRows);
        for (int r = 0; r < totalRows; r++)
        {
            long id = doc._nextInsertedRowId++;
            ids.Add(id);
            if (hasHeader && r == 0)
            {
                var headerCells = new Dictionary<int, string>(columns);
                for (int c = 0; c < columns; c++)
                {
                    headerCells[doc._columns[c].ColumnId] = $"Column {CsvDialect.GetExcelColumnName(c)}";
                }
                doc._insertedRowCells[id] = headerCells;
            }
        }

        doc._pieces.Add(RowPiece.CreateInserted(ids));
        doc.RebuildPiecePrefixSums();
        return doc;
    }

    public static CsvDocument Open(string filePath, CsvDialect? overrideDialect = null, long initialIndexBytes = 8 * 1024 * 1024)
    {
        string fullPath = Path.GetFullPath(filePath);
        var source = MappedFileSource.Open(fullPath);
        var dialect = overrideDialect ?? CsvDialect.AutoDetect(source, Path.GetExtension(fullPath));

        var doc = new CsvDocument(fullPath, source, dialect);
        doc.InitializeFromSource(initialIndexBytes);
        return doc;
    }

    private void InitializeFromSource(long initialIndexBytes)
    {
        bool complete = _index.IndexInitial(initialIndexBytes);
        long initialRows = _index.RowCount;

        lock (_lock)
        {
            _pieces.Clear();
            if (initialRows > 0 || !complete)
            {
                _pieces.Add(RowPiece.CreatePhysical(0, initialRows, isTail: !complete));
            }
            RebuildPiecePrefixSums();

            // Sample up to 64 initial rows to discover column count
            int maxCols = 1;
            int sampleRows = (int)Math.Min(64, initialRows);
            for (int r = 0; r < sampleRows; r++)
            {
                string[] fields = ParsePhysicalRowUnlocked(r);
                if (fields.Length > maxCols)
                {
                    maxCols = fields.Length;
                }
            }

            _columns.Clear();
            _nextColumnId = 0;
            for (int c = 0; c < maxCols; c++)
            {
                _columns.Add(new ColumnDescriptor(_nextColumnId++, c, CsvDialect.GetExcelColumnName(c)));
            }
            _physicalColumnWatermark = maxCols;
        }
    }

    public Task ContinueIndexingAsync(
        Action<long>? onRowsUpdated = null,
        IProgress<IndexingProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (_index.IsComplete)
        {
            return Task.CompletedTask;
        }

        return _index.ContinueIndexingAsync(
            newPhysicalTotal =>
            {
                long dataRowsSnapshot;
                lock (_lock)
                {
                    ExtendTrailingPhysicalPieceUnlocked(newPhysicalTotal);
                    if (_index.IsComplete && _pieces.Count > 0)
                    {
                        _pieces[^1].IsTrailingPhysicalTail = false;
                    }
                    dataRowsSnapshot = DataRowCount;
                }
                onRowsUpdated?.Invoke(dataRowsSnapshot);
            },
            progress,
            ct);
    }

    private void ExtendTrailingPhysicalPieceUnlocked(long newPhysicalTotal)
    {
        for (int i = _pieces.Count - 1; i >= 0; i--)
        {
            var p = _pieces[i];
            if (p.IsPhysical && p.IsTrailingPhysicalTail)
            {
                long updatedCount = Math.Max(0, newPhysicalTotal - p.PhysicalStart);
                if (updatedCount != p.Count)
                {
                    p.Count = updatedCount;
                    RebuildPiecePrefixSums();
                }
                break;
            }
        }
    }

    /// <summary>
    /// Re-parses and re-indexes the underlying file using a different delimiter while preserving file handle.
    /// </summary>
    public void ChangeDelimiter(char newDelimiter)
    {
        lock (_lock)
        {
            if (_dialect.Delimiter == newDelimiter)
            {
                return;
            }

            _dialect = _dialect with { Delimiter = newDelimiter };
            _physicalCellOverrides.Clear();
            _insertedRowCells.Clear();
            _undoStack.Clear();
            _redoStack.Clear();
            _savedUndoDepth = 0;
            ClearParsedRowCache();

            if (_source.ByteLength > 0)
            {
                _index = new SparseRowIndex(_source, _dialect);
                InitializeFromSource(16 * 1024 * 1024);
            }
        }
    }

    /// <summary>
    /// Re-interprets and re-indexes the underlying memory-mapped file bytes using a different character encoding.
    /// </summary>
    public void ReopenWithEncoding(CsvEncodingOption option)
    {
        lock (_lock)
        {
            Encoding newEnc = option.CreateEncoding();
            _dialect = _dialect with { Encoding = newEnc, EmitBom = option.EmitBom };
            _originalFileDialect = _dialect;
            _targetSaveEncoding = newEnc;
            _targetSaveEmitBom = option.EmitBom;

            _physicalCellOverrides.Clear();
            _insertedRowCells.Clear();
            _undoStack.Clear();
            _redoStack.Clear();
            _savedUndoDepth = 0;
            ClearParsedRowCache();

            if (_source.ByteLength > 0)
            {
                _index = new SparseRowIndex(_source, _dialect);
                InitializeFromSource(16 * 1024 * 1024);
            }
        }
    }

    /// <summary>
    /// Sets the target output encoding and BOM setting that will be written on the next Save / Save As,
    /// without altering how current source bytes on disk are decoded.
    /// </summary>
    public void SetSaveEncoding(CsvEncodingOption option)
    {
        lock (_lock)
        {
            Encoding newEnc = option.CreateEncoding();
            if (_targetSaveEncoding.CodePage == newEnc.CodePage && _targetSaveEmitBom == option.EmitBom)
            {
                return;
            }

            Encoding oldEnc = _targetSaveEncoding;
            bool oldBom = _targetSaveEmitBom;
            string oldName = TargetSaveEncodingOption.DisplayName;
            ExecuteActionUnlocked(new EncodingEditAction(
                $"Convert Encoding ({oldName} → {option.DisplayName})",
                oldEnc, oldBom,
                newEnc, option.EmitBom));
        }
    }

    public int GetColumnId(int columnIndex)
    {
        lock (_lock)
        {
            return (columnIndex >= 0 && columnIndex < _columns.Count) ? _columns[columnIndex].ColumnId : -1;
        }
    }

    /// <summary>
    /// Reorders a column from fromIndex to toIndex in O(1) metadata time with full Undo/Redo support.
    /// </summary>
    public void MoveColumn(int fromIndex, int toIndex)
    {
        lock (_lock)
        {
            if (fromIndex < 0 || fromIndex >= _columns.Count) return;
            toIndex = Math.Clamp(toIndex, 0, _columns.Count - 1);
            if (fromIndex == toIndex) return;

            var before = new List<ColumnDescriptor>(_columns);
            var after = new List<ColumnDescriptor>(_columns);
            ColumnDescriptor moved = after[fromIndex];
            after.RemoveAt(fromIndex);
            after.Insert(toIndex, moved);

            string colName = GetColumnHeader(fromIndex);
            ExecuteActionUnlocked(new ColumnsEditAction($"Move Column '{colName}'", before, after));
        }
    }

    public long DataRowToDocRow(long dataRow)
    {
        lock (_lock)
        {
            return _dialect.HasHeaderRow ? dataRow + 1 : dataRow;
        }
    }

    public string GetColumnHeader(int column)
    {
        lock (_lock)
        {
            if (column < 0 || column >= _columns.Count)
            {
                return string.Empty;
            }

            if (_dialect.HasHeaderRow && _totalDocRows > 0)
            {
                string val = GetDocCellUnlocked(0, column);
                return string.IsNullOrEmpty(val) ? _columns[column].FallbackName : val;
            }

            return _columns[column].FallbackName;
        }
    }

    public string[] GetColumnHeaders()
    {
        lock (_lock)
        {
            var headers = new string[_columns.Count];
            for (int c = 0; c < _columns.Count; c++)
            {
                headers[c] = GetColumnHeader(c);
            }
            return headers;
        }
    }

    public string GetCell(long dataRow, int column)
    {
        lock (_lock)
        {
            long docRow = _dialect.HasHeaderRow ? dataRow + 1 : dataRow;
            if (docRow < 0 || docRow >= _totalDocRows || column < 0 || column >= _columns.Count)
            {
                return string.Empty;
            }
            return GetDocCellUnlocked(docRow, column);
        }
    }

    public string[] GetDataRowCells(long dataRow)
    {
        lock (_lock)
        {
            long docRow = _dialect.HasHeaderRow ? dataRow + 1 : dataRow;
            if (docRow < 0 || docRow >= _totalDocRows)
            {
                return [];
            }
            return GetDocRowCellsUnlocked(docRow);
        }
    }

    public string[] GetDocumentRowCells(long docRow)
    {
        lock (_lock)
        {
            if (docRow < 0 || docRow >= _totalDocRows)
            {
                return [];
            }
            return GetDocRowCellsUnlocked(docRow);
        }
    }

    private string GetDocCellUnlocked(long docRow, int colIndex)
    {
        RowIdentity rowId = ResolveRowIdentityUnlocked(docRow);
        ColumnDescriptor col = _columns[colIndex];

        if (rowId.IsPhysical)
        {
            if (_physicalCellOverrides.TryGetValue(rowId.Id, out var rowEdits) &&
                rowEdits.TryGetValue(col.ColumnId, out string? edited))
            {
                return edited;
            }

            if (col.SourcePhysicalColumn is int srcCol)
            {
                string[] raw = ParsePhysicalRowUnlocked(rowId.Id);
                ObservePhysicalColumnCountUnlocked(raw.Length);
                return srcCol < raw.Length ? raw[srcCol] : string.Empty;
            }

            return string.Empty;
        }
        else
        {
            if (_insertedRowCells.TryGetValue(rowId.Id, out var cells) &&
                cells.TryGetValue(col.ColumnId, out string? val))
            {
                return val;
            }
            return string.Empty;
        }
    }

    private string[] GetDocRowCellsUnlocked(long docRow)
    {
        RowIdentity rowId = ResolveRowIdentityUnlocked(docRow);
        string[]? rawPhysical = null;

        if (rowId.IsPhysical)
        {
            rawPhysical = ParsePhysicalRowUnlocked(rowId.Id);
            ObservePhysicalColumnCountUnlocked(rawPhysical.Length);
        }

        int colCount = _columns.Count;
        var result = new string[colCount];

        if (rowId.IsPhysical)
        {
            _physicalCellOverrides.TryGetValue(rowId.Id, out var rowEdits);
            for (int c = 0; c < colCount; c++)
            {
                ColumnDescriptor col = _columns[c];
                if (rowEdits != null && rowEdits.TryGetValue(col.ColumnId, out string? edited))
                {
                    result[c] = edited;
                }
                else if (col.SourcePhysicalColumn is int srcCol && srcCol < rawPhysical!.Length)
                {
                    result[c] = rawPhysical[srcCol];
                }
                else
                {
                    result[c] = string.Empty;
                }
            }
        }
        else
        {
            _insertedRowCells.TryGetValue(rowId.Id, out var cells);
            for (int c = 0; c < colCount; c++)
            {
                int colId = _columns[c].ColumnId;
                result[c] = cells != null && cells.TryGetValue(colId, out string? val)
                    ? val
                    : string.Empty;
            }
        }

        return result;
    }

    private void ObservePhysicalColumnCountUnlocked(int observedLength)
    {
        if (observedLength <= _physicalColumnWatermark)
        {
            return;
        }

        for (int c = _physicalColumnWatermark; c < observedLength; c++)
        {
            _columns.Add(new ColumnDescriptor(_nextColumnId++, c, CsvDialect.GetExcelColumnName(_columns.Count)));
        }
        _physicalColumnWatermark = observedLength;
    }

    private string[] ParsePhysicalRowUnlocked(long physicalRow)
    {
        int slot = (int)((ulong)physicalRow & 127UL);
        CachedParsedRow cached = _parsedRowCache[slot];
        if (cached.PhysicalRow == physicalRow && cached.Fields != null)
        {
            return cached.Fields;
        }

        ByteSlice slice = _index.GetRowSlice(physicalRow);
        ReadOnlySpan<byte> bytes = _source.GetSpan(slice.Offset, slice.Length);
        string[] parsed = CsvRowParser.ParseRow(bytes, _dialect);
        _parsedRowCache[slot] = new CachedParsedRow(physicalRow, parsed);
        return parsed;
    }

    private void ClearParsedRowCache()
    {
        for (int i = 0; i < _parsedRowCache.Length; i++)
        {
            _parsedRowCache[i] = new CachedParsedRow(-1, []);
        }
    }

    internal RowIdentity ResolveRowIdentityUnlocked(long docRow)
    {
        int pieceIdx = FindPieceIndexUnlocked(docRow);
        RowPiece piece = _pieces[pieceIdx];
        long offsetInPiece = docRow - _piecePrefixSums[pieceIdx];

        return piece.IsPhysical
            ? new RowIdentity(true, piece.PhysicalStart + offsetInPiece)
            : new RowIdentity(false, piece.InsertedRowIds![(int)offsetInPiece]);
    }

    /// <summary>
    /// Zero-allocation fast path for search workers: decodes an unmodified physical data row directly
    /// from the memory-mapped view into the caller's rented char[] buffer.
    /// Returns false if the row was inserted, has cell edits, or columns were structurally remapped.
    /// </summary>
    internal bool TryDecodeUnmodifiedPhysicalDataRow(
        long dataRow,
        ref char[] charBuffer,
        out int decodedChars,
        out char delimiter,
        out char quote)
    {
        decodedChars = 0;
        Span<ByteSlice> single = stackalloc ByteSlice[1];
        int got = TryGetUnmodifiedPhysicalRowSlices(dataRow, 1, single, out Encoding encoding, out delimiter, out quote);
        if (got != 1)
        {
            return false;
        }

        ByteSlice slice = single[0];
        if (slice.Length == 0)
        {
            return true;
        }

        ReadOnlySpan<byte> rawBytes = _source.GetSpan(slice.Offset, slice.Length);
        int maxChars = encoding.GetMaxCharCount(rawBytes.Length);
        if (charBuffer.Length < maxChars)
        {
            System.Buffers.ArrayPool<char>.Shared.Return(charBuffer);
            charBuffer = System.Buffers.ArrayPool<char>.Shared.Rent(Math.Max(maxChars, charBuffer.Length * 2));
        }

        decodedChars = encoding.GetChars(rawBytes, charBuffer);
        return true;
    }

    /// <summary>
    /// Acquires the document lock once for a batch of consecutive rows (e.g. 256 rows),
    /// returning how many leading rows from startDataRow are unmodified 1:1 physical rows.
    /// Eliminates lock contention during multi-core Parallel.For search scans.
    /// </summary>
    internal int TryGetUnmodifiedPhysicalRowSlices(
        long startDataRow,
        int maxCount,
        Span<ByteSlice> slicesOut,
        out Encoding encoding,
        out char delimiter,
        out char quote)
    {
        lock (_lock)
        {
            delimiter = _dialect.Delimiter;
            quote = _dialect.Quote;
            encoding = _dialect.Encoding;

            if (_columns.Count != _physicalColumnWatermark)
            {
                return 0;
            }
            for (int c = 0; c < _columns.Count; c++)
            {
                if (_columns[c].SourcePhysicalColumn != c)
                {
                    return 0;
                }
            }

            long startDocRow = _dialect.HasHeaderRow ? startDataRow + 1 : startDataRow;
            if (startDocRow < 0 || startDocRow >= _totalDocRows)
            {
                return 0;
            }

            int limit = (int)Math.Min(maxCount, Math.Min(slicesOut.Length, _totalDocRows - startDocRow));
            int filled = 0;

            while (filled < limit)
            {
                RowIdentity id = ResolveRowIdentityUnlocked(startDocRow + filled);
                if (!id.IsPhysical || _physicalCellOverrides.ContainsKey(id.Id))
                {
                    break;
                }
                slicesOut[filled] = _index.GetRowSlice(id.Id);
                filled++;
            }

            return filled;
        }
    }

    internal ReadOnlySpan<byte> GetRawSourceSpan(ByteSlice slice)
        => slice.Length == 0 ? ReadOnlySpan<byte>.Empty : _source.GetSpan(slice.Offset, slice.Length);

    private int FindPieceIndexUnlocked(long docRow)
    {
        if (docRow < 0 || docRow >= _totalDocRows)
        {
            throw new ArgumentOutOfRangeException(nameof(docRow), $"DocRow {docRow} out of [0..{_totalDocRows}).");
        }

        int lo = 0;
        int hi = _pieces.Count - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            long start = _piecePrefixSums[mid];
            long end = start + _pieces[mid].Count;
            if (docRow < start)
            {
                hi = mid - 1;
            }
            else if (docRow >= end)
            {
                lo = mid + 1;
            }
            else
            {
                return mid;
            }
        }

        return Math.Max(0, lo - 1);
    }

    private void RebuildPiecePrefixSums()
    {
        if (_piecePrefixSums.Length < _pieces.Count)
        {
            _piecePrefixSums = new long[Math.Max(16, _pieces.Count * 2)];
        }

        long sum = 0;
        for (int i = 0; i < _pieces.Count; i++)
        {
            _piecePrefixSums[i] = sum;
            sum += _pieces[i].Count;
        }
        _totalDocRows = sum;
    }

    // ===================== EDITING & UNDO/REDO =====================

    public void SetCell(long dataRow, int column, string newValue)
    {
        lock (_lock)
        {
            long docRow = _dialect.HasHeaderRow ? dataRow + 1 : dataRow;
            string colName = CsvDialect.GetExcelColumnName(column);
            SetDocumentCellInternal(docRow, column, newValue ?? string.Empty, $"Edit Cell R{dataRow + 1:N0} · {colName}");
        }
    }

    public void RenameColumnHeader(int column, string newHeaderName)
    {
        lock (_lock)
        {
            if (column < 0 || column >= _columns.Count)
            {
                return;
            }

            if (_dialect.HasHeaderRow && _totalDocRows > 0)
            {
                SetDocumentCellInternal(0, column, newHeaderName ?? string.Empty, "Rename Column");
            }
            else
            {
                var before = new List<ColumnDescriptor>(_columns);
                var after = new List<ColumnDescriptor>(_columns);
                after[column] = after[column] with { FallbackName = newHeaderName ?? string.Empty };
                ExecuteActionUnlocked(new ColumnsEditAction("Rename Column", before, after));
            }
        }
    }

    private void SetDocumentCellInternal(long docRow, int column, string newValue, string description = "Edit Cell")
    {
        if (docRow < 0 || docRow >= _totalDocRows || column < 0 || column >= _columns.Count)
        {
            return;
        }

        string oldValue = GetDocCellUnlocked(docRow, column);
        if (string.Equals(oldValue, newValue, StringComparison.Ordinal))
        {
            return;
        }

        RowIdentity rowId = ResolveRowIdentityUnlocked(docRow);
        int colId = _columns[column].ColumnId;
        var change = new SingleCellDelta(rowId, colId, oldValue, newValue);
        ExecuteActionUnlocked(new BatchCellsEditAction(description, [change]));
    }

    public int SetCellsBatch(IReadOnlyList<(long DataRow, int Column, string NewValue)> edits, string description = "Paste Cells")
    {
        if (edits.Count == 0)
        {
            return 0;
        }

        lock (_lock)
        {
            // Expand rows/columns if pasting beyond bottom/right of a small grid, or clamp to existing
            int maxColNeeded = 0;
            foreach (var e in edits)
            {
                if (e.Column >= maxColNeeded) maxColNeeded = e.Column + 1;
            }

            List<ColumnDescriptor>? colsBefore = null;
            if (maxColNeeded > _columns.Count)
            {
                colsBefore = new List<ColumnDescriptor>(_columns);
                while (_columns.Count < maxColNeeded)
                {
                    _columns.Add(new ColumnDescriptor(_nextColumnId++, null, CsvDialect.GetExcelColumnName(_columns.Count)));
                }
            }

            var deltas = new List<SingleCellDelta>(edits.Count);
            foreach (var (dataRow, col, newValRaw) in edits)
            {
                long docRow = _dialect.HasHeaderRow ? dataRow + 1 : dataRow;
                if (docRow < 0 || docRow >= _totalDocRows || col < 0 || col >= _columns.Count)
                {
                    continue;
                }

                string newVal = newValRaw ?? string.Empty;
                string oldVal = GetDocCellUnlocked(docRow, col);
                if (!string.Equals(oldVal, newVal, StringComparison.Ordinal))
                {
                    RowIdentity rowId = ResolveRowIdentityUnlocked(docRow);
                    deltas.Add(new SingleCellDelta(rowId, _columns[col].ColumnId, oldVal, newVal));
                }
            }

            if (deltas.Count == 0 && colsBefore == null)
            {
                return 0;
            }

            if (colsBefore != null)
            {
                var colsAfter = new List<ColumnDescriptor>(_columns);
                _columns = colsBefore; // ExecuteActionUnlocked will apply colsAfter + deltas together
                ExecuteActionUnlocked(new CompositeBatchEditAction(description, colsBefore, colsAfter, deltas));
            }
            else
            {
                ExecuteActionUnlocked(new BatchCellsEditAction(description, deltas));
            }

            return deltas.Count;
        }
    }

    internal void ApplyBulkDeltasUnlocked(List<SingleCellDelta> deltas, string description)
    {
        if (deltas.Count == 0)
        {
            return;
        }
        ExecuteActionUnlocked(new BatchCellsEditAction(description, deltas));
    }

    public void InsertDataRow(long insertAtDataRow, IReadOnlyList<string>? initialValues = null)
    {
        lock (_lock)
        {
            long docInsertIndex = _dialect.HasHeaderRow
                ? Math.Clamp(insertAtDataRow + 1, Math.Min(1, _totalDocRows), _totalDocRows)
                : Math.Clamp(insertAtDataRow, 0, _totalDocRows);

            var before = ClonePiecesUnlocked();
            long newRowId = _nextInsertedRowId++;

            if (initialValues != null && initialValues.Count > 0)
            {
                var dict = new Dictionary<int, string>(initialValues.Count);
                for (int c = 0; c < Math.Min(initialValues.Count, _columns.Count); c++)
                {
                    if (!string.IsNullOrEmpty(initialValues[c]))
                    {
                        dict[_columns[c].ColumnId] = initialValues[c];
                    }
                }
                if (dict.Count > 0)
                {
                    _insertedRowCells[newRowId] = dict;
                }
            }

            InsertRowIntoPiecesUnlocked(docInsertIndex, newRowId);
            var after = ClonePiecesUnlocked();

            // Revert temporarily so ExecuteActionUnlocked applies cleanly
            _pieces = before;
            RebuildPiecePrefixSums();
            ExecuteActionUnlocked(new PiecesEditAction("Insert Row", before, after));
        }
    }

    public void DeleteDataRows(long startDataRow, long count)
    {
        if (count <= 0)
        {
            return;
        }

        lock (_lock)
        {
            long minDocRow = _dialect.HasHeaderRow ? 1 : 0;
            long docStart = (_dialect.HasHeaderRow ? startDataRow + 1 : startDataRow);
            if (docStart < minDocRow)
            {
                count -= (minDocRow - docStart);
                docStart = minDocRow;
            }
            if (count <= 0 || docStart >= _totalDocRows)
            {
                return;
            }

            long docEnd = Math.Min(_totalDocRows, docStart + count);
            long deleteCount = docEnd - docStart;
            if (deleteCount <= 0)
            {
                return;
            }

            var before = ClonePiecesUnlocked();
            DeleteRangeFromPiecesUnlocked(docStart, deleteCount);
            var after = ClonePiecesUnlocked();

            _pieces = before;
            RebuildPiecePrefixSums();
            ExecuteActionUnlocked(new PiecesEditAction(deleteCount == 1 ? "Delete Row" : $"Delete {deleteCount:N0} Rows", before, after));
        }
    }

    public void InsertColumn(int insertAtColumn, string? headerName = null)
    {
        lock (_lock)
        {
            int idx = Math.Clamp(insertAtColumn, 0, _columns.Count);
            var before = new List<ColumnDescriptor>(_columns);
            var after = new List<ColumnDescriptor>(_columns);

            string fallback = string.IsNullOrWhiteSpace(headerName)
                ? CsvDialect.GetExcelColumnName(idx)
                : headerName;

            var newCol = new ColumnDescriptor(_nextColumnId++, null, fallback);
            after.Insert(idx, newCol);

            var headerDeltas = new List<SingleCellDelta>();
            if (_dialect.HasHeaderRow && _totalDocRows > 0)
            {
                RowIdentity headerRowId = ResolveRowIdentityUnlocked(0);
                string title = string.IsNullOrWhiteSpace(headerName)
                    ? $"Column {CsvDialect.GetExcelColumnName(idx)}"
                    : headerName;
                headerDeltas.Add(new SingleCellDelta(headerRowId, newCol.ColumnId, string.Empty, title));
            }

            ExecuteActionUnlocked(new CompositeBatchEditAction("Insert Column", before, after, headerDeltas));
        }
    }

    public void DeleteColumn(int columnIndex)
    {
        lock (_lock)
        {
            if (_columns.Count <= 1 || columnIndex < 0 || columnIndex >= _columns.Count)
            {
                return;
            }

            var before = new List<ColumnDescriptor>(_columns);
            var after = new List<ColumnDescriptor>(_columns);
            after.RemoveAt(columnIndex);
            ExecuteActionUnlocked(new ColumnsEditAction("Delete Column", before, after));
        }
    }

    private void InsertRowIntoPiecesUnlocked(long docIndex, long insertedRowId)
    {
        if (_pieces.Count == 0)
        {
            _pieces.Add(RowPiece.CreateInserted([insertedRowId]));
            RebuildPiecePrefixSums();
            return;
        }

        if (docIndex == _totalDocRows)
        {
            RowPiece last = _pieces[^1];
            if (!last.IsPhysical)
            {
                last.InsertedRowIds!.Add(insertedRowId);
                last.Count++;
            }
            else
            {
                // Note: if last was trailing physical tail, it is no longer the document tail after appending,
                // though background indexing could still extend it cleanly!
                _pieces.Add(RowPiece.CreateInserted([insertedRowId]));
            }
            RebuildPiecePrefixSums();
            return;
        }

        int pIdx = FindPieceIndexUnlocked(docIndex);
        long rel = docIndex - _piecePrefixSums[pIdx];
        RowPiece target = _pieces[pIdx];

        if (!target.IsPhysical)
        {
            target.InsertedRowIds!.Insert((int)rel, insertedRowId);
            target.Count++;
        }
        else if (rel == 0)
        {
            if (pIdx > 0 && !_pieces[pIdx - 1].IsPhysical)
            {
                _pieces[pIdx - 1].InsertedRowIds!.Add(insertedRowId);
                _pieces[pIdx - 1].Count++;
            }
            else
            {
                _pieces.Insert(pIdx, RowPiece.CreateInserted([insertedRowId]));
            }
        }
        else
        {
            // Split physical piece into [0..rel) + inserted + [rel..Count)
            long rightCount = target.Count - rel;
            bool wasTail = target.IsTrailingPhysicalTail;
            target.Count = rel;
            target.IsTrailingPhysicalTail = false;

            _pieces.Insert(pIdx + 1, RowPiece.CreateInserted([insertedRowId]));
            _pieces.Insert(pIdx + 2, RowPiece.CreatePhysical(target.PhysicalStart + rel, rightCount, wasTail));
        }

        RebuildPiecePrefixSums();
    }

    private void DeleteRangeFromPiecesUnlocked(long docStart, long deleteCount)
    {
        long docEnd = docStart + deleteCount;
        var updated = new List<RowPiece>(_pieces.Count + 2);

        for (int i = 0; i < _pieces.Count; i++)
        {
            RowPiece p = _pieces[i];
            long pStart = _piecePrefixSums[i];
            long pEnd = pStart + p.Count;

            if (pEnd <= docStart || pStart >= docEnd)
            {
                updated.Add(p.Clone());
                continue;
            }

            // Left remainder [pStart .. docStart)
            if (docStart > pStart)
            {
                long keepLeft = docStart - pStart;
                if (p.IsPhysical)
                {
                    updated.Add(RowPiece.CreatePhysical(p.PhysicalStart, keepLeft, isTail: false));
                }
                else
                {
                    updated.Add(RowPiece.CreateInserted(p.InsertedRowIds!.GetRange(0, (int)keepLeft)));
                }
            }

            // Right remainder [docEnd .. pEnd)
            if (docEnd < pEnd)
            {
                long skip = docEnd - pStart;
                long keepRight = pEnd - docEnd;
                if (p.IsPhysical)
                {
                    updated.Add(RowPiece.CreatePhysical(p.PhysicalStart + skip, keepRight, p.IsTrailingPhysicalTail));
                }
                else
                {
                    updated.Add(RowPiece.CreateInserted(p.InsertedRowIds!.GetRange((int)skip, (int)keepRight)));
                }
            }
        }

        _pieces = updated;
        RebuildPiecePrefixSums();
    }

    private List<RowPiece> ClonePiecesUnlocked()
    {
        var list = new List<RowPiece>(_pieces.Count);
        foreach (var p in _pieces)
        {
            list.Add(p.Clone());
        }
        return list;
    }

    public void Undo() => UndoSteps(1);

    public void Redo() => RedoSteps(1);

    public int UndoSteps(int steps)
    {
        if (steps <= 0) return 0;
        lock (_lock)
        {
            int done = 0;
            while (done < steps && _undoStack.Count > 0)
            {
                IEditAction action = _undoStack.Pop();
                action.Undo(this);
                _redoStack.Push(action);
                done++;
            }
            return done;
        }
    }

    public int RedoSteps(int steps)
    {
        if (steps <= 0) return 0;
        lock (_lock)
        {
            int done = 0;
            while (done < steps && _redoStack.Count > 0)
            {
                IEditAction action = _redoStack.Pop();
                action.Apply(this);
                _undoStack.Push(action);
                done++;
            }
            return done;
        }
    }

    private void ExecuteActionUnlocked(IEditAction action)
    {
        action.Apply(this);
        _undoStack.Push(action);
        _redoStack.Clear();
        if (_savedUndoDepth > _undoStack.Count)
        {
            _savedUndoDepth = -1;
        }
    }

    private void SetRawCellValueUnlocked(RowIdentity rowId, int colId, string value, bool hadPreviousOverride, string? restorePhysicalIfUnset)
    {
        if (rowId.IsPhysical)
        {
            if (!hadPreviousOverride && restorePhysicalIfUnset != null && string.Equals(value, restorePhysicalIfUnset, StringComparison.Ordinal))
            {
                if (_physicalCellOverrides.TryGetValue(rowId.Id, out var dict))
                {
                    dict.Remove(colId);
                    if (dict.Count == 0)
                    {
                        _physicalCellOverrides.Remove(rowId.Id);
                    }
                }
                return;
            }

            if (!_physicalCellOverrides.TryGetValue(rowId.Id, out var edits))
            {
                edits = [];
                _physicalCellOverrides[rowId.Id] = edits;
            }
            edits[colId] = value;
        }
        else
        {
            if (string.IsNullOrEmpty(value))
            {
                if (_insertedRowCells.TryGetValue(rowId.Id, out var dict))
                {
                    dict.Remove(colId);
                    if (dict.Count == 0)
                    {
                        _insertedRowCells.Remove(rowId.Id);
                    }
                }
                return;
            }

            if (!_insertedRowCells.TryGetValue(rowId.Id, out var cells))
            {
                cells = [];
                _insertedRowCells[rowId.Id] = cells;
            }
            cells[colId] = value;
        }
    }

    internal readonly record struct SingleCellDelta(RowIdentity Row, int ColumnId, string OldValue, string NewValue);

    private interface IEditAction
    {
        string Description { get; }
        DateTime Timestamp { get; }
        void Apply(CsvDocument doc);
        void Undo(CsvDocument doc);
    }

    private sealed class BatchCellsEditAction(string description, List<SingleCellDelta> deltas) : IEditAction
    {
        public string Description => description;
        public DateTime Timestamp { get; } = DateTime.Now;

        public void Apply(CsvDocument doc)
        {
            foreach (var d in deltas)
            {
                doc.SetRawCellValueUnlocked(d.Row, d.ColumnId, d.NewValue, hadPreviousOverride: true, null);
            }
        }

        public void Undo(CsvDocument doc)
        {
            for (int i = deltas.Count - 1; i >= 0; i--)
            {
                var d = deltas[i];
                doc.SetRawCellValueUnlocked(d.Row, d.ColumnId, d.OldValue, hadPreviousOverride: false, d.OldValue);
            }
        }
    }

    private sealed class PiecesEditAction(string description, List<RowPiece> before, List<RowPiece> after) : IEditAction
    {
        public string Description => description;
        public DateTime Timestamp { get; } = DateTime.Now;

        public void Apply(CsvDocument doc)
        {
            doc._pieces = after.Select(p => p.Clone()).ToList();
            doc.RebuildPiecePrefixSums();
        }

        public void Undo(CsvDocument doc)
        {
            doc._pieces = before.Select(p => p.Clone()).ToList();
            doc.RebuildPiecePrefixSums();
        }
    }

    private sealed class ColumnsEditAction(string description, List<ColumnDescriptor> before, List<ColumnDescriptor> after) : IEditAction
    {
        public string Description => description;
        public DateTime Timestamp { get; } = DateTime.Now;

        public void Apply(CsvDocument doc) => doc._columns = new List<ColumnDescriptor>(after);
        public void Undo(CsvDocument doc) => doc._columns = new List<ColumnDescriptor>(before);
    }

    private sealed class EncodingEditAction(
        string description,
        Encoding oldEnc,
        bool oldBom,
        Encoding newEnc,
        bool newBom) : IEditAction
    {
        public string Description => description;
        public DateTime Timestamp { get; } = DateTime.Now;

        public void Apply(CsvDocument doc)
        {
            doc._targetSaveEncoding = newEnc;
            doc._targetSaveEmitBom = newBom;
        }

        public void Undo(CsvDocument doc)
        {
            doc._targetSaveEncoding = oldEnc;
            doc._targetSaveEmitBom = oldBom;
        }
    }

    private sealed class CompositeBatchEditAction(
        string description,
        List<ColumnDescriptor> colsBefore,
        List<ColumnDescriptor> colsAfter,
        List<SingleCellDelta> deltas) : IEditAction
    {
        public string Description => description;
        public DateTime Timestamp { get; } = DateTime.Now;

        public void Apply(CsvDocument doc)
        {
            doc._columns = new List<ColumnDescriptor>(colsAfter);
            foreach (var d in deltas)
            {
                doc.SetRawCellValueUnlocked(d.Row, d.ColumnId, d.NewValue, hadPreviousOverride: true, null);
            }
        }

        public void Undo(CsvDocument doc)
        {
            for (int i = deltas.Count - 1; i >= 0; i--)
            {
                var d = deltas[i];
                doc.SetRawCellValueUnlocked(d.Row, d.ColumnId, d.OldValue, hadPreviousOverride: false, d.OldValue);
            }
            doc._columns = new List<ColumnDescriptor>(colsBefore);
        }
    }

    // ===================== STREAMING SAVE & SWAP HOT-RELOAD =====================

    private bool CanDirectCopyUnmodifiedPhysicalRowsUnlocked()
    {
        if (_source.ByteLength == 0)
        {
            return false;
        }
        if (_dialect.Delimiter != _originalFileDialect.Delimiter ||
            _dialect.Encoding.CodePage != _originalFileDialect.Encoding.CodePage ||
            _targetSaveEncoding.CodePage != _originalFileDialect.Encoding.CodePage ||
            _targetSaveEmitBom != _originalFileDialect.EmitBom)
        {
            return false;
        }
        if (_columns.Count != _physicalColumnWatermark)
        {
            return false;
        }
        for (int i = 0; i < _columns.Count; i++)
        {
            if (_columns[i].SourcePhysicalColumn != i)
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Streams the document to targetPath atomically. Untouched multi-GB physical row blocks
    /// are copied byte-for-byte directly from the memory-mapped view at full SSD speed.
    /// </summary>
    public async Task SaveAsync(
        string targetPath,
        IProgress<SaveProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        string fullTarget = Path.GetFullPath(targetPath);

        // Ensure background indexing has completed before saving so all rows are known
        if (!_index.IsComplete)
        {
            await ContinueIndexingAsync(ct: ct).ConfigureAwait(false);
        }

        string dir = Path.GetDirectoryName(fullTarget) ?? Path.GetTempPath();
        Directory.CreateDirectory(dir);
        string tempPath = Path.Combine(dir, $".{Path.GetFileName(fullTarget)}.{Guid.NewGuid():N}.velocity.tmp");

        try
        {
            await Task.Run(() => WriteMergedStreamToFile(tempPath, progress, ct), ct).ConfigureAwait(false);

            bool savingInPlace = !string.IsNullOrEmpty(FilePath) &&
                string.Equals(Path.GetFullPath(FilePath), fullTarget, StringComparison.OrdinalIgnoreCase);

            lock (_lock)
            {
                // Release old memory-mapped handle before replacing file on Windows
                if (savingInPlace || _source.IsTemporarySwap)
                {
                    _source.Dispose();
                }

                File.Move(tempPath, fullTarget, overwrite: true);

                if (!savingInPlace && !_source.IsTemporarySwap)
                {
                    _source.Dispose();
                }

                // Re-open clean memory map on the newly saved file
                FilePath = fullTarget;
                bool preserveHeaderSetting = _dialect.HasHeaderRow;
                char preserveDelim = _dialect.Delimiter;

                _source = MappedFileSource.Open(fullTarget);
                Encoding savedEnc = _targetSaveEncoding;
                bool savedBom = _targetSaveEmitBom;
                _dialect = _dialect with
                {
                    Delimiter = preserveDelim,
                    HasHeaderRow = preserveHeaderSetting,
                    Encoding = savedEnc,
                    EmitBom = savedBom
                };
                _originalFileDialect = _dialect;
                _targetSaveEncoding = savedEnc;
                _targetSaveEmitBom = savedBom;
                _index = new SparseRowIndex(_source, _dialect);

                _physicalCellOverrides.Clear();
                _insertedRowCells.Clear();
                _undoStack.Clear();
                _redoStack.Clear();
                _savedUndoDepth = 0;
                _hasUnsavedSwapBacking = false;
                ClearParsedRowCache();

                InitializeFromSource(16 * 1024 * 1024);
            }

            // Finish indexing full file before returning so all row coordinates remain valid immediately after SaveAsync
            if (!_index.IsComplete)
            {
                await ContinueIndexingAsync(ct: CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Ignore temp cleanup failure
            }
            throw;
        }
    }

    internal void SwapToTransformedBackingFile(string swapFilePath)
    {
        lock (_lock)
        {
            bool preserveHeader = _dialect.HasHeaderRow;
            char preserveDelim = _dialect.Delimiter;

            _source.Dispose();
            _source = MappedFileSource.Open(swapFilePath, isTemporarySwap: true);
            _dialect = _dialect with
            {
                Delimiter = preserveDelim,
                HasHeaderRow = preserveHeader,
                Encoding = _source.DetectedEncoding,
                EmitBom = _source.BomLength > 0
            };
            _originalFileDialect = _dialect;
            _targetSaveEncoding = _dialect.Encoding;
            _targetSaveEmitBom = _dialect.EmitBom;
            _index = new SparseRowIndex(_source, _dialect);

            _physicalCellOverrides.Clear();
            _insertedRowCells.Clear();
            _undoStack.Clear();
            _redoStack.Clear();
            _savedUndoDepth = 0;
            _hasUnsavedSwapBacking = true;
            ClearParsedRowCache();

            InitializeFromSource(16 * 1024 * 1024);
        }
    }

    private void WriteMergedStreamToFile(string outputPath, IProgress<SaveProgress>? progress, CancellationToken ct)
    {
        List<RowPiece> piecesSnapshot;
        CsvDialect dialectSnapshot;
        bool canDirectCopy;
        long totalRowsSnapshot;
        int colCountSnapshot;

        lock (_lock)
        {
            piecesSnapshot = ClonePiecesUnlocked();
            // Output stream uses the target save encoding & BOM while reading physical slices still uses _dialect!
            dialectSnapshot = _dialect with
            {
                Encoding = _targetSaveEncoding,
                EmitBom = _targetSaveEmitBom
            };
            canDirectCopy = CanDirectCopyUnmodifiedPhysicalRowsUnlocked();
            totalRowsSnapshot = _totalDocRows;
            colCountSnapshot = _columns.Count;
        }

        using var outStream = new FileStream(
            outputPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 256 * 1024,
            FileOptions.SequentialScan);

        if (dialectSnapshot.EmitBom)
        {
            byte[] preamble = dialectSnapshot.Encoding.GetPreamble();
            if (preamble.Length > 0)
            {
                outStream.Write(preamble);
            }
        }

        byte[] newLineBytes = dialectSnapshot.Encoding.GetBytes(dialectSnapshot.NewLine);
        var sb = new StringBuilder(1024);
        long rowsWritten = 0;
        long lastReported = 0;

        for (int pIdx = 0; pIdx < piecesSnapshot.Count; pIdx++)
        {
            ct.ThrowIfCancellationRequested();
            RowPiece piece = piecesSnapshot[pIdx];

            if (!piece.IsPhysical)
            {
                for (int r = 0; r < piece.Count; r++)
                {
                    ct.ThrowIfCancellationRequested();
                    long insId = piece.InsertedRowIds![r];
                    string[] fields;
                    lock (_lock)
                    {
                        fields = GetRowCellsByIdentityUnlocked(new RowIdentity(false, insId));
                    }
                    CsvRowParser.WriteRow(fields, dialectSnapshot, outStream, sb, colCountSnapshot);
                    rowsWritten++;
                    ReportIfNeeded(progress, rowsWritten, totalRowsSnapshot, ref lastReported);
                }
            }
            else if (!canDirectCopy)
            {
                for (long offset = 0; offset < piece.Count; offset++)
                {
                    ct.ThrowIfCancellationRequested();
                    long physRow = piece.PhysicalStart + offset;
                    string[] fields;
                    lock (_lock)
                    {
                        fields = GetRowCellsByIdentityUnlocked(new RowIdentity(true, physRow));
                    }
                    CsvRowParser.WriteRow(fields, dialectSnapshot, outStream, sb, colCountSnapshot);
                    rowsWritten++;
                    ReportIfNeeded(progress, rowsWritten, totalRowsSnapshot, ref lastReported);
                }
            }
            else
            {
                // Fast block-copy path: find edited physical rows in [PhysicalStart .. PhysicalStart + Count)
                long rangeStart = piece.PhysicalStart;
                long rangeEnd = piece.PhysicalStart + piece.Count;
                List<long> editedInPiece = [];

                lock (_lock)
                {
                    foreach (long editedRow in _physicalCellOverrides.Keys)
                    {
                        if (editedRow >= rangeStart && editedRow < rangeEnd)
                        {
                            editedInPiece.Add(editedRow);
                        }
                    }
                }
                editedInPiece.Sort();

                long cursor = rangeStart;
                foreach (long editedRow in editedInPiece)
                {
                    if (editedRow > cursor)
                    {
                        CopyUnmodifiedPhysicalRun(cursor, editedRow - cursor, rowsWritten + (editedRow - cursor) < totalRowsSnapshot, newLineBytes, outStream, ct);
                        rowsWritten += (editedRow - cursor);
                        ReportIfNeeded(progress, rowsWritten, totalRowsSnapshot, ref lastReported);
                    }

                    string[] fields;
                    lock (_lock)
                    {
                        fields = GetRowCellsByIdentityUnlocked(new RowIdentity(true, editedRow));
                    }
                    CsvRowParser.WriteRow(fields, dialectSnapshot, outStream, sb, colCountSnapshot);
                    rowsWritten++;
                    cursor = editedRow + 1;
                    ReportIfNeeded(progress, rowsWritten, totalRowsSnapshot, ref lastReported);
                }

                if (cursor < rangeEnd)
                {
                    long runCount = rangeEnd - cursor;
                    CopyUnmodifiedPhysicalRun(cursor, runCount, rowsWritten + runCount < totalRowsSnapshot, newLineBytes, outStream, ct);
                    rowsWritten += runCount;
                    ReportIfNeeded(progress, rowsWritten, totalRowsSnapshot, ref lastReported);
                }
            }
        }

        outStream.Flush();
        progress?.Report(new SaveProgress(rowsWritten, totalRowsSnapshot));
    }

    private void CopyUnmodifiedPhysicalRun(
        long startPhysRow,
        long rowCount,
        bool hasMoreRowsAfterRun,
        byte[] newLineBytes,
        Stream outStream,
        CancellationToken ct)
    {
        if (rowCount <= 0)
        {
            return;
        }

        ByteSlice firstSlice = _index.GetRowSlice(startPhysRow);
        ByteSlice lastSlice = rowCount == 1 ? firstSlice : _index.GetRowSlice(startPhysRow + rowCount - 1);

        long startByte = firstSlice.Offset;
        long endByte = lastSlice.Offset + lastSlice.Length;
        long totalBytes = endByte - startByte;

        _source.CopyRangeToStream(startByte, totalBytes, outStream, ct);

        // Ensure trailing newline if this physical run ended at EOF without a newline and more rows follow
        if (hasMoreRowsAfterRun && totalBytes > 0 && !EndsWithLineFeed(endByte))
        {
            outStream.Write(newLineBytes);
        }
    }

    private bool EndsWithLineFeed(long endByte)
    {
        int cp = _dialect.Encoding.CodePage;
        if (cp is not (1200 or 1201))
        {
            return _source.GetByte(endByte - 1) == (byte)'\n';
        }
        if (endByte < 2)
        {
            return false;
        }
        byte b0 = _source.GetByte(endByte - 2);
        byte b1 = _source.GetByte(endByte - 1);
        return cp == 1201 ? (b0 == 0 && b1 == (byte)'\n') : (b0 == (byte)'\n' && b1 == 0);
    }

    private string[] GetRowCellsByIdentityUnlocked(RowIdentity rowId)
    {
        int colCount = _columns.Count;
        var result = new string[colCount];

        if (rowId.IsPhysical)
        {
            string[] raw = ParsePhysicalRowUnlocked(rowId.Id);
            _physicalCellOverrides.TryGetValue(rowId.Id, out var edits);
            for (int c = 0; c < colCount; c++)
            {
                ColumnDescriptor col = _columns[c];
                if (edits != null && edits.TryGetValue(col.ColumnId, out string? edited))
                {
                    result[c] = edited;
                }
                else if (col.SourcePhysicalColumn is int srcCol && srcCol < raw.Length)
                {
                    result[c] = raw[srcCol];
                }
                else
                {
                    result[c] = string.Empty;
                }
            }
        }
        else
        {
            _insertedRowCells.TryGetValue(rowId.Id, out var cells);
            for (int c = 0; c < colCount; c++)
            {
                int colId = _columns[c].ColumnId;
                result[c] = cells != null && cells.TryGetValue(colId, out string? val) ? val : string.Empty;
            }
        }

        return result;
    }

    private static void ReportIfNeeded(IProgress<SaveProgress>? progress, long written, long total, ref long lastReported)
    {
        if (progress != null && written - lastReported >= 50_000)
        {
            lastReported = written;
            progress.Report(new SaveProgress(written, total));
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _source.Dispose();
    }
}
