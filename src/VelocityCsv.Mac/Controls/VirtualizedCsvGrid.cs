using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using VelocityCsv.Core;

namespace VelocityCsv.Mac.Controls;

public sealed class ActiveCellChangedEventArgs(long viewRow, long dataRow, int column, string cellText, string columnHeader) : EventArgs
{
    public long ViewRow { get; } = viewRow;
    public long DataRow { get; } = dataRow;
    public int Column { get; } = column;
    public string CellText { get; } = cellText;
    public string ColumnHeader { get; } = columnHeader;
}

/// <summary>
/// Metal/Skia-accelerated 64-bit virtualized CSV grid for Avalonia (macOS/cross-platform).
/// Supports 100M+ rows, 2D Magic Trackpad scrolling, drag-and-drop column header reordering,
/// synchronized inline column filter bar, multi-column sort badges, and TSV/CSV clipboard.
/// </summary>
public sealed class VirtualizedCsvGrid : Grid
{
    private readonly CsvViewportSurface _surface;
    private readonly ScrollBar _vScroll;
    private readonly ScrollBar _hScroll;
    private readonly TextBox _inlineEditor;
    private readonly TextBox _filterEditor;
    private readonly Canvas _editorLayer;

    private CsvDocument? _document;
    private CsvDataView? _view;

    private readonly Dictionary<int, double> _widthByColumnId = [];
    private double[] _columnWidths = [];
    private double _totalColumnsWidth;

    private long _topRow;
    private double _horizontalOffset;

    private long _activeRow;
    private int _activeCol;
    private long _anchorRow;
    private int _anchorCol;

    private bool _isSelectingCells;
    private bool _isSelectingRows;
    private int _resizingColIndex = -1;
    private double _resizeStartX;
    private double _resizeStartWidth;

    private int _headerPressCol = -1;
    private Point _headerPressPoint;
    private Point _headerDragCurrentPoint;
    private bool _isDraggingColumn;
    private int _columnDropSlot = -1;

    private bool _isEditingInline;
    private long _editingViewRow;
    private int _editingCol;

    private bool _showFilterRow;
    private bool _isEditingFilter;
    private int _editingFilterCol = -1;

    public const double RowHeight = 27.0;
    public const double HeaderHeight = 32.0;
    public const double FilterRowHeight = 28.0;

    public double TopChromeHeight => HeaderHeight + (_showFilterRow ? FilterRowHeight : 0.0);

    public event EventHandler<ActiveCellChangedEventArgs>? ActiveCellChanged;
    public event EventHandler? DocumentMutated;
    public event EventHandler<int>? ColumnHeaderDoubleClicked;
    public event EventHandler<(int Column, bool AppendMultiSort)>? ColumnSortRequested;
    public event EventHandler<(int FromIndex, int ToIndex)>? ColumnReorderRequested;
    public event EventHandler<(int Column, string Expression)>? ColumnFilterSubmitted;

    public VirtualizedCsvGrid()
    {
        Background = Brush.Parse("#0B1120");
        Focusable = true;

        RowDefinitions = new RowDefinitions("*,Auto");
        ColumnDefinitions = new ColumnDefinitions("*,Auto");

        _surface = new CsvViewportSurface(this);
        SetRow(_surface, 0);
        SetColumn(_surface, 0);
        Children.Add(_surface);

        _editorLayer = new Canvas { IsHitTestVisible = true };
        SetRow(_editorLayer, 0);
        SetColumn(_editorLayer, 0);
        Children.Add(_editorLayer);

        _inlineEditor = new TextBox
        {
            IsVisible = false,
            Background = Brush.Parse("#0F172A"),
            Foreground = Brush.Parse("#F8FAFC"),
            BorderBrush = Brush.Parse("#38BDF8"),
            BorderThickness = new Thickness(2),
            Padding = new Thickness(5, 2, 5, 2),
            FontSize = 13,
            AcceptsReturn = false
        };
        _inlineEditor.AddHandler(KeyDownEvent, InlineEditor_KeyDown, RoutingStrategies.Tunnel);
        _inlineEditor.LostFocus += (_, _) => { if (_isEditingInline) CommitInlineEdit(); };
        _editorLayer.Children.Add(_inlineEditor);

        _filterEditor = new TextBox
        {
            IsVisible = false,
            Background = Brush.Parse("#0B1120"),
            Foreground = Brush.Parse("#34D399"),
            BorderBrush = Brush.Parse("#34D399"),
            BorderThickness = new Thickness(1.5),
            Padding = new Thickness(5, 2, 5, 2),
            FontSize = 12,
            AcceptsReturn = false
        };
        _filterEditor.AddHandler(KeyDownEvent, FilterEditor_KeyDown, RoutingStrategies.Tunnel);
        _filterEditor.LostFocus += (_, _) => { if (_isEditingFilter) CommitFilterEdit(); };
        _editorLayer.Children.Add(_filterEditor);

        _vScroll = new ScrollBar
        {
            Orientation = Orientation.Vertical,
            Width = 14,
            Minimum = 0,
            SmallChange = 1,
            LargeChange = 25,
            AllowAutoHide = false
        };
        _vScroll.ValueChanged += (_, _) =>
        {
            long target = (long)Math.Round(_vScroll.Value);
            if (target != _topRow)
            {
                _topRow = Math.Max(0, target);
                RepositionOverlays();
                _surface.InvalidateVisual();
            }
        };
        SetRow(_vScroll, 0);
        SetColumn(_vScroll, 1);
        Children.Add(_vScroll);

        _hScroll = new ScrollBar
        {
            Orientation = Orientation.Horizontal,
            Height = 14,
            Minimum = 0,
            SmallChange = 40,
            LargeChange = 240,
            AllowAutoHide = false
        };
        _hScroll.ValueChanged += (_, _) =>
        {
            if (Math.Abs(_hScroll.Value - _horizontalOffset) > 0.1)
            {
                _horizontalOffset = Math.Max(0, _hScroll.Value);
                RepositionOverlays();
                _surface.InvalidateVisual();
            }
        };
        SetRow(_hScroll, 1);
        SetColumn(_hScroll, 0);
        Children.Add(_hScroll);

        var corner = new Border { Background = Brush.Parse("#131C31") };
        SetRow(corner, 1);
        SetColumn(corner, 1);
        Children.Add(corner);

        _surface.SizeChanged += (_, _) =>
        {
            UpdateScrollBars();
            RepositionOverlays();
            _surface.InvalidateVisual();
        };
    }

    public CsvDocument? Document => _document;
    public CsvDataView? DataView => _view;

    public bool ShowFilterRow
    {
        get => _showFilterRow;
        set
        {
            if (_showFilterRow == value) return;
            if (!value) CancelFilterEdit();
            _showFilterRow = value;
            UpdateScrollBars();
            RepositionOverlays();
            _surface.InvalidateVisual();
        }
    }

    public long ActiveViewRow => _activeRow;

    public CellCoordinate ActiveDataCell
    {
        get
        {
            long dataRow = _view != null && _view.ViewRowCount > 0 ? _view.ViewRowToDataRow(_activeRow) : _activeRow;
            return new CellCoordinate(dataRow, _activeCol);
        }
    }

    public (long MinRow, long MaxRow, int MinCol, int MaxCol) SelectionViewRange
    {
        get
        {
            long r0 = Math.Min(_anchorRow, _activeRow);
            long r1 = Math.Max(_anchorRow, _activeRow);
            int c0 = Math.Min(_anchorCol, _activeCol);
            int c1 = Math.Max(_anchorCol, _activeCol);
            return (r0, r1, c0, c1);
        }
    }

    private long EffectiveRowCount => _view?.ViewRowCount ?? _document?.DataRowCount ?? 0;

    private static bool IsPrimaryShortcutModifier(KeyModifiers mods)
        => OperatingSystem.IsMacOS()
            ? mods.HasFlag(KeyModifiers.Meta) || mods.HasFlag(KeyModifiers.Control)
            : mods.HasFlag(KeyModifiers.Control);

