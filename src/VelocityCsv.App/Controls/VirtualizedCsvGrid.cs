using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using VelocityCsv.Core;

namespace VelocityCsv.App.Controls;

public sealed class ActiveCellChangedEventArgs(long viewRow, long dataRow, int column, string cellText, string columnHeader) : EventArgs
{
    public long ViewRow { get; } = viewRow;
    public long DataRow { get; } = dataRow;
    public int Column { get; } = column;
    public string CellText { get; } = cellText;
    public string ColumnHeader { get; } = columnHeader;
}

/// <summary>
/// High-FPS 64-bit virtualized CSV grid supporting 100M+ rows, CsvDataView filtering &amp; multi-column sorting,
/// drag-and-drop column header reordering, and synchronized inline column filter bar.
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

    private long _activeRow; // ViewRow coordinate
    private int _activeCol;
    private long _anchorRow;
    private int _anchorCol;

    private bool _isSelectingCells;
    private bool _isSelectingRows;
    private int _resizingColIndex = -1;
    private double _resizeStartX;
    private double _resizeStartWidth;

    // Column Header Drag-and-Drop Reorder state
    private int _headerPressCol = -1;
    private Point _headerPressPoint;
    private Point _headerDragCurrentPoint;
    private bool _isDraggingColumn;
    private int _columnDropSlot = -1; // 0 .. ColumnCount

    // Inline Cell Editor state
    private bool _isEditingInline;
    private long _editingViewRow;
    private int _editingCol;

    // Inline Filter Bar state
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
        Background = new SolidColorBrush(Color.FromRgb(11, 17, 32));
        Focusable = true;
        FocusVisualStyle = null;

        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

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
            Visibility = Visibility.Collapsed,
            Background = new SolidColorBrush(Color.FromRgb(15, 23, 42)),
            Foreground = new SolidColorBrush(Color.FromRgb(248, 250, 252)),
            CaretBrush = new SolidColorBrush(Color.FromRgb(56, 189, 248)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(56, 189, 248)),
            BorderThickness = new Thickness(2),
            Padding = new Thickness(5, 2, 5, 2),
            FontFamily = new FontFamily("Cascadia Mono, Consolas, Segoe UI"),
            FontSize = 13,
            AcceptsReturn = false
        };
        _inlineEditor.PreviewKeyDown += InlineEditor_PreviewKeyDown;
        _inlineEditor.LostKeyboardFocus += (_, _) => { if (_isEditingInline) CommitInlineEdit(); };
        _editorLayer.Children.Add(_inlineEditor);

        _filterEditor = new TextBox
        {
            Visibility = Visibility.Collapsed,
            Background = new SolidColorBrush(Color.FromRgb(11, 17, 32)),
            Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153)),
            CaretBrush = new SolidColorBrush(Color.FromRgb(56, 189, 248)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(52, 211, 153)),
            BorderThickness = new Thickness(1.5),
            Padding = new Thickness(5, 2, 5, 2),
            FontFamily = new FontFamily("Cascadia Mono, Consolas, Segoe UI"),
            FontSize = 12,
            AcceptsReturn = false
        };
        _filterEditor.PreviewKeyDown += FilterEditor_PreviewKeyDown;
        _filterEditor.LostKeyboardFocus += (_, _) => { if (_isEditingFilter) CommitFilterEdit(); };
        _editorLayer.Children.Add(_filterEditor);

        _vScroll = new ScrollBar
        {
            Orientation = Orientation.Vertical,
            Width = 14,
            Minimum = 0,
            SmallChange = 1,
            LargeChange = 25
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
            LargeChange = 240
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

        var corner = new Border { Background = new SolidColorBrush(Color.FromRgb(19, 28, 49)) };
        SetRow(corner, 1);
        SetColumn(corner, 1);
        Children.Add(corner);

        SizeChanged += (_, _) =>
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

    /// <summary>
    /// Navigates to an underlying DataRow (locating its projected ViewRow when filtered or sorted).
    /// Returns false if that DataRow is currently hidden by an active filter.
    /// </summary>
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
        _inlineEditor.Visibility = Visibility.Visible;
        RepositionOverlays();

        _inlineEditor.Focus();
        if (initialOverrideText != null)
            _inlineEditor.CaretIndex = _inlineEditor.Text.Length;
        else
            _inlineEditor.SelectAll();
    }

    public void CommitInlineEdit()
    {
        if (!_isEditingInline) return;

        _isEditingInline = false;
        string newText = _inlineEditor.Text;
        _inlineEditor.Visibility = Visibility.Collapsed;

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
        _inlineEditor.Visibility = Visibility.Collapsed;
        Focus();
        _surface.InvalidateVisual();
    }

    public void BeginFilterEdit(int column)
    {
        if (_document == null || _view == null || column < 0 || column >= _document.ColumnCount) return;

        CommitInlineEdit();
        if (!_showFilterRow)
        {
            ShowFilterRow = true;
        }

        _isEditingFilter = true;
        _editingFilterCol = column;
        _filterEditor.Text = _view.GetColumnFilter(column);
        _filterEditor.Visibility = Visibility.Visible;
        RepositionOverlays();
        _filterEditor.Focus();
        _filterEditor.SelectAll();
    }

    public void CommitFilterEdit()
    {
        if (!_isEditingFilter) return;
        _isEditingFilter = false;
        int col = _editingFilterCol;
        string expr = _filterEditor.Text.Trim();
        _filterEditor.Visibility = Visibility.Collapsed;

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
        _filterEditor.Visibility = Visibility.Collapsed;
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
                _inlineEditor.Visibility = Visibility.Collapsed;
            }
            else
            {
                double colLeft = GetColumnStartX(_editingCol) - _horizontalOffset + gutterWidth;
                double colWidth = _editingCol < _columnWidths.Length ? _columnWidths[_editingCol] : 130;
                double rowTop = TopChromeHeight + (_editingViewRow - _topRow) * RowHeight;

                if (colLeft + colWidth < gutterWidth || colLeft > _surface.ActualWidth)
                {
                    _inlineEditor.Visibility = Visibility.Collapsed;
                }
                else
                {
                    _inlineEditor.Visibility = Visibility.Visible;
                    double clippedLeft = Math.Max(gutterWidth, colLeft);
                    double clippedWidth = Math.Max(50, Math.Min(colWidth + (colLeft - clippedLeft), _surface.ActualWidth - clippedLeft));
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
            if (colLeft + colWidth < gutterWidth || colLeft > _surface.ActualWidth)
            {
                _filterEditor.Visibility = Visibility.Collapsed;
            }
            else
            {
                _filterEditor.Visibility = Visibility.Visible;
                double clippedLeft = Math.Max(gutterWidth, colLeft);
                double clippedWidth = Math.Max(46, Math.Min(colWidth + (colLeft - clippedLeft), _surface.ActualWidth - clippedLeft));
                Canvas.SetLeft(_filterEditor, clippedLeft + 1);
                Canvas.SetTop(_filterEditor, HeaderHeight + 1);
                _filterEditor.Width = Math.Max(30, clippedWidth - 2);
                _filterEditor.Height = FilterRowHeight - 2;
            }
        }
    }

    private void InlineEditor_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            CancelInlineEdit();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Alt) == ModifierKeys.Alt)
            {
                int caret = _inlineEditor.CaretIndex;
                _inlineEditor.Text = _inlineEditor.Text.Insert(caret, "\r\n");
                _inlineEditor.CaretIndex = caret + 2;
                e.Handled = true;
                return;
            }

            bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
            CommitInlineEdit();
            Focus();
            MoveActiveCell(shift ? -1 : 1, 0, extendSelection: false);
            e.Handled = true;
        }
        else if (e.Key == Key.Tab)
        {
            bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
            CommitInlineEdit();
            Focus();
            MoveTab(backward: shift);
            e.Handled = true;
        }
    }

    private void FilterEditor_PreviewKeyDown(object sender, KeyEventArgs e)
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
            bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
            int nextCol = Math.Clamp(_editingFilterCol + (shift ? -1 : 1), 0, _document.ColumnCount - 1);
            CommitFilterEdit();
            BeginFilterEdit(nextCol);
            e.Handled = true;
        }
    }

    // ===================== CLIPBOARD & SELECTION ACTIONS =====================

    public void CopySelectionToClipboard()
    {
        if (_document == null || _view == null || EffectiveRowCount == 0 || _document.ColumnCount == 0) return;

        var (minR, maxR, minC, maxC) = SelectionViewRange;
        long rowCount = maxR - minR + 1;
        if (rowCount > 200_000)
        {
            MessageBox.Show(
                $"Selection spans {rowCount:N0} rows. Please select up to 200,000 rows at a time for clipboard copy.",
                "Clipboard Limit",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        var tsvDialect = new CsvDialect { Delimiter = '\t', Quote = '"', NewLine = "\r\n" };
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

        if (minR == maxR && minC == maxC && sb.Length >= 2 && sb[^2] == '\r' && sb[^1] == '\n')
        {
            sb.Length -= 2;
        }

        try { Clipboard.SetText(sb.ToString()); } catch { }
    }

    public void PasteFromClipboard()
    {
        if (_document == null || _view == null || !Clipboard.ContainsText()) return;

        string text;
        try { text = Clipboard.GetText(); } catch { return; }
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

        int changed = _view.SetCellsBatch(edits, $"Paste ({edits.Count:N0} cells)");
        if (changed > 0)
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
        if (totalCells > 500_000)
        {
            MessageBox.Show("Selection exceeds 500,000 cells for single-step clear.", "Clear Selection", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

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

    // ===================== KEYBOARD & MOUSE INPUT =====================

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (_isEditingInline || _isEditingFilter)
        {
            base.OnPreviewKeyDown(e);
            return;
        }

        if (_document == null || EffectiveRowCount == 0 || _document.ColumnCount == 0)
        {
            base.OnPreviewKeyDown(e);
            return;
        }

        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;

        switch (e.Key)
        {
            case Key.Up:
                MoveActiveCell(ctrl ? -_activeRow : -1, 0, shift);
                e.Handled = true;
                break;
            case Key.Down:
                MoveActiveCell(ctrl ? (EffectiveRowCount - 1 - _activeRow) : 1, 0, shift);
                e.Handled = true;
                break;
            case Key.Left:
                MoveActiveCell(0, ctrl ? -_activeCol : -1, shift);
                e.Handled = true;
                break;
            case Key.Right:
                MoveActiveCell(0, ctrl ? (_document.ColumnCount - 1 - _activeCol) : 1, shift);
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
                SetActiveCell(ctrl ? 0 : _activeRow, 0, shift);
                e.Handled = true;
                break;
            case Key.End:
                SetActiveCell(ctrl ? EffectiveRowCount - 1 : _activeRow, _document.ColumnCount - 1, shift);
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
            case Key.C when ctrl:
                CopySelectionToClipboard();
                e.Handled = true;
                break;
            case Key.V when ctrl:
                PasteFromClipboard();
                e.Handled = true;
                break;
            case Key.A when ctrl:
                _anchorRow = 0;
                _anchorCol = 0;
                _activeRow = EffectiveRowCount - 1;
                _activeCol = _document.ColumnCount - 1;
                _surface.InvalidateVisual();
                e.Handled = true;
                break;
        }

        base.OnPreviewKeyDown(e);
    }

    protected override void OnTextInput(TextCompositionEventArgs e)
    {
        base.OnTextInput(e);
        if (_isEditingInline || _isEditingFilter || _document == null || string.IsNullOrEmpty(e.Text)) return;

        if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control ||
            (Keyboard.Modifiers & ModifierKeys.Alt) == ModifierKeys.Alt)
        {
            return;
        }

        char first = e.Text[0];
        if (!char.IsControl(first))
        {
            BeginInlineEdit(e.Text);
            e.Handled = true;
        }
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (_document == null || EffectiveRowCount == 0) return;

        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
        if (shift)
        {
            double deltaX = -e.Delta * 0.8;
            _hScroll.Value = Math.Clamp(_horizontalOffset + deltaX, 0, _hScroll.Maximum);
        }
        else
        {
            int lines = -e.Delta / 120 * 4;
            if (lines == 0) lines = e.Delta < 0 ? 1 : -1;
            long maxTop = Math.Max(0, EffectiveRowCount - Math.Max(1, VisibleRowCapacity));
            long nextTop = Math.Clamp(_topRow + lines, 0, maxTop);
            _topRow = nextTop;
            _vScroll.Value = nextTop;
            RepositionOverlays();
            _surface.InvalidateVisual();
        }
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
        double viewportW = Math.Max(60, _surface.ActualWidth - gutter);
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

    private int VisibleRowCapacity => Math.Max(1, (int)((_surface.ActualHeight - TopChromeHeight) / RowHeight));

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
        if (_columnWidths.Length != cols)
        {
            _columnWidths = new double[cols];
        }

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
        double viewportW = Math.Max(0, _surface.ActualWidth - gutter);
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

    private sealed class CsvViewportSurface : FrameworkElement
    {
        private readonly VirtualizedCsvGrid _owner;

        private static readonly Typeface CellTypeface = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        private static readonly Typeface HeaderTypeface = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        private static readonly Typeface MonoTypeface = new(new FontFamily("Consolas, Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

        private static readonly Brush BgEvenBrush = Freeze(new SolidColorBrush(Color.FromRgb(11, 17, 32)));
        private static readonly Brush BgOddBrush = Freeze(new SolidColorBrush(Color.FromRgb(15, 23, 42)));
        private static readonly Brush HeaderBgBrush = Freeze(new SolidColorBrush(Color.FromRgb(22, 32, 54)));
        private static readonly Brush FilterBgBrush = Freeze(new SolidColorBrush(Color.FromRgb(14, 22, 40)));
        private static readonly Brush FilterActiveBgBrush = Freeze(new SolidColorBrush(Color.FromRgb(6, 78, 59)));
        private static readonly Brush GutterBgBrush = Freeze(new SolidColorBrush(Color.FromRgb(17, 25, 43)));
        private static readonly Brush GutterActiveBgBrush = Freeze(new SolidColorBrush(Color.FromRgb(12, 74, 110)));
        private static readonly Brush SelectionFillBrush = Freeze(new SolidColorBrush(Color.FromArgb(85, 14, 165, 233)));
        private static readonly Brush ActiveCellFillBrush = Freeze(new SolidColorBrush(Color.FromArgb(40, 56, 189, 248)));
        private static readonly Brush DragSourceHeaderBrush = Freeze(new SolidColorBrush(Color.FromArgb(120, 2, 132, 199)));
        private static readonly Brush GhostPillBgBrush = Freeze(new SolidColorBrush(Color.FromArgb(230, 15, 23, 42)));
        private static readonly Brush TextCellBrush = Freeze(new SolidColorBrush(Color.FromRgb(241, 245, 249)));
        private static readonly Brush TextHeaderBrush = Freeze(new SolidColorBrush(Color.FromRgb(226, 232, 240)));
        private static readonly Brush TextMutedBrush = Freeze(new SolidColorBrush(Color.FromRgb(100, 116, 139)));
        private static readonly Brush BadgeBrush = Freeze(new SolidColorBrush(Color.FromRgb(56, 189, 248)));
        private static readonly Brush FilterTextBrush = Freeze(new SolidColorBrush(Color.FromRgb(52, 211, 153)));

        private static readonly Pen GridLinePen = FreezePen(new Pen(Freeze(new SolidColorBrush(Color.FromRgb(30, 41, 59))), 1.0));
        private static readonly Pen HeaderBorderPen = FreezePen(new Pen(Freeze(new SolidColorBrush(Color.FromRgb(51, 65, 85))), 1.0));
        private static readonly Pen ActiveBorderPen = FreezePen(new Pen(Freeze(new SolidColorBrush(Color.FromRgb(56, 189, 248))), 2.0));
        private static readonly Pen SelectionBorderPen = FreezePen(new Pen(Freeze(new SolidColorBrush(Color.FromRgb(14, 165, 233))), 1.2));
        private static readonly Pen DropIndicatorPen = FreezePen(new Pen(Freeze(new SolidColorBrush(Color.FromRgb(56, 189, 248))), 3.0));

        public CsvViewportSurface(VirtualizedCsvGrid owner)
        {
            _owner = owner;
            ClipToBounds = true;
        }

        private static Brush Freeze(SolidColorBrush b) { b.Freeze(); return b; }
        private static Pen FreezePen(Pen p) { p.Freeze(); return p; }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonDown(e);
            Point pt = e.GetPosition(this);
            double gutterW = _owner.ComputeGutterWidth();

            if (_owner._isEditingInline) _owner.CommitInlineEdit();
            if (_owner._isEditingFilter) _owner.CommitFilterEdit();
            _owner.Focus();

            if (_owner._document == null) return;

            // 1. Check column header resize divider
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
                CaptureMouse();
                e.Handled = true;
                return;
            }

            // 2. Column Header: Drag-to-Reorder, Click-to-Sort (Shift+Click Multi-Sort), or Double-Click Rename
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
                    CaptureMouse();
                }
                e.Handled = true;
                return;
            }

            // 3. Inline Filter Strip Click
            if (_owner._showFilterRow && pt.Y > HeaderHeight && pt.Y <= _owner.TopChromeHeight && pt.X > gutterW)
            {
                int col = _owner.HitTestColumnAtX(pt.X, gutterW);
                if (col >= 0 && col < _owner._document.ColumnCount && _owner._view != null)
                {
                    // Check if user clicked the '✕' clear button on the right side of an active filter cell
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

            // 4. Row gutter click -> select full row
            if (pt.X <= gutterW && pt.Y > _owner.TopChromeHeight)
            {
                long row = _owner.HitTestRowAtY(pt.Y);
                bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
                if (!shift) _owner._anchorRow = row;
                _owner._anchorCol = 0;
                _owner._activeRow = row;
                _owner._activeCol = _owner._document.ColumnCount - 1;
                _owner._isSelectingRows = true;
                CaptureMouse();
                InvalidateVisual();
                _owner.RaiseActiveCellChanged();
                e.Handled = true;
                return;
            }

            // 5. Cell grid click / double-click edit
            if (pt.Y > _owner.TopChromeHeight && pt.X > gutterW)
            {
                long row = _owner.HitTestRowAtY(pt.Y);
                int col = _owner.HitTestColumnAtX(pt.X, gutterW);
                if (col < 0) return;

                bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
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
                    CaptureMouse();
                }
                e.Handled = true;
            }
        }

        protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
        {
            base.OnMouseRightButtonDown(e);
            if (_owner._document == null || _owner.EffectiveRowCount == 0) return;

            Point pt = e.GetPosition(this);
            double gutterW = _owner.ComputeGutterWidth();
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

            if (pt.Y > _owner.TopChromeHeight && pt.X > gutterW)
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
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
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
                    Cursor = Cursors.SizeAll;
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
            Cursor = hoverDivider >= 0 ? Cursors.SizeWE
                : (pt.Y <= HeaderHeight && pt.X > gutterW ? Cursors.Hand : Cursors.Arrow);
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonUp(e);

            if (_owner._headerPressCol >= 0)
            {
                int pressedCol = _owner._headerPressCol;
                bool wasDragging = _owner._isDraggingColumn;
                int dropSlot = _owner._columnDropSlot;

                _owner._headerPressCol = -1;
                _owner._isDraggingColumn = false;
                _owner._columnDropSlot = -1;
                Cursor = Cursors.Arrow;
                ReleaseMouseCapture();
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
                    bool alt = (Keyboard.Modifiers & ModifierKeys.Alt) == ModifierKeys.Alt;
                    if (alt)
                    {
                        _owner.SelectEntireColumn(pressedCol);
                    }
                    else
                    {
                        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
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
                ReleaseMouseCapture();
            }
        }

        protected override void OnRender(DrawingContext dc)
        {
            double width = ActualWidth;
            double height = ActualHeight;
            if (width <= 0 || height <= 0) return;

            dc.DrawRectangle(BgEvenBrush, null, new Rect(0, 0, width, height));

            CsvDocument? doc = _owner._document;
            CsvDataView? view = _owner._view;
            if (doc == null || view == null) return;

            double ppd = VisualTreeHelper.GetDpi(this).PixelsPerDip;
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

            // 1. Render Visible Data Rows
            int maxVisRows = (int)Math.Ceiling((height - topChrome) / RowHeight) + 1;
            long endRow = Math.Min(totalRows, _owner._topRow + Math.Max(0, maxVisRows));

            dc.PushClip(new RectangleGeometry(new Rect(gutterW, topChrome, Math.Max(0, width - gutterW), Math.Max(0, height - topChrome))));

            for (long r = _owner._topRow; r < endRow; r++)
            {
                double y = topChrome + (r - _owner._topRow) * RowHeight;
                Brush rowBg = (r & 1) == 0 ? BgEvenBrush : BgOddBrush;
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
                            TextCellBrush,
                            ppd)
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

            dc.Pop();

            // 2. Render Sticky Column Headers (with Sort badges & Drag-and-Drop feedback)
            dc.DrawRectangle(HeaderBgBrush, null, new Rect(0, 0, width, HeaderHeight));
            dc.PushClip(new RectangleGeometry(new Rect(gutterW, 0, Math.Max(0, width - gutterW), HeaderHeight)));

            string[] headers = doc.GetColumnHeaders();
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

                // Sort & Filter right-side badge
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
                        hasColFilter && !sortBadge.HasValue ? FilterTextBrush : BadgeBrush,
                        ppd);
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
                    colSelected ? BadgeBrush : TextHeaderBrush,
                    ppd)
                {
                    MaxTextWidth = Math.Max(4, cw - 14 - badgeReserved),
                    MaxLineCount = 1,
                    Trimming = TextTrimming.CharacterEllipsis
                };

                dc.DrawText(hText, new Point(hx + 7, 7));
                dc.DrawLine(HeaderBorderPen, new Point(hx + cw, 0), new Point(hx + cw, HeaderHeight));
                hx += cw;
            }
            dc.Pop();

            // 2b. Render Synchronized Inline Filter Row (if toggled on)
            if (_owner._showFilterRow)
            {
                dc.DrawRectangle(FilterBgBrush, null, new Rect(0, HeaderHeight, width, FilterRowHeight));
                dc.PushClip(new RectangleGeometry(new Rect(gutterW, HeaderHeight, Math.Max(0, width - gutterW), FilterRowHeight)));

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
                        active ? FilterTextBrush : TextMutedBrush,
                        ppd)
                    {
                        MaxTextWidth = Math.Max(4, cw - (active ? 26 : 12)),
                        MaxLineCount = 1,
                        Trimming = TextTrimming.CharacterEllipsis
                    };
                    dc.DrawText(fFt, new Point(fx + 6, HeaderHeight + 6));

                    if (active && cw > 34)
                    {
                        var xFt = new FormattedText("✕", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, HeaderTypeface, 11, FilterTextBrush, ppd);
                        dc.DrawText(xFt, new Point(fx + cw - 16, HeaderHeight + 6));
                    }

                    dc.DrawLine(HeaderBorderPen, new Point(fx + cw, HeaderHeight), new Point(fx + cw, topChrome));
                    fx += cw;
                }
                dc.Pop();

                // Filter gutter label
                var filterIcon = new FormattedText("⧩", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, HeaderTypeface, 12, FilterTextBrush, ppd);
                dc.DrawText(filterIcon, new Point(Math.Max(6, (gutterW - filterIcon.Width) * 0.5), HeaderHeight + 6));
            }

            // 3. Render Sticky Row Number Gutter (showing true underlying 1-based DataRow!)
            dc.DrawRectangle(GutterBgBrush, null, new Rect(0, topChrome, gutterW, Math.Max(0, height - topChrome)));
            dc.PushClip(new RectangleGeometry(new Rect(0, topChrome, gutterW, Math.Max(0, height - topChrome))));

            bool isProjected = !view.IsIdentityView;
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
                Brush numBrush = rowSelected ? BadgeBrush : (isProjected ? FilterTextBrush : TextMutedBrush);

                var rText = new FormattedText(
                    numStr,
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    MonoTypeface,
                    11.5,
                    numBrush,
                    ppd);

                double tx = Math.Max(4, gutterW - rText.Width - 8);
                dc.DrawText(rText, new Point(tx, y + 6));
                dc.DrawLine(GridLinePen, new Point(0, y + RowHeight), new Point(gutterW, y + RowHeight));
            }
            dc.Pop();

            // Corner & Chrome Borders
            dc.DrawRectangle(HeaderBgBrush, null, new Rect(0, 0, gutterW, HeaderHeight));
            dc.DrawLine(HeaderBorderPen, new Point(gutterW, 0), new Point(gutterW, height));
            dc.DrawLine(HeaderBorderPen, new Point(0, HeaderHeight), new Point(width, HeaderHeight));
            if (_owner._showFilterRow)
            {
                dc.DrawLine(HeaderBorderPen, new Point(0, topChrome), new Point(width, topChrome));
            }

            // 4. Column Drag-and-Drop Visual Drop Indicator & Floating Ghost Header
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
                    BadgeBrush,
                    ppd);

                double pillW = ghostFt.Width + 20;
                double pillH = 26;
                double px = Math.Clamp(_owner._headerDragCurrentPoint.X - pillW * 0.5, gutterW, Math.Max(gutterW, width - pillW));
                var pillRect = new Rect(px, 3, pillW, pillH);
                dc.DrawRoundedRectangle(GhostPillBgBrush, ActiveBorderPen, pillRect, 5, 5);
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
                double clampedBottom = Math.Min(ActualHeight + 2, bottom);
                if (clampedBottom > clampedTop && right > gutterW && left < ActualWidth)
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