    public void AttachDocument(CsvDocument? doc, CsvDataView? view = null)
    {
        CancelInlineEdit();
        CancelFilterEdit();
        _document = doc;
        _view = view ?? (doc != null ? new CsvDataView(doc) : null);

        _topRow = 0;
        _horizontalOffset = 0;
        _activeRow = 0;
        _activeCol = 0;
        _anchorRow = 0;
        _anchorCol = 0;
        _widthByColumnId.Clear();

        RebuildColumnWidths(autoFitSample: true);
        UpdateScrollBars();
        _surface.InvalidateVisual();
        RaiseActiveCellChanged();
    }

    public void RefreshData(bool preserveScrollAndSelection = true)
    {
        if (_document == null)
        {
            _surface.InvalidateVisual();
            return;
        }

        SyncColumnWidthArrayFromIds();
        long maxRow = Math.Max(0, EffectiveRowCount - 1);
        int maxCol = Math.Max(0, _document.ColumnCount - 1);

        if (!preserveScrollAndSelection)
        {
            _topRow = 0;
            _activeRow = 0;
            _activeCol = 0;
            _anchorRow = 0;
            _anchorCol = 0;
        }
        else
        {
            _activeRow = Math.Clamp(_activeRow, 0, maxRow);
            _anchorRow = Math.Clamp(_anchorRow, 0, maxRow);
            _activeCol = Math.Clamp(_activeCol, 0, maxCol);
            _anchorCol = Math.Clamp(_anchorCol, 0, maxCol);
            _topRow = Math.Clamp(_topRow, 0, maxRow);
        }

        UpdateScrollBars();
        RepositionOverlays();
        _surface.InvalidateVisual();
        RaiseActiveCellChanged();
    }

    public void NotifyBackgroundRowsExtended()
    {
        UpdateScrollBars();
        _surface.InvalidateVisual();
    }

    public void SelectEntireColumn(int colIndex)
    {
        if (_document == null || EffectiveRowCount == 0 || colIndex < 0 || colIndex >= _document.ColumnCount) return;
        _anchorRow = 0;
        _anchorCol = colIndex;
        _activeRow = EffectiveRowCount - 1;
        _activeCol = colIndex;
        _surface.InvalidateVisual();
        RaiseActiveCellChanged();
    }

    public void NavigateToViewCell(long viewRow, int column, bool centerVertically = true)
    {
        if (_document == null || EffectiveRowCount == 0 || _document.ColumnCount == 0) return;

        CommitInlineEdit();
        SyncColumnWidthArrayFromIds();

        long clampedRow = Math.Clamp(viewRow, 0, EffectiveRowCount - 1);
        int clampedCol = Math.Clamp(column, 0, _document.ColumnCount - 1);

        _activeRow = clampedRow;
        _activeCol = clampedCol;
        _anchorRow = clampedRow;
        _anchorCol = clampedCol;

        EnsureCellVisible(clampedRow, clampedCol, centerVertically);
        _surface.InvalidateVisual();
        RaiseActiveCellChanged();
    }

    public bool NavigateToDataRow(long targetDataRow, int column, bool centerVertically = true)
    {
        if (_document == null || EffectiveRowCount == 0) return false;
        if (_view == null || _view.IsIdentityView)
        {
            NavigateToViewCell(targetDataRow, column, centerVertically);
            return true;
        }

        long viewCount = _view.ViewRowCount;
        for (long vr = 0; vr < viewCount; vr++)
        {
            if (_view.ViewRowToDataRow(vr) == targetDataRow)
            {
                NavigateToViewCell(vr, column, centerVertically);
                return true;
            }
        }
        return false;
    }

    // ===================== INLINE CELL & FILTER EDITORS =====================

    public void BeginInlineEdit(string? initialOverrideText = null)
    {
        if (_document == null || _view == null || EffectiveRowCount == 0 || _document.ColumnCount == 0) return;

        CommitFilterEdit();
        EnsureCellVisible(_activeRow, _activeCol, centerVertically: false);

        _isEditingInline = true;
        _editingViewRow = _activeRow;
        _editingCol = _activeCol;

        string text = initialOverrideText ?? _view.GetCell(_editingViewRow, _editingCol);
        _inlineEditor.Text = text;
        _inlineEditor.IsVisible = true;
        RepositionOverlays();

        _inlineEditor.Focus();
        if (initialOverrideText != null)
            _inlineEditor.CaretIndex = (_inlineEditor.Text ?? "").Length;
        else
            _inlineEditor.SelectAll();
    }

    public void CommitInlineEdit()
    {
        if (!_isEditingInline) return;
        _isEditingInline = false;

        string newText = _inlineEditor.Text ?? string.Empty;
        _inlineEditor.IsVisible = false;

        if (_document != null && _view != null && _editingViewRow < EffectiveRowCount && _editingCol < _document.ColumnCount)
        {
            string oldText = _view.GetCell(_editingViewRow, _editingCol);
            if (!string.Equals(oldText, newText, StringComparison.Ordinal))
            {
                _view.SetCell(_editingViewRow, _editingCol, newText);
                DocumentMutated?.Invoke(this, EventArgs.Empty);
                RaiseActiveCellChanged();
            }
        }

        _surface.InvalidateVisual();
    }

    public void CancelInlineEdit()
    {
        if (!_isEditingInline) return;
        _isEditingInline = false;
        _inlineEditor.IsVisible = false;
        Focus();
        _surface.InvalidateVisual();
    }

    public void BeginFilterEdit(int column)
    {
        if (_document == null || _view == null || column < 0 || column >= _document.ColumnCount) return;

        CommitInlineEdit();
        if (!_showFilterRow) ShowFilterRow = true;

        _isEditingFilter = true;
        _editingFilterCol = column;
        _filterEditor.Text = _view.GetColumnFilter(column);
        _filterEditor.IsVisible = true;
        RepositionOverlays();
        _filterEditor.Focus();
        _filterEditor.SelectAll();
    }

    public void CommitFilterEdit()
    {
        if (!_isEditingFilter) return;
        _isEditingFilter = false;
        int col = _editingFilterCol;
        string expr = (_filterEditor.Text ?? string.Empty).Trim();
        _filterEditor.IsVisible = false;

        if (_view != null && col >= 0)
        {
            string prev = _view.GetColumnFilter(col);
            if (!string.Equals(prev, expr, StringComparison.Ordinal))
            {
                ColumnFilterSubmitted?.Invoke(this, (col, expr));
            }
        }
        _surface.InvalidateVisual();
    }

    public void CancelFilterEdit()
    {
        if (!_isEditingFilter) return;
        _isEditingFilter = false;
        _filterEditor.IsVisible = false;
        Focus();
        _surface.InvalidateVisual();
    }

    private void RepositionOverlays()
    {
        double gutterWidth = ComputeGutterWidth();

        if (_isEditingInline && _document != null)
        {
            int visibleRows = VisibleRowCapacity;
            if (_editingViewRow < _topRow || _editingViewRow > _topRow + visibleRows + 1)
            {
                _inlineEditor.IsVisible = false;
            }
            else
            {
                double colLeft = GetColumnStartX(_editingCol) - _horizontalOffset + gutterWidth;
                double colWidth = _editingCol < _columnWidths.Length ? _columnWidths[_editingCol] : 130;
                double rowTop = TopChromeHeight + (_editingViewRow - _topRow) * RowHeight;

                if (colLeft + colWidth < gutterWidth || colLeft > _surface.Bounds.Width)
                {
                    _inlineEditor.IsVisible = false;
                }
                else
                {
                    _inlineEditor.IsVisible = true;
                    double clippedLeft = Math.Max(gutterWidth, colLeft);
                    double clippedWidth = Math.Max(50, Math.Min(colWidth + (colLeft - clippedLeft), _surface.Bounds.Width - clippedLeft));
                    Canvas.SetLeft(_inlineEditor, clippedLeft);
                    Canvas.SetTop(_inlineEditor, rowTop);
                    _inlineEditor.Width = clippedWidth;
                    _inlineEditor.Height = RowHeight + 1;
                }
            }
        }

        if (_isEditingFilter && _showFilterRow && _document != null && _editingFilterCol >= 0 && _editingFilterCol < _columnWidths.Length)
        {
            double colLeft = GetColumnStartX(_editingFilterCol) - _horizontalOffset + gutterWidth;
            double colWidth = _columnWidths[_editingFilterCol];
            if (colLeft + colWidth < gutterWidth || colLeft > _surface.Bounds.Width)
            {
                _filterEditor.IsVisible = false;
            }
            else
            {
                _filterEditor.IsVisible = true;
                double clippedLeft = Math.Max(gutterWidth, colLeft);
                double clippedWidth = Math.Max(46, Math.Min(colWidth + (colLeft - clippedLeft), _surface.Bounds.Width - clippedLeft));
                Canvas.SetLeft(_filterEditor, clippedLeft + 1);
                Canvas.SetTop(_filterEditor, HeaderHeight + 1);
                _filterEditor.Width = Math.Max(30, clippedWidth - 2);
                _filterEditor.Height = FilterRowHeight - 2;
            }
        }
    }

    private void InlineEditor_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            CancelInlineEdit();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            if (e.KeyModifiers.HasFlag(KeyModifiers.Alt))
            {
                string cur = _inlineEditor.Text ?? string.Empty;
                int caret = Math.Clamp(_inlineEditor.CaretIndex, 0, cur.Length);
                _inlineEditor.Text = cur.Insert(caret, "\n");
                _inlineEditor.CaretIndex = caret + 1;
                e.Handled = true;
                return;
            }

            bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            CommitInlineEdit();
            Focus();
            MoveActiveCell(shift ? -1 : 1, 0, extendSelection: false);
            e.Handled = true;
        }
        else if (e.Key == Key.Tab)
        {
            bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            CommitInlineEdit();
            Focus();
            MoveTab(backward: shift);
            e.Handled = true;
        }
    }

    private void FilterEditor_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            CancelFilterEdit();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            CommitFilterEdit();
            Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Tab && _document != null)
        {
            bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            int nextCol = Math.Clamp(_editingFilterCol + (shift ? -1 : 1), 0, _document.ColumnCount - 1);
            CommitFilterEdit();
            BeginFilterEdit(nextCol);
            e.Handled = true;
        }
    }

    // ===================== CLIPBOARD & SELECTION =====================

    public async Task CopySelectionToClipboardAsync()
    {
        if (_document == null || _view == null || EffectiveRowCount == 0 || _document.ColumnCount == 0) return;

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard == null) return;

        var (minR, maxR, minC, maxC) = SelectionViewRange;
        long rowCount = maxR - minR + 1;
        if (rowCount > 200_000) return;

        var tsvDialect = new CsvDialect { Delimiter = '\t', Quote = '"', NewLine = "\n" };
        var sb = new StringBuilder((int)Math.Min(4 * 1024 * 1024, rowCount * 64));
        var rowSlice = new List<string>(maxC - minC + 1);

        for (long r = minR; r <= maxR; r++)
        {
            string[] full = _view.GetRowCells(r);
            rowSlice.Clear();
            for (int c = minC; c <= maxC; c++)
            {
                rowSlice.Add(c < full.Length ? full[c] : string.Empty);
            }
            CsvRowParser.FormatRow(rowSlice, tsvDialect, sb);
        }

        if (minR == maxR && minC == maxC && sb.Length >= 1 && sb[^1] == '\n') sb.Length -= 1;
        await clipboard.SetTextAsync(sb.ToString());
    }

    public async Task PasteFromClipboardAsync()
    {
        if (_document == null || _view == null) return;
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard == null) return;

        string? text = await clipboard.GetTextAsync();
        if (string.IsNullOrEmpty(text)) return;

        var (startRow, _, startCol, _) = SelectionViewRange;
        char clipDelim = text.Contains('\t') ? '\t' : _document.Dialect.Delimiter;
        List<string[]> parsedRows = ParseClipboardGrid(text, clipDelim);
        if (parsedRows.Count == 0) return;

        if (_view.IsIdentityView)
        {
            while (startRow + parsedRows.Count > _document.DataRowCount)
            {
                _document.InsertDataRow(_document.DataRowCount);
            }
        }

        var edits = new List<(long ViewRow, int Column, string NewValue)>(parsedRows.Count * parsedRows[0].Length);
        for (int r = 0; r < parsedRows.Count; r++)
        {
            if (startRow + r >= EffectiveRowCount) break;
            string[] cols = parsedRows[r];
            for (int c = 0; c < cols.Length; c++)
            {
                edits.Add((startRow + r, startCol + c, cols[c]));
            }
        }

        if (_view.SetCellsBatch(edits, $"Paste ({edits.Count:N0} cells)") > 0)
        {
            SyncColumnWidthArrayFromIds();
            UpdateScrollBars();
            _surface.InvalidateVisual();
            DocumentMutated?.Invoke(this, EventArgs.Empty);
            RaiseActiveCellChanged();
        }
    }

    public void ClearSelectedCells()
    {
        if (_document == null || _view == null || EffectiveRowCount == 0) return;
        var (minR, maxR, minC, maxC) = SelectionViewRange;
        long totalCells = (maxR - minR + 1) * (maxC - minC + 1);
        if (totalCells > 500_000) return;

        var edits = new List<(long ViewRow, int Column, string NewValue)>((int)totalCells);
        for (long r = minR; r <= maxR; r++)
        {
            for (int c = minC; c <= maxC; c++)
            {
                edits.Add((r, c, string.Empty));
            }
        }

        if (_view.SetCellsBatch(edits, $"Clear {edits.Count:N0} Cell(s)") > 0)
        {
            _surface.InvalidateVisual();
            DocumentMutated?.Invoke(this, EventArgs.Empty);
            RaiseActiveCellChanged();
        }
    }

    private static List<string[]> ParseClipboardGrid(string rawText, char delimiter)
    {
        var result = new List<string[]>();
        bool inQuotes = false;
        int lineStart = 0;

        for (int i = 0; i < rawText.Length; i++)
        {
            char ch = rawText[i];
            if (ch == '"')
            {
                if (inQuotes && i + 1 < rawText.Length && rawText[i + 1] == '"') i++;
                else inQuotes = !inQuotes;
            }
            else if (ch == '\n' && !inQuotes)
            {
                ReadOnlySpan<char> slice = rawText.AsSpan(lineStart, i - lineStart);
                if (!slice.IsEmpty && slice[^1] == '\r') slice = slice[..^1];
                if (i < rawText.Length - 1 || !slice.IsEmpty)
                {
                    result.Add(CsvRowParser.ParseRowText(slice, delimiter));
                }
                lineStart = i + 1;
            }
        }

        if (lineStart < rawText.Length)
        {
            ReadOnlySpan<char> tail = rawText.AsSpan(lineStart);
            if (!tail.IsEmpty && tail[^1] == '\r') tail = tail[..^1];
            if (!tail.IsEmpty) result.Add(CsvRowParser.ParseRowText(tail, delimiter));
        }

        return result;
    }

    // ===================== KEYBOARD & TRACKPAD WHEEL =====================

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (_isEditingInline || _isEditingFilter)
        {
            base.OnKeyDown(e);
            return;
        }

        if (_document == null || EffectiveRowCount == 0 || _document.ColumnCount == 0)
        {
            base.OnKeyDown(e);
            return;
        }

        bool primary = IsPrimaryShortcutModifier(e.KeyModifiers);
        bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);

        switch (e.Key)
        {
            case Key.Up:
                MoveActiveCell(primary ? -_activeRow : -1, 0, shift);
                e.Handled = true;
                break;
            case Key.Down:
                MoveActiveCell(primary ? (EffectiveRowCount - 1 - _activeRow) : 1, 0, shift);
                e.Handled = true;
                break;
            case Key.Left:
                MoveActiveCell(0, primary ? -_activeCol : -1, shift);
                e.Handled = true;
                break;
            case Key.Right:
                MoveActiveCell(0, primary ? (_document.ColumnCount - 1 - _activeCol) : 1, shift);
                e.Handled = true;
                break;
            case Key.PageUp:
                MoveActiveCell(-Math.Max(1, VisibleRowCapacity - 1), 0, shift);
                e.Handled = true;
                break;
            case Key.PageDown:
                MoveActiveCell(Math.Max(1, VisibleRowCapacity - 1), 0, shift);
                e.Handled = true;
                break;
            case Key.Home:
                SetActiveCell(primary ? 0 : _activeRow, 0, shift);
                e.Handled = true;
                break;
            case Key.End:
                SetActiveCell(primary ? EffectiveRowCount - 1 : _activeRow, _document.ColumnCount - 1, shift);
                e.Handled = true;
                break;
            case Key.Tab:
                MoveTab(backward: shift);
                e.Handled = true;
                break;
            case Key.F2:
            case Key.Enter:
                BeginInlineEdit();
                e.Handled = true;
                break;
            case Key.Delete:
            case Key.Back:
                ClearSelectedCells();
                e.Handled = true;
                break;
            case Key.C when primary:
                _ = CopySelectionToClipboardAsync();
                e.Handled = true;
                break;
            case Key.V when primary:
                _ = PasteFromClipboardAsync();
                e.Handled = true;
                break;
            case Key.A when primary:
                _anchorRow = 0;
                _anchorCol = 0;
                _activeRow = EffectiveRowCount - 1;
                _activeCol = _document.ColumnCount - 1;
                _surface.InvalidateVisual();
                e.Handled = true;
                break;
        }

        base.OnKeyDown(e);
    }

    protected override void OnTextInput(TextInputEventArgs e)
    {
        base.OnTextInput(e);
        if (_isEditingInline || _isEditingFilter || _document == null || string.IsNullOrEmpty(e.Text)) return;

        char first = e.Text[0];
        if (!char.IsControl(first))
        {
            BeginInlineEdit(e.Text);
            e.Handled = true;
        }
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (_document == null || EffectiveRowCount == 0) return;

        if (Math.Abs(e.Delta.X) > 0.01)
        {
            double nextX = Math.Clamp(_horizontalOffset - e.Delta.X * 48.0, 0, _hScroll.Maximum);
            _horizontalOffset = nextX;
            _hScroll.Value = nextX;
        }

        if (Math.Abs(e.Delta.Y) > 0.01)
        {
            long lines = (long)Math.Round(-e.Delta.Y * 3.0);
            if (lines == 0) lines = e.Delta.Y < 0 ? 1 : -1;
            long maxTop = Math.Max(0, EffectiveRowCount - Math.Max(1, VisibleRowCapacity));
            long nextTop = Math.Clamp(_topRow + lines, 0, maxTop);
            _topRow = nextTop;
            _vScroll.Value = nextTop;
        }

        RepositionOverlays();
        _surface.InvalidateVisual();
        e.Handled = true;
    }

    private void MoveTab(bool backward)
    {
        if (_document == null) return;
        int cols = _document.ColumnCount;
        long rows = EffectiveRowCount;

        int nextCol = _activeCol + (backward ? -1 : 1);
        long nextRow = _activeRow;

        if (nextCol >= cols)
        {
            if (nextRow + 1 < rows) { nextCol = 0; nextRow++; }
            else nextCol = cols - 1;
        }
        else if (nextCol < 0)
        {
            if (nextRow > 0) { nextCol = cols - 1; nextRow--; }
            else nextCol = 0;
        }

        SetActiveCell(nextRow, nextCol, extendSelection: false);
    }

    private void MoveActiveCell(long dRow, int dCol, bool extendSelection)
    {
        if (_document == null || EffectiveRowCount == 0 || _document.ColumnCount == 0) return;
        long targetRow = Math.Clamp(_activeRow + dRow, 0, EffectiveRowCount - 1);
        int targetCol = Math.Clamp(_activeCol + dCol, 0, _document.ColumnCount - 1);
        SetActiveCell(targetRow, targetCol, extendSelection);
    }

    private void SetActiveCell(long row, int col, bool extendSelection)
    {
        _activeRow = row;
        _activeCol = col;
        if (!extendSelection)
        {
            _anchorRow = row;
            _anchorCol = col;
        }

        EnsureCellVisible(row, col, centerVertically: false);
        _surface.InvalidateVisual();
        RaiseActiveCellChanged();
    }

    private void EnsureCellVisible(long row, int col, bool centerVertically)
    {
        if (_document == null) return;
        int cap = Math.Max(1, VisibleRowCapacity);
        long maxTop = Math.Max(0, EffectiveRowCount - cap);

        if (centerVertically)
        {
            _topRow = Math.Clamp(row - cap / 2, 0, maxTop);
            _vScroll.Value = _topRow;
        }
        else if (row < _topRow)
        {
            _topRow = row;
            _vScroll.Value = _topRow;
        }
        else if (row >= _topRow + cap)
        {
            _topRow = Math.Clamp(row - cap + 1, 0, maxTop);
            _vScroll.Value = _topRow;
        }

        double gutter = ComputeGutterWidth();
        double viewportW = Math.Max(60, _surface.Bounds.Width - gutter);
        double colLeft = GetColumnStartX(col);
        double colRight = colLeft + (col < _columnWidths.Length ? _columnWidths[col] : 120);

        if (colLeft < _horizontalOffset)
        {
            _horizontalOffset = colLeft;
            _hScroll.Value = _horizontalOffset;
        }
        else if (colRight > _horizontalOffset + viewportW)
        {
            _horizontalOffset = Math.Max(0, colRight - viewportW);
            _hScroll.Value = _horizontalOffset;
        }
    }

    private void RaiseActiveCellChanged()
    {
        if (_document == null || _view == null || EffectiveRowCount == 0 || _document.ColumnCount == 0)
        {
            ActiveCellChanged?.Invoke(this, new ActiveCellChangedEventArgs(0, 0, 0, string.Empty, string.Empty));
            return;
        }

        long dataRow = _view.ViewRowToDataRow(_activeRow);
        string val = _view.GetCell(_activeRow, _activeCol);
        string header = _document.GetColumnHeader(_activeCol);
        ActiveCellChanged?.Invoke(this, new ActiveCellChangedEventArgs(_activeRow, dataRow, _activeCol, val, header));
    }

    // ===================== LAYOUT & HIT TESTING =====================

    private int VisibleRowCapacity => Math.Max(1, (int)((_surface.Bounds.Height - TopChromeHeight) / RowHeight));

    private double ComputeGutterWidth()
    {
        long rows = _document?.DataRowCount ?? 0;
        int digits = Math.Max(4, rows.ToString("N0", CultureInfo.InvariantCulture).Length);
        return Math.Max(58, 22 + digits * 8.2);
    }

    private void RebuildColumnWidths(bool autoFitSample)
    {
        if (_document == null)
        {
            _columnWidths = [];
            _totalColumnsWidth = 0;
            return;
        }

        int cols = _document.ColumnCount;
        _columnWidths = new double[cols];

        if (!autoFitSample)
        {
            for (int c = 0; c < cols; c++)
            {
                _columnWidths[c] = 140.0;
                _widthByColumnId[_document.GetColumnId(c)] = 140.0;
            }
        }
        else
        {
            string[] headers = _document.GetColumnHeaders();
            for (int c = 0; c < cols; c++)
            {
                _columnWidths[c] = Math.Clamp(headers[c].Length * 8.5 + 48, 105, 340);
            }

            long sampleCount = Math.Min(40, EffectiveRowCount);
            for (long r = 0; r < sampleCount; r++)
            {
                string[] cells = _view != null ? _view.GetRowCells(r) : _document.GetDataRowCells(r);
                for (int c = 0; c < Math.Min(cols, cells.Length); c++)
                {
                    int len = Math.Min(60, cells[c].Length);
                    double needed = len * 7.8 + 26;
                    if (needed > _columnWidths[c]) _columnWidths[c] = Math.Min(340, needed);
                }
            }

            for (int c = 0; c < cols; c++)
            {
                _widthByColumnId[_document.GetColumnId(c)] = _columnWidths[c];
            }
        }

        RecalculateTotalColumnsWidth();
    }

    private void SyncColumnWidthArrayFromIds()
    {
        if (_document == null) return;
        int cols = _document.ColumnCount;
        if (_columnWidths.Length != cols) _columnWidths = new double[cols];

        for (int c = 0; c < cols; c++)
        {
            int colId = _document.GetColumnId(c);
            if (!_widthByColumnId.TryGetValue(colId, out double w))
            {
                w = 140.0;
                _widthByColumnId[colId] = w;
            }
            _columnWidths[c] = w;
        }
        RecalculateTotalColumnsWidth();
    }

    private void SetColumnWidth(int colIndex, double newWidth)
    {
        if (_document == null || colIndex < 0 || colIndex >= _columnWidths.Length) return;
        _columnWidths[colIndex] = newWidth;
        int colId = _document.GetColumnId(colIndex);
        if (colId >= 0) _widthByColumnId[colId] = newWidth;
        RecalculateTotalColumnsWidth();
    }

    private void RecalculateTotalColumnsWidth()
    {
        double sum = 0;
        for (int i = 0; i < _columnWidths.Length; i++) sum += _columnWidths[i];
        _totalColumnsWidth = sum;
    }

    private double GetColumnStartX(int colIndex)
    {
        double x = 0;
        int limit = Math.Min(colIndex, _columnWidths.Length);
        for (int i = 0; i < limit; i++) x += _columnWidths[i];
        return x;
    }

    private void AutoFitColumnToViewport(int colIndex)
    {
        if (_document == null || _view == null || colIndex < 0 || colIndex >= _columnWidths.Length) return;
        string header = _document.GetColumnHeader(colIndex);
        double best = Math.Max(80, header.Length * 8.5 + 48);

        int cap = VisibleRowCapacity + 2;
        long endRow = Math.Min(EffectiveRowCount, _topRow + cap);
        for (long r = _topRow; r < endRow; r++)
        {
            string val = _view.GetCell(r, colIndex);
            double w = Math.Min(120, val.Length) * 8.0 + 26;
            if (w > best) best = Math.Min(600, w);
        }

        SetColumnWidth(colIndex, best);
        UpdateScrollBars();
        _surface.InvalidateVisual();
    }

    private void UpdateScrollBars()
    {
        if (_document == null)
        {
            _vScroll.Maximum = 0;
            _hScroll.Maximum = 0;
            return;
        }

        int visibleRows = VisibleRowCapacity;
        long maxTopRow = Math.Max(0, EffectiveRowCount - visibleRows);
        _vScroll.LargeChange = Math.Max(1, visibleRows);
        _vScroll.ViewportSize = Math.Max(1, visibleRows);
        _vScroll.Maximum = maxTopRow;
        if (_topRow > maxTopRow) _topRow = maxTopRow;
        _vScroll.Value = _topRow;

        double gutter = ComputeGutterWidth();
        double viewportW = Math.Max(0, _surface.Bounds.Width - gutter);
        double maxH = Math.Max(0, _totalColumnsWidth - viewportW + 40);
        _hScroll.LargeChange = Math.Max(40, viewportW * 0.8);
        _hScroll.ViewportSize = Math.Max(40, viewportW);
        _hScroll.Maximum = maxH;
        if (_horizontalOffset > maxH) _horizontalOffset = maxH;
        _hScroll.Value = _horizontalOffset;
    }

    private int HitTestHeaderResizeDivider(Point pt, double gutterWidth)
    {
        if (pt.Y > HeaderHeight || pt.X <= gutterWidth) return -1;
        double x = gutterWidth - _horizontalOffset;
        for (int c = 0; c < _columnWidths.Length; c++)
        {
            x += _columnWidths[c];
            if (Math.Abs(pt.X - x) <= 5.0) return c;
            if (x > pt.X + 10) break;
        }
        return -1;
    }

    private int HitTestColumnAtX(double x, double gutterWidth)
    {
        if (_columnWidths.Length == 0) return -1;
        double target = x - gutterWidth + _horizontalOffset;
        if (target < 0) return 0;

        double acc = 0;
        for (int c = 0; c < _columnWidths.Length; c++)
        {
            acc += _columnWidths[c];
            if (target < acc) return c;
        }
        return _columnWidths.Length - 1;
    }

    private int ComputeDropSlotAtX(double x, double gutterWidth)
    {
        double target = x - gutterWidth + _horizontalOffset;
        if (target <= 0) return 0;

        double acc = 0;
        for (int c = 0; c < _columnWidths.Length; c++)
        {
            double mid = acc + _columnWidths[c] * 0.5;
            if (target < mid) return c;
            acc += _columnWidths[c];
        }
        return _columnWidths.Length;
    }

    private long HitTestRowAtY(double y)
    {
        if (_document == null || EffectiveRowCount == 0) return 0;
        long offset = (long)Math.Floor((y - TopChromeHeight) / RowHeight);
        return Math.Clamp(_topRow + offset, 0, EffectiveRowCount - 1);
    }

    // ===================== INNER RENDERING SURFACE =====================

    private sealed class CsvViewportSurface : Control
    {
        private readonly VirtualizedCsvGrid _owner;

        private static readonly Typeface CellTypeface = new(FontFamily.Default, FontStyle.Normal, FontWeight.Normal);
        private static readonly Typeface HeaderTypeface = new(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold);
        private static readonly Typeface MonoTypeface = new(new FontFamily("Menlo, SF Mono, Consolas, monospace"), FontStyle.Normal, FontWeight.Normal);

        private static readonly IBrush BgEvenBrush = Brush.Parse("#0B1120");
        private static readonly IBrush BgOddBrush = Brush.Parse("#0F172A");
        private static readonly IBrush HeaderBgBrush = Brush.Parse("#162036");
        private static readonly IBrush FilterBgBrush = Brush.Parse("#0E1628");
        private static readonly IBrush FilterActiveBgBrush = Brush.Parse("#064E3B");
        private static readonly IBrush GutterBgBrush = Brush.Parse("#11192B");
        private static readonly IBrush GutterActiveBgBrush = Brush.Parse("#0C4A6E");
        private static readonly IBrush SelectionFillBrush = new SolidColorBrush(Color.FromArgb(85, 14, 165, 233));
        private static readonly IBrush ActiveCellFillBrush = new SolidColorBrush(Color.FromArgb(40, 56, 189, 248));
        private static readonly IBrush DragSourceHeaderBrush = new SolidColorBrush(Color.FromArgb(120, 2, 132, 199));
        private static readonly IBrush GhostPillBgBrush = new SolidColorBrush(Color.FromArgb(230, 15, 23, 42));
        private static readonly IBrush TextCellBrush = Brush.Parse("#F1F5F9");
        private static readonly IBrush TextHeaderBrush = Brush.Parse("#E2E8F0");
        private static readonly IBrush TextMutedBrush = Brush.Parse("#64748B");
        private static readonly IBrush BadgeBrush = Brush.Parse("#38BDF8");
        private static readonly IBrush FilterTextBrush = Brush.Parse("#34D399");

        private static readonly IPen GridLinePen = new Pen(Brush.Parse("#1E293B"), 1.0);
        private static readonly IPen HeaderBorderPen = new Pen(Brush.Parse("#334155"), 1.0);
        private static readonly IPen ActiveBorderPen = new Pen(Brush.Parse("#38BDF8"), 2.0);
        private static readonly IPen SelectionBorderPen = new Pen(Brush.Parse("#0EA5E9"), 1.2);
        private static readonly IPen DropIndicatorPen = new Pen(Brush.Parse("#38BDF8"), 3.0);

        private static readonly Cursor ResizeCursor = new(StandardCursorType.SizeWestEast);
        private static readonly Cursor DragColCursor = new(StandardCursorType.DragMove);
        private static readonly Cursor HandCursor = new(StandardCursorType.Hand);

        public CsvViewportSurface(VirtualizedCsvGrid owner)
        {
            _owner = owner;
            ClipToBounds = true;
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            Point pt = e.GetPosition(this);
            PointerPointProperties props = e.GetCurrentPoint(this).Properties;
            double gutterW = _owner.ComputeGutterWidth();

            if (_owner._isEditingInline) _owner.CommitInlineEdit();
            if (_owner._isEditingFilter) _owner.CommitFilterEdit();
            _owner.Focus();

            if (_owner._document == null) return;

            if (props.IsRightButtonPressed)
            {
                if (pt.Y <= HeaderHeight && pt.X > gutterW)
                {
                    int col = _owner.HitTestColumnAtX(pt.X, gutterW);
                    if (col >= 0)
                    {
                        _owner._activeCol = col;
                        _owner._anchorCol = col;
                        InvalidateVisual();
                        _owner.RaiseActiveCellChanged();
                    }
                    return;
                }

                if (_owner.EffectiveRowCount > 0 && pt.Y > _owner.TopChromeHeight && pt.X > gutterW)
                {
                    long row = _owner.HitTestRowAtY(pt.Y);
                    int col = _owner.HitTestColumnAtX(pt.X, gutterW);
                    var (minR, maxR, minC, maxC) = _owner.SelectionViewRange;
                    if (row < minR || row > maxR || col < minC || col > maxC)
                    {
                        _owner._activeRow = row;
                        _owner._activeCol = col;
                        _owner._anchorRow = row;
                        _owner._anchorCol = col;
                        InvalidateVisual();
                        _owner.RaiseActiveCellChanged();
                    }
                }
                return;
            }

            if (!props.IsLeftButtonPressed) return;

            int dividerCol = _owner.HitTestHeaderResizeDivider(pt, gutterW);
            if (dividerCol >= 0)
            {
                if (e.ClickCount == 2)
                {
                    _owner.AutoFitColumnToViewport(dividerCol);
                    e.Handled = true;
                    return;
                }

                _owner._resizingColIndex = dividerCol;
                _owner._resizeStartX = pt.X;
                _owner._resizeStartWidth = _owner._columnWidths[dividerCol];
                e.Pointer.Capture(this);
                e.Handled = true;
                return;
            }

            // Column Header: Drag-to-Reorder, Click-to-Sort (Shift+Click Multi-Sort), or Double-Click Rename
            if (pt.Y <= HeaderHeight && pt.X > gutterW)
            {
                int col = _owner.HitTestColumnAtX(pt.X, gutterW);
                if (col >= 0 && col < _owner._document.ColumnCount)
                {
                    if (e.ClickCount == 2)
                    {
                        _owner._headerPressCol = -1;
                        _owner.ColumnHeaderDoubleClicked?.Invoke(_owner, col);
                        e.Handled = true;
                        return;
                    }

                    _owner._headerPressCol = col;
                    _owner._headerPressPoint = pt;
                    _owner._headerDragCurrentPoint = pt;
                    _owner._isDraggingColumn = false;
                    _owner._columnDropSlot = col;
                    e.Pointer.Capture(this);
                }
                e.Handled = true;
                return;
            }

            // Inline Filter Row Click
            if (_owner._showFilterRow && pt.Y > HeaderHeight && pt.Y <= _owner.TopChromeHeight && pt.X > gutterW)
            {
                int col = _owner.HitTestColumnAtX(pt.X, gutterW);
                if (col >= 0 && col < _owner._document.ColumnCount && _owner._view != null)
                {
                    string curFilter = _owner._view.GetColumnFilter(col);
                    double colRight = gutterW + _owner.GetColumnStartX(col) + _owner._columnWidths[col] - _owner._horizontalOffset;
                    if (!string.IsNullOrEmpty(curFilter) && pt.X >= colRight - 22 && pt.X <= colRight)
                    {
                        _owner.ColumnFilterSubmitted?.Invoke(_owner, (col, string.Empty));
                    }
                    else
                    {
                        _owner.BeginFilterEdit(col);
                    }
                }
                e.Handled = true;
                return;
            }

            if (_owner.EffectiveRowCount == 0 || _owner._document.ColumnCount == 0) return;

            if (pt.X <= gutterW && pt.Y > _owner.TopChromeHeight)
            {
                long row = _owner.HitTestRowAtY(pt.Y);
                bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
                if (!shift) _owner._anchorRow = row;
                _owner._anchorCol = 0;
                _owner._activeRow = row;
                _owner._activeCol = _owner._document.ColumnCount - 1;
                _owner._isSelectingRows = true;
                e.Pointer.Capture(this);
                InvalidateVisual();
                _owner.RaiseActiveCellChanged();
                e.Handled = true;
                return;
            }

            if (pt.Y > _owner.TopChromeHeight && pt.X > gutterW)
            {
                long row = _owner.HitTestRowAtY(pt.Y);
                int col = _owner.HitTestColumnAtX(pt.X, gutterW);
                if (col < 0) return;

                bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
                _owner._activeRow = row;
                _owner._activeCol = col;
                if (!shift)
                {
                    _owner._anchorRow = row;
                    _owner._anchorCol = col;
                }

                InvalidateVisual();
                _owner.RaiseActiveCellChanged();

                if (e.ClickCount == 2)
                {
                    _owner.BeginInlineEdit();
                }
                else
                {
                    _owner._isSelectingCells = true;
                    e.Pointer.Capture(this);
                }
                e.Handled = true;
            }
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            Point pt = e.GetPosition(this);
            double gutterW = _owner.ComputeGutterWidth();

            if (_owner._resizingColIndex >= 0)
            {
                double delta = pt.X - _owner._resizeStartX;
                _owner.SetColumnWidth(_owner._resizingColIndex, Math.Max(56, _owner._resizeStartWidth + delta));
                _owner.UpdateScrollBars();
                _owner.RepositionOverlays();
                InvalidateVisual();
                return;
            }

            if (_owner._headerPressCol >= 0 && _owner._document != null)
            {
                _owner._headerDragCurrentPoint = pt;
                if (!_owner._isDraggingColumn && Math.Abs(pt.X - _owner._headerPressPoint.X) > 6.0)
                {
                    _owner._isDraggingColumn = true;
                    Cursor = DragColCursor;
                }

                if (_owner._isDraggingColumn)
                {
                    _owner._columnDropSlot = _owner.ComputeDropSlotAtX(pt.X, gutterW);
                    InvalidateVisual();
                }
                return;
            }

            if (_owner._isSelectingRows && _owner._document != null && _owner.EffectiveRowCount > 0)
            {
                long row = _owner.HitTestRowAtY(pt.Y);
                if (row != _owner._activeRow)
                {
                    _owner._activeRow = row;
                    _owner._activeCol = _owner._document.ColumnCount - 1;
                    InvalidateVisual();
                    _owner.RaiseActiveCellChanged();
                }
                return;
            }

            if (_owner._isSelectingCells && _owner._document != null && _owner.EffectiveRowCount > 0)
            {
                long row = _owner.HitTestRowAtY(pt.Y);
                int col = _owner.HitTestColumnAtX(Math.Max(gutterW + 1, pt.X), gutterW);
                if (row != _owner._activeRow || col != _owner._activeCol)
                {
                    _owner._activeRow = row;
                    _owner._activeCol = col;
                    InvalidateVisual();
                    _owner.RaiseActiveCellChanged();
                }
                return;
            }

            int hoverDivider = _owner.HitTestHeaderResizeDivider(pt, gutterW);
            Cursor = hoverDivider >= 0 ? ResizeCursor
                : (pt.Y <= HeaderHeight && pt.X > gutterW ? HandCursor : Cursor.Default);
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);

            if (_owner._headerPressCol >= 0)
            {
                int pressedCol = _owner._headerPressCol;
                bool wasDragging = _owner._isDraggingColumn;
                int dropSlot = _owner._columnDropSlot;

                _owner._headerPressCol = -1;
                _owner._isDraggingColumn = false;
                _owner._columnDropSlot = -1;
                Cursor = Cursor.Default;
                e.Pointer.Capture(null);
                InvalidateVisual();

                if (wasDragging && _owner._document != null)
                {
                    int targetIdx = dropSlot > pressedCol ? dropSlot - 1 : dropSlot;
                    targetIdx = Math.Clamp(targetIdx, 0, _owner._document.ColumnCount - 1);
                    if (targetIdx != pressedCol)
                    {
                        _owner.ColumnReorderRequested?.Invoke(_owner, (pressedCol, targetIdx));
                    }
                }
                else if (!wasDragging)
                {
                    if (e.KeyModifiers.HasFlag(KeyModifiers.Alt))
                    {
                        _owner.SelectEntireColumn(pressedCol);
                    }
                    else
                    {
                        bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
                        _owner.ColumnSortRequested?.Invoke(_owner, (pressedCol, shift));
                    }
                }
                return;
            }

            if (_owner._resizingColIndex >= 0 || _owner._isSelectingCells || _owner._isSelectingRows)
            {
                _owner._resizingColIndex = -1;
                _owner._isSelectingCells = false;
                _owner._isSelectingRows = false;
                e.Pointer.Capture(null);
            }
        }

        public override void Render(DrawingContext dc)
        {
            double width = Bounds.Width;
            double height = Bounds.Height;
            if (width <= 0 || height <= 0) return;

            dc.DrawRectangle(BgEvenBrush, null, new Rect(0, 0, width, height));

            CsvDocument? doc = _owner._document;
            CsvDataView? view = _owner._view;
            if (doc == null || view == null) return;

            double gutterW = _owner.ComputeGutterWidth();
            double topChrome = _owner.TopChromeHeight;
            long totalRows = _owner.EffectiveRowCount;
            int totalCols = doc.ColumnCount;
            _owner.SyncColumnWidthArrayFromIds();

            int firstVisCol = 0;
            double colStartOffset = 0;
            for (int c = 0; c < totalCols; c++)
            {
                double cw = _owner._columnWidths[c];
                if (colStartOffset + cw >= _owner._horizontalOffset)
                {
                    firstVisCol = c;
                    break;
                }
                colStartOffset += cw;
            }

            var (selMinR, selMaxR, selMinC, selMaxC) = _owner.SelectionViewRange;
            int maxVisRows = (int)Math.Ceiling((height - topChrome) / RowHeight) + 1;
            long endRow = Math.Min(totalRows, _owner._topRow + Math.Max(0, maxVisRows));

            using (dc.PushClip(new Rect(gutterW, topChrome, Math.Max(0, width - gutterW), Math.Max(0, height - topChrome))))
            {
                for (long r = _owner._topRow; r < endRow; r++)
                {
                    double y = topChrome + (r - _owner._topRow) * RowHeight;
                    IBrush rowBg = (r & 1) == 0 ? BgEvenBrush : BgOddBrush;
                    dc.DrawRectangle(rowBg, null, new Rect(gutterW, y, width - gutterW, RowHeight));

                    string[] cells = view.GetRowCells(r);
                    double x = gutterW + colStartOffset - _owner._horizontalOffset;

                    for (int c = firstVisCol; c < totalCols && x < width; c++)
                    {
                        double cw = _owner._columnWidths[c];
                        var cellRect = new Rect(x, y, cw, RowHeight);

                        bool inSelection = r >= selMinR && r <= selMaxR && c >= selMinC && c <= selMaxC;
                        bool isActive = r == _owner._activeRow && c == _owner._activeCol;

                        if (inSelection)
                        {
                            dc.DrawRectangle(isActive ? ActiveCellFillBrush : SelectionFillBrush, null, cellRect);
                        }

                        if (c < cells.Length && !string.IsNullOrEmpty(cells[c]))
                        {
                            string display = PrepareSingleLinePreview(cells[c]);
                            var ft = new FormattedText(
                                display,
                                CultureInfo.InvariantCulture,
                                FlowDirection.LeftToRight,
                                CellTypeface,
                                13.0,
                                TextCellBrush)
                            {
                                MaxTextWidth = Math.Max(4, cw - 12),
                                MaxTextHeight = RowHeight - 4,
                                MaxLineCount = 1,
                                Trimming = TextTrimming.CharacterEllipsis
                            };
                            dc.DrawText(ft, new Point(x + 6, y + 5));
                        }

                        dc.DrawLine(GridLinePen, new Point(x + cw, y), new Point(x + cw, y + RowHeight));
                        x += cw;
                    }

                    dc.DrawLine(GridLinePen, new Point(gutterW, y + RowHeight), new Point(width, y + RowHeight));
                }

                if (totalRows > 0 && totalCols > 0)
                {
                    DrawSelectionOverlay(dc, gutterW, topChrome, selMinR, selMaxR, selMinC, selMaxC);
                }
            }

            // Sticky Headers
            dc.DrawRectangle(HeaderBgBrush, null, new Rect(0, 0, width, HeaderHeight));
            string[] headers = doc.GetColumnHeaders();
            using (dc.PushClip(new Rect(gutterW, 0, Math.Max(0, width - gutterW), HeaderHeight)))
            {
                double hx = gutterW + colStartOffset - _owner._horizontalOffset;
                for (int c = firstVisCol; c < totalCols && hx < width; c++)
                {
                    double cw = _owner._columnWidths[c];
                    bool colSelected = c >= selMinC && c <= selMaxC && totalRows > 0;
                    bool isDragSource = _owner._isDraggingColumn && _owner._headerPressCol == c;

                    if (isDragSource)
                        dc.DrawRectangle(DragSourceHeaderBrush, null, new Rect(hx, 0, cw, HeaderHeight));
                    else if (colSelected)
                        dc.DrawRectangle(GutterActiveBgBrush, null, new Rect(hx, 0, cw, HeaderHeight));

                    string colLetter = CsvDialect.GetExcelColumnName(c);
                    string title = c < headers.Length ? headers[c] : colLetter;
                    string fullHeader = doc.HasHeaderRow && !string.Equals(title, colLetter, StringComparison.Ordinal)
                        ? title
                        : colLetter;

                    var sortBadge = view.GetColumnSortBadge(c);
                    bool hasColFilter = !string.IsNullOrEmpty(view.GetColumnFilter(c));
                    string badgeStr = "";
                    if (sortBadge.HasValue)
                    {
                        string arrow = sortBadge.Value.Direction == SortDirection.Ascending ? "▲" : "▼";
                        badgeStr = view.SortCriteria.Count > 1 ? $"{arrow}{sortBadge.Value.Priority1Based}" : arrow;
                    }
                    if (hasColFilter)
                    {
                        badgeStr = string.IsNullOrEmpty(badgeStr) ? "⧩" : $"⧩ {badgeStr}";
                    }

                    double badgeReserved = 0;
                    if (!string.IsNullOrEmpty(badgeStr))
                    {
                        var bFt = new FormattedText(
                            badgeStr,
                            CultureInfo.InvariantCulture,
                            FlowDirection.LeftToRight,
                            HeaderTypeface,
                            11.5,
                            hasColFilter && !sortBadge.HasValue ? FilterTextBrush : BadgeBrush);
                        badgeReserved = bFt.Width + 10;
                        if (cw > badgeReserved + 24)
                        {
                            dc.DrawText(bFt, new Point(hx + cw - bFt.Width - 7, 8));
                        }
                    }

                    var hText = new FormattedText(
                        fullHeader,
                        CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight,
                        HeaderTypeface,
                        12.5,
                        colSelected ? BadgeBrush : TextHeaderBrush)
                    {
                        MaxTextWidth = Math.Max(4, cw - 14 - badgeReserved),
                        MaxLineCount = 1,
                        Trimming = TextTrimming.CharacterEllipsis
                    };

                    dc.DrawText(hText, new Point(hx + 7, 7));
                    dc.DrawLine(HeaderBorderPen, new Point(hx + cw, 0), new Point(hx + cw, HeaderHeight));
                    hx += cw;
                }
            }

            // Inline Filter Row
            if (_owner._showFilterRow)
            {
                dc.DrawRectangle(FilterBgBrush, null, new Rect(0, HeaderHeight, width, FilterRowHeight));
                using (dc.PushClip(new Rect(gutterW, HeaderHeight, Math.Max(0, width - gutterW), FilterRowHeight)))
                {
                    double fx = gutterW + colStartOffset - _owner._horizontalOffset;
                    for (int c = firstVisCol; c < totalCols && fx < width; c++)
                    {
                        double cw = _owner._columnWidths[c];
                        string fExpr = view.GetColumnFilter(c);
                        bool active = !string.IsNullOrEmpty(fExpr);

                        if (active)
                        {
                            dc.DrawRectangle(FilterActiveBgBrush, null, new Rect(fx + 1, HeaderHeight + 1, Math.Max(0, cw - 2), FilterRowHeight - 2));
                        }

                        string display = active ? fExpr : "Filter...";
                        var fFt = new FormattedText(
                            display,
                            CultureInfo.InvariantCulture,
                            FlowDirection.LeftToRight,
                            CellTypeface,
                            11.5,
                            active ? FilterTextBrush : TextMutedBrush)
                        {
                            MaxTextWidth = Math.Max(4, cw - (active ? 26 : 12)),
                            MaxLineCount = 1,
                            Trimming = TextTrimming.CharacterEllipsis
                        };
                        dc.DrawText(fFt, new Point(fx + 6, HeaderHeight + 6));

                        if (active && cw > 34)
                        {
                            var xFt = new FormattedText("✕", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, HeaderTypeface, 11, FilterTextBrush);
                            dc.DrawText(xFt, new Point(fx + cw - 16, HeaderHeight + 6));
                        }

                        dc.DrawLine(HeaderBorderPen, new Point(fx + cw, HeaderHeight), new Point(fx + cw, topChrome));
                        fx += cw;
                    }
                }

                var filterIcon = new FormattedText("⧩", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, HeaderTypeface, 12, FilterTextBrush);
                dc.DrawText(filterIcon, new Point(Math.Max(6, (gutterW - filterIcon.Width) * 0.5), HeaderHeight + 6));
            }

            // Sticky Row Gutter
            dc.DrawRectangle(GutterBgBrush, null, new Rect(0, topChrome, gutterW, Math.Max(0, height - topChrome)));
            bool isProjected = !view.IsIdentityView;
            using (dc.PushClip(new Rect(0, topChrome, gutterW, Math.Max(0, height - topChrome))))
            {
                for (long r = _owner._topRow; r < endRow; r++)
                {
                    double y = topChrome + (r - _owner._topRow) * RowHeight;
                    bool rowSelected = r >= selMinR && r <= selMaxR;
                    if (rowSelected)
                    {
                        dc.DrawRectangle(GutterActiveBgBrush, null, new Rect(0, y, gutterW, RowHeight));
                    }

                    long trueDataRow = view.ViewRowToDataRow(r);
                    string numStr = (trueDataRow + 1).ToString("N0", CultureInfo.InvariantCulture);
                    IBrush numBrush = rowSelected ? BadgeBrush : (isProjected ? FilterTextBrush : TextMutedBrush);

                    var rText = new FormattedText(
                        numStr,
                        CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight,
                        MonoTypeface,
                        11.5,
                        numBrush);

                    double tx = Math.Max(4, gutterW - rText.Width - 8);
                    dc.DrawText(rText, new Point(tx, y + 6));
                    dc.DrawLine(GridLinePen, new Point(0, y + RowHeight), new Point(gutterW, y + RowHeight));
                }
            }

            dc.DrawRectangle(HeaderBgBrush, null, new Rect(0, 0, gutterW, HeaderHeight));
            dc.DrawLine(HeaderBorderPen, new Point(gutterW, 0), new Point(gutterW, height));
            dc.DrawLine(HeaderBorderPen, new Point(0, HeaderHeight), new Point(width, HeaderHeight));
            if (_owner._showFilterRow)
            {
                dc.DrawLine(HeaderBorderPen, new Point(0, topChrome), new Point(width, topChrome));
            }

            // Drag-and-Drop Visual Drop Indicator & Floating Ghost Header
            if (_owner._isDraggingColumn && _owner._headerPressCol >= 0 && _owner._columnDropSlot >= 0)
            {
                double dropX = gutterW + _owner.GetColumnStartX(_owner._columnDropSlot) - _owner._horizontalOffset;
                dropX = Math.Clamp(dropX, gutterW + 1, width - 2);
                dc.DrawLine(DropIndicatorPen, new Point(dropX, 0), new Point(dropX, Math.Min(height, 260)));

                string draggedName = _owner._headerPressCol < headers.Length
                    ? headers[_owner._headerPressCol]
                    : CsvDialect.GetExcelColumnName(_owner._headerPressCol);

                var ghostFt = new FormattedText(
                    $"⇄  {draggedName}",
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    HeaderTypeface,
                    12.5,
                    BadgeBrush);

                double pillW = ghostFt.Width + 20;
                double pillH = 26;
                double px = Math.Clamp(_owner._headerDragCurrentPoint.X - pillW * 0.5, gutterW, Math.Max(gutterW, width - pillW));
                var pillRect = new Rect(px, 3, pillW, pillH);
                dc.DrawRectangle(GhostPillBgBrush, ActiveBorderPen, pillRect, 5, 5);
                dc.DrawText(ghostFt, new Point(px + 10, 7));
            }
        }

        private void DrawSelectionOverlay(DrawingContext dc, double gutterW, double topChrome, long minR, long maxR, int minC, int maxC)
        {
            if (minR != maxR || minC != maxC)
            {
                double left = gutterW + _owner.GetColumnStartX(minC) - _owner._horizontalOffset;
                double right = gutterW + _owner.GetColumnStartX(maxC) + _owner._columnWidths[maxC] - _owner._horizontalOffset;
                double top = topChrome + (minR - _owner._topRow) * RowHeight;
                double bottom = topChrome + (maxR - _owner._topRow + 1) * RowHeight;

                double clampedTop = Math.Max(topChrome - 2, top);
                double clampedBottom = Math.Min(Bounds.Height + 2, bottom);
                if (clampedBottom > clampedTop && right > gutterW && left < Bounds.Width)
                {
                    dc.DrawRectangle(null, SelectionBorderPen, new Rect(new Point(left, clampedTop), new Point(right, clampedBottom)));
                }
            }

            if (_owner._activeRow >= _owner._topRow &&
                _owner._activeRow <= _owner._topRow + _owner.VisibleRowCapacity + 1 &&
                _owner._activeCol < _owner._columnWidths.Length)
            {
                double ax = gutterW + _owner.GetColumnStartX(_owner._activeCol) - _owner._horizontalOffset;
                double aw = _owner._columnWidths[_owner._activeCol];
                double ay = topChrome + (_owner._activeRow - _owner._topRow) * RowHeight;
                dc.DrawRectangle(null, ActiveBorderPen, new Rect(ax + 1, ay + 1, Math.Max(2, aw - 2), RowHeight - 2));
            }
        }

        private static string PrepareSingleLinePreview(string raw)
        {
            const int MaxPreviewChars = 160;
            bool truncated = raw.Length > MaxPreviewChars;
            ReadOnlySpan<char> slice = truncated ? raw.AsSpan(0, MaxPreviewChars) : raw.AsSpan();

            if (slice.IndexOfAny('\r', '\n', '\t') < 0)
            {
                return truncated ? string.Concat(slice, "…") : raw;
            }

            var sb = new StringBuilder(slice.Length + 2);
            for (int i = 0; i < slice.Length; i++)
            {
                char ch = slice[i];
                if (ch == '\r')
                {
                    if (i + 1 < slice.Length && slice[i + 1] == '\n') i++;
                    sb.Append(" ↵ ");
                }
                else if (ch == '\n') sb.Append(" ↵ ");
                else if (ch == '\t') sb.Append(" → ");
                else sb.Append(ch);
            }
            if (truncated) sb.Append('…');
            return sb.ToString();
        }
    }
}
