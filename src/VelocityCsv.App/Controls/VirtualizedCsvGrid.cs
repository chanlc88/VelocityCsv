using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using VelocityCsv.Core;

namespace VelocityCsv.App.Controls;

public sealed class ActiveCellChangedEventArgs(long dataRow, int column, string cellText, string columnHeader) : EventArgs
{
    public long DataRow { get; } = dataRow;
    public int Column { get; } = column;
    public string CellText { get; } = cellText;
    public string ColumnHeader { get; } = columnHeader;
}

/// <summary>
/// High-FPS 64-bit virtualized CSV grid capable of scrolling 100,000,000+ rows smoothly.
/// Renders only visible cells directly via DrawingContext without per-row UIElement overhead.
/// </summary>
public sealed class VirtualizedCsvGrid : Grid
{
    private readonly CsvViewportSurface _surface;
    private readonly ScrollBar _vScroll;
    private readonly ScrollBar _hScroll;
    private readonly TextBox _inlineEditor;
    private readonly Canvas _editorLayer;

    private CsvDocument? _document;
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

    private bool _isEditingInline;
    private long _editingRow;
    private int _editingCol;

    public const double RowHeight = 27.0;
    public const double HeaderHeight = 32.0;

    public event EventHandler<ActiveCellChangedEventArgs>? ActiveCellChanged;
    public event EventHandler? DocumentMutated;
    public event EventHandler<int>? ColumnHeaderDoubleClicked;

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
        _inlineEditor.LostKeyboardFocus += InlineEditor_LostKeyboardFocus;
        _editorLayer.Children.Add(_inlineEditor);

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
                RepositionInlineEditor();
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
                RepositionInlineEditor();
                _surface.InvalidateVisual();
            }
        };
        SetRow(_hScroll, 1);
        SetColumn(_hScroll, 0);
        Children.Add(_hScroll);

        var corner = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(19, 28, 49))
        };
        SetRow(corner, 1);
        SetColumn(corner, 1);
        Children.Add(corner);

        SizeChanged += (_, _) =>
        {
            UpdateScrollBars();
            RepositionInlineEditor();
            _surface.InvalidateVisual();
        };
    }

    public CsvDocument? Document => _document;

    public CellCoordinate ActiveCell => new(_activeRow, _activeCol);

    public (long MinRow, long MaxRow, int MinCol, int MaxCol) SelectionRange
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

    public void AttachDocument(CsvDocument? doc)
    {
        CancelInlineEdit();
        _document = doc;
        _topRow = 0;
        _horizontalOffset = 0;
        _activeRow = 0;
        _activeCol = 0;
        _anchorRow = 0;
        _anchorCol = 0;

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

        SyncColumnWidthArrayCount();

        long maxRow = Math.Max(0, _document.DataRowCount - 1);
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
        _surface.InvalidateVisual();
        RaiseActiveCellChanged();
    }

    public void NotifyBackgroundRowsExtended()
    {
        UpdateScrollBars();
        _surface.InvalidateVisual();
    }

    public void NavigateToCell(long dataRow, int column, bool centerVertically = true)
    {
        if (_document == null || _document.DataRowCount == 0 || _document.ColumnCount == 0)
        {
            return;
        }

        CommitInlineEdit();

        SyncColumnWidthArrayCount();
        long clampedRow = Math.Clamp(dataRow, 0, _document.DataRowCount - 1);
        int clampedCol = Math.Clamp(column, 0, _document.ColumnCount - 1);

        _activeRow = clampedRow;
        _activeCol = clampedCol;
        _anchorRow = clampedRow;
        _anchorCol = clampedCol;

        EnsureCellVisible(clampedRow, clampedCol, centerVertically);
        _surface.InvalidateVisual();
        RaiseActiveCellChanged();
    }

    public void BeginInlineEdit(string? initialOverrideText = null)
    {
        if (_document == null || _document.DataRowCount == 0 || _document.ColumnCount == 0)
        {
            return;
        }

        EnsureCellVisible(_activeRow, _activeCol, centerVertically: false);

        _isEditingInline = true;
        _editingRow = _activeRow;
        _editingCol = _activeCol;

        string text = initialOverrideText ?? _document.GetCell(_editingRow, _editingCol);
        _inlineEditor.Text = text;
        _inlineEditor.Visibility = Visibility.Visible;
        RepositionInlineEditor();

        _inlineEditor.Focus();
        if (initialOverrideText != null)
        {
            _inlineEditor.CaretIndex = _inlineEditor.Text.Length;
        }
        else
        {
            _inlineEditor.SelectAll();
        }
    }

    public void CommitInlineEdit()
    {
        if (!_isEditingInline)
        {
            return;
        }

        _isEditingInline = false;
        string newText = _inlineEditor.Text;
        _inlineEditor.Visibility = Visibility.Collapsed;

        if (_document != null && _editingRow < _document.DataRowCount && _editingCol < _document.ColumnCount)
        {
            string oldText = _document.GetCell(_editingRow, _editingCol);
            if (!string.Equals(oldText, newText, StringComparison.Ordinal))
            {
                _document.SetCell(_editingRow, _editingCol, newText);
                DocumentMutated?.Invoke(this, EventArgs.Empty);
                RaiseActiveCellChanged();
            }
        }

        _surface.InvalidateVisual();
    }

    public void CancelInlineEdit()
    {
        if (!_isEditingInline)
        {
            return;
        }

        _isEditingInline = false;
        _inlineEditor.Visibility = Visibility.Collapsed;
        Focus();
        _surface.InvalidateVisual();
    }

    private void RepositionInlineEditor()
    {
        if (!_isEditingInline || _document == null)
        {
            return;
        }

        int visibleRows = VisibleRowCapacity;
        if (_editingRow < _topRow || _editingRow > _topRow + visibleRows + 1)
        {
            _inlineEditor.Visibility = Visibility.Collapsed;
            return;
        }

        double gutterWidth = ComputeGutterWidth();
        double colLeft = GetColumnStartX(_editingCol) - _horizontalOffset + gutterWidth;
        double colWidth = _editingCol < _columnWidths.Length ? _columnWidths[_editingCol] : 130;
        double rowTop = HeaderHeight + (_editingRow - _topRow) * RowHeight;

        if (colLeft + colWidth < gutterWidth || colLeft > _surface.ActualWidth)
        {
            _inlineEditor.Visibility = Visibility.Collapsed;
            return;
        }

        _inlineEditor.Visibility = Visibility.Visible;
        double clippedLeft = Math.Max(gutterWidth, colLeft);
        double clippedWidth = Math.Max(50, Math.Min(colWidth + (colLeft - clippedLeft), _surface.ActualWidth - clippedLeft));

        Canvas.SetLeft(_inlineEditor, clippedLeft);
        Canvas.SetTop(_inlineEditor, rowTop);
        _inlineEditor.Width = clippedWidth;
        _inlineEditor.Height = RowHeight + 1;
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
                // Alt+Enter inserts literal newline inside multiline CSV cell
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

    private void InlineEditor_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_isEditingInline)
        {
            CommitInlineEdit();
        }
    }

    // ===================== CLIPBOARD & SELECTION ACTIONS =====================

    public void CopySelectionToClipboard()
    {
        if (_document == null || _document.DataRowCount == 0 || _document.ColumnCount == 0)
        {
            return;
        }

        var (minR, maxR, minC, maxC) = SelectionRange;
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
            string[] full = _document.GetDataRowCells(r);
            rowSlice.Clear();
            for (int c = minC; c <= maxC; c++)
            {
                rowSlice.Add(c < full.Length ? full[c] : string.Empty);
            }
            CsvRowParser.FormatRow(rowSlice, tsvDialect, sb);
        }

        // Trim trailing CRLF for single-cell copy ergonomics
        if (minR == maxR && minC == maxC && sb.Length >= 2 && sb[^2] == '\r' && sb[^1] == '\n')
        {
            sb.Length -= 2;
        }

        try
        {
            Clipboard.SetText(sb.ToString());
        }
        catch
        {
            // Clipboard busy contention ignore
        }
    }

    public void PasteFromClipboard()
    {
        if (_document == null || !Clipboard.ContainsText())
        {
            return;
        }

        string text;
        try
        {
            text = Clipboard.GetText();
        }
        catch
        {
            return;
        }

        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        var (startRow, _, startCol, _) = SelectionRange;

        // Parse clipboard block (Excel & spreadsheet tools place tab-separated lines on clipboard)
        char clipDelim = text.Contains('\t') ? '\t' : _document.Dialect.Delimiter;
        List<string[]> parsedRows = ParseClipboardGrid(text, clipDelim);
        if (parsedRows.Count == 0)
        {
            return;
        }

        // Auto-append rows if pasting past end of a small table
        while (startRow + parsedRows.Count > _document.DataRowCount)
        {
            _document.InsertDataRow(_document.DataRowCount);
        }

        var edits = new List<(long DataRow, int Column, string NewValue)>(parsedRows.Count * parsedRows[0].Length);
        for (int r = 0; r < parsedRows.Count; r++)
        {
            string[] cols = parsedRows[r];
            for (int c = 0; c < cols.Length; c++)
            {
                edits.Add((startRow + r, startCol + c, cols[c]));
            }
        }

        int changed = _document.SetCellsBatch(edits, $"Paste ({edits.Count:N0} cells)");
        if (changed > 0)
        {
            SyncColumnWidthArrayCount();
            UpdateScrollBars();
            _surface.InvalidateVisual();
            DocumentMutated?.Invoke(this, EventArgs.Empty);
            RaiseActiveCellChanged();
        }
    }

    public void ClearSelectedCells()
    {
        if (_document == null || _document.DataRowCount == 0)
        {
            return;
        }

        var (minR, maxR, minC, maxC) = SelectionRange;
        long totalCells = (maxR - minR + 1) * (maxC - minC + 1);
        if (totalCells > 500_000)
        {
            MessageBox.Show("Selection exceeds 500,000 cells for single-step clear.", "Clear Selection", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var edits = new List<(long DataRow, int Column, string NewValue)>((int)totalCells);
        for (long r = minR; r <= maxR; r++)
        {
            for (int c = minC; c <= maxC; c++)
            {
                edits.Add((r, c, string.Empty));
            }
        }

        if (_document.SetCellsBatch(edits, "Clear Cells") > 0)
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
                if (inQuotes && i + 1 < rawText.Length && rawText[i + 1] == '"')
                {
                    i++;
                }
                else
                {
                    inQuotes = !inQuotes;
                }
            }
            else if (ch == '\n' && !inQuotes)
            {
                ReadOnlySpan<char> slice = rawText.AsSpan(lineStart, i - lineStart);
                if (!slice.IsEmpty && slice[^1] == '\r')
                {
                    slice = slice[..^1];
                }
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
            if (!tail.IsEmpty && tail[^1] == '\r')
            {
                tail = tail[..^1];
            }
            if (!tail.IsEmpty)
            {
                result.Add(CsvRowParser.ParseRowText(tail, delimiter));
            }
        }

        return result;
    }

    // ===================== KEYBOARD & MOUSE INPUT =====================

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (_isEditingInline)
        {
            base.OnPreviewKeyDown(e);
            return;
        }

        if (_document == null || _document.DataRowCount == 0 || _document.ColumnCount == 0)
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
                MoveActiveCell(ctrl ? (_document.DataRowCount - 1 - _activeRow) : 1, 0, shift);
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
                if (ctrl)
                    SetActiveCell(0, 0, shift);
                else
                    SetActiveCell(_activeRow, 0, shift);
                e.Handled = true;
                break;
            case Key.End:
                if (ctrl)
                    SetActiveCell(_document.DataRowCount - 1, _document.ColumnCount - 1, shift);
                else
                    SetActiveCell(_activeRow, _document.ColumnCount - 1, shift);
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
                // Select visible or up to entire table range
                _anchorRow = 0;
                _anchorCol = 0;
                _activeRow = _document.DataRowCount - 1;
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
        if (_isEditingInline || _document == null || string.IsNullOrEmpty(e.Text))
        {
            return;
        }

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
        if (_document == null || _document.DataRowCount == 0)
        {
            return;
        }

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
            long maxTop = Math.Max(0, _document.DataRowCount - Math.Max(1, VisibleRowCapacity));
            long nextTop = Math.Clamp(_topRow + lines, 0, maxTop);
            _topRow = nextTop;
            _vScroll.Value = nextTop;
            RepositionInlineEditor();
            _surface.InvalidateVisual();
        }
        e.Handled = true;
    }

    private void MoveTab(bool backward)
    {
        if (_document == null) return;
        int cols = _document.ColumnCount;
        long rows = _document.DataRowCount;

        int nextCol = _activeCol + (backward ? -1 : 1);
        long nextRow = _activeRow;

        if (nextCol >= cols)
        {
            if (nextRow + 1 < rows)
            {
                nextCol = 0;
                nextRow++;
            }
            else
            {
                nextCol = cols - 1;
            }
        }
        else if (nextCol < 0)
        {
            if (nextRow > 0)
            {
                nextCol = cols - 1;
                nextRow--;
            }
            else
            {
                nextCol = 0;
            }
        }

        SetActiveCell(nextRow, nextCol, extendSelection: false);
    }

    private void MoveActiveCell(long dRow, int dCol, bool extendSelection)
    {
        if (_document == null || _document.DataRowCount == 0 || _document.ColumnCount == 0)
        {
            return;
        }

        long targetRow = Math.Clamp(_activeRow + dRow, 0, _document.DataRowCount - 1);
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
        long maxTop = Math.Max(0, _document.DataRowCount - cap);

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
        if (_document == null || _document.DataRowCount == 0 || _document.ColumnCount == 0)
        {
            ActiveCellChanged?.Invoke(this, new ActiveCellChangedEventArgs(0, 0, string.Empty, string.Empty));
            return;
        }

        string val = _document.GetCell(_activeRow, _activeCol);
        string header = _document.GetColumnHeader(_activeCol);
        ActiveCellChanged?.Invoke(this, new ActiveCellChangedEventArgs(_activeRow, _activeCol, val, header));
    }

    // ===================== LAYOUT & HIT TESTING =====================

    private int VisibleRowCapacity => Math.Max(1, (int)((_surface.ActualHeight - HeaderHeight) / RowHeight));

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
            Array.Fill(_columnWidths, 140.0);
        }
        else
        {
            string[] headers = _document.GetColumnHeaders();
            for (int c = 0; c < cols; c++)
            {
                _columnWidths[c] = Math.Clamp(headers[c].Length * 8.5 + 36, 95, 340);
            }

            long sampleCount = Math.Min(40, _document.DataRowCount);
            for (long r = 0; r < sampleCount; r++)
            {
                string[] cells = _document.GetDataRowCells(r);
                for (int c = 0; c < Math.Min(cols, cells.Length); c++)
                {
                    int len = Math.Min(60, cells[c].Length);
                    double needed = len * 7.8 + 24;
                    if (needed > _columnWidths[c])
                    {
                        _columnWidths[c] = Math.Min(340, needed);
                    }
                }
            }
        }

        RecalculateTotalColumnsWidth();
    }

    private void SyncColumnWidthArrayCount()
    {
        if (_document == null) return;
        int cols = _document.ColumnCount;
        if (_columnWidths.Length == cols) return;

        int oldLen = _columnWidths.Length;
        Array.Resize(ref _columnWidths, cols);
        for (int i = oldLen; i < cols; i++)
        {
            _columnWidths[i] = 140.0;
        }
        RecalculateTotalColumnsWidth();
    }

    private void RecalculateTotalColumnsWidth()
    {
        double sum = 0;
        for (int i = 0; i < _columnWidths.Length; i++)
        {
            sum += _columnWidths[i];
        }
        _totalColumnsWidth = sum;
    }

    private double GetColumnStartX(int colIndex)
    {
        double x = 0;
        int limit = Math.Min(colIndex, _columnWidths.Length);
        for (int i = 0; i < limit; i++)
        {
            x += _columnWidths[i];
        }
        return x;
    }

    private void AutoFitColumnToViewport(int colIndex)
    {
        if (_document == null || colIndex < 0 || colIndex >= _columnWidths.Length) return;

        string header = _document.GetColumnHeader(colIndex);
        double best = Math.Max(75, header.Length * 8.5 + 38);

        int cap = VisibleRowCapacity + 2;
        long endRow = Math.Min(_document.DataRowCount, _topRow + cap);
        for (long r = _topRow; r < endRow; r++)
        {
            string val = _document.GetCell(r, colIndex);
            double w = Math.Min(120, val.Length) * 8.0 + 26;
            if (w > best) best = Math.Min(600, w);
        }

        _columnWidths[colIndex] = best;
        RecalculateTotalColumnsWidth();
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
        long maxTopRow = Math.Max(0, _document.DataRowCount - visibleRows);
        _vScroll.LargeChange = Math.Max(1, visibleRows);
        _vScroll.ViewportSize = Math.Max(1, visibleRows);
        _vScroll.Maximum = maxTopRow;
        if (_topRow > maxTopRow)
        {
            _topRow = maxTopRow;
        }
        _vScroll.Value = _topRow;

        double gutter = ComputeGutterWidth();
        double viewportW = Math.Max(0, _surface.ActualWidth - gutter);
        double maxH = Math.Max(0, _totalColumnsWidth - viewportW + 40);
        _hScroll.LargeChange = Math.Max(40, viewportW * 0.8);
        _hScroll.ViewportSize = Math.Max(40, viewportW);
        _hScroll.Maximum = maxH;
        if (_horizontalOffset > maxH)
        {
            _horizontalOffset = maxH;
        }
        _hScroll.Value = _horizontalOffset;
    }

    private int HitTestHeaderResizeDivider(Point pt, double gutterWidth)
    {
        if (pt.Y > HeaderHeight || pt.X <= gutterWidth)
        {
            return -1;
        }

        double x = gutterWidth - _horizontalOffset;
        for (int c = 0; c < _columnWidths.Length; c++)
        {
            x += _columnWidths[c];
            if (Math.Abs(pt.X - x) <= 5.0)
            {
                return c;
            }
            if (x > pt.X + 10)
            {
                break;
            }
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
            if (target < acc)
            {
                return c;
            }
        }
        return _columnWidths.Length - 1;
    }

    private long HitTestRowAtY(double y)
    {
        if (_document == null || _document.DataRowCount == 0) return 0;
        long offset = (long)Math.Floor((y - HeaderHeight) / RowHeight);
        return Math.Clamp(_topRow + offset, 0, _document.DataRowCount - 1);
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
        private static readonly Brush GutterBgBrush = Freeze(new SolidColorBrush(Color.FromRgb(17, 25, 43)));
        private static readonly Brush GutterActiveBgBrush = Freeze(new SolidColorBrush(Color.FromRgb(12, 74, 110)));
        private static readonly Brush SelectionFillBrush = Freeze(new SolidColorBrush(Color.FromArgb(85, 14, 165, 233)));
        private static readonly Brush ActiveCellFillBrush = Freeze(new SolidColorBrush(Color.FromArgb(40, 56, 189, 248)));
        private static readonly Brush TextCellBrush = Freeze(new SolidColorBrush(Color.FromRgb(241, 245, 249)));
        private static readonly Brush TextHeaderBrush = Freeze(new SolidColorBrush(Color.FromRgb(226, 232, 240)));
        private static readonly Brush TextMutedBrush = Freeze(new SolidColorBrush(Color.FromRgb(100, 116, 139)));
        private static readonly Brush BadgeBrush = Freeze(new SolidColorBrush(Color.FromRgb(56, 189, 248)));

        private static readonly Pen GridLinePen = FreezePen(new Pen(Freeze(new SolidColorBrush(Color.FromRgb(30, 41, 59))), 1.0));
        private static readonly Pen HeaderBorderPen = FreezePen(new Pen(Freeze(new SolidColorBrush(Color.FromRgb(51, 65, 85))), 1.0));
        private static readonly Pen ActiveBorderPen = FreezePen(new Pen(Freeze(new SolidColorBrush(Color.FromRgb(56, 189, 248))), 2.0));
        private static readonly Pen SelectionBorderPen = FreezePen(new Pen(Freeze(new SolidColorBrush(Color.FromRgb(14, 165, 233))), 1.2));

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

            if (_owner._isEditingInline)
            {
                _owner.CommitInlineEdit();
            }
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

            // 2. Column header click / double-click rename
            if (pt.Y <= HeaderHeight && pt.X > gutterW)
            {
                int col = _owner.HitTestColumnAtX(pt.X, gutterW);
                if (col >= 0 && col < _owner._document.ColumnCount)
                {
                    if (e.ClickCount == 2)
                    {
                        _owner.ColumnHeaderDoubleClicked?.Invoke(_owner, col);
                        e.Handled = true;
                        return;
                    }

                    // Select entire column
                    if (_owner._document.DataRowCount > 0)
                    {
                        _owner._anchorRow = 0;
                        _owner._anchorCol = col;
                        _owner._activeRow = _owner._document.DataRowCount - 1;
                        _owner._activeCol = col;
                        InvalidateVisual();
                        _owner.RaiseActiveCellChanged();
                    }
                }
                e.Handled = true;
                return;
            }

            if (_owner._document.DataRowCount == 0 || _owner._document.ColumnCount == 0)
            {
                return;
            }

            // 3. Row gutter click -> select full row
            if (pt.X <= gutterW && pt.Y > HeaderHeight)
            {
                long row = _owner.HitTestRowAtY(pt.Y);
                bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
                if (!shift)
                {
                    _owner._anchorRow = row;
                }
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

            // 4. Cell grid click / double-click edit
            if (pt.Y > HeaderHeight && pt.X > gutterW)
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
            if (_owner._document == null || _owner._document.DataRowCount == 0) return;

            Point pt = e.GetPosition(this);
            double gutterW = _owner.ComputeGutterWidth();
            if (pt.Y > HeaderHeight && pt.X > gutterW)
            {
                long row = _owner.HitTestRowAtY(pt.Y);
                int col = _owner.HitTestColumnAtX(pt.X, gutterW);
                var (minR, maxR, minC, maxC) = _owner.SelectionRange;

                // Move active cell if right-click landed outside current selection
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
                _owner._columnWidths[_owner._resizingColIndex] = Math.Max(52, _owner._resizeStartWidth + delta);
                _owner.RecalculateTotalColumnsWidth();
                _owner.UpdateScrollBars();
                InvalidateVisual();
                return;
            }

            if (_owner._isSelectingRows && _owner._document != null && _owner._document.DataRowCount > 0)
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

            if (_owner._isSelectingCells && _owner._document != null && _owner._document.DataRowCount > 0)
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
            Cursor = hoverDivider >= 0 ? Cursors.SizeWE : Cursors.Arrow;
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonUp(e);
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
            if (width <= 0 || height <= 0)
            {
                return;
            }

            dc.DrawRectangle(BgEvenBrush, null, new Rect(0, 0, width, height));

            CsvDocument? doc = _owner._document;
            if (doc == null)
            {
                return;
            }

            double ppd = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            double gutterW = _owner.ComputeGutterWidth();
            long totalRows = doc.DataRowCount;
            int totalCols = doc.ColumnCount;
            _owner.SyncColumnWidthArrayCount();

            // Determine visible column span [firstVisCol .. lastVisCol]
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

            var (selMinR, selMaxR, selMinC, selMaxC) = _owner.SelectionRange;

            // 1. Render Visible Data Rows
            int maxVisRows = (int)Math.Ceiling((height - HeaderHeight) / RowHeight) + 1;
            long endRow = Math.Min(totalRows, _owner._topRow + Math.Max(0, maxVisRows));

            dc.PushClip(new RectangleGeometry(new Rect(gutterW, HeaderHeight, Math.Max(0, width - gutterW), Math.Max(0, height - HeaderHeight))));

            for (long r = _owner._topRow; r < endRow; r++)
            {
                double y = HeaderHeight + (r - _owner._topRow) * RowHeight;
                Brush rowBg = (r & 1) == 0 ? BgEvenBrush : BgOddBrush;
                dc.DrawRectangle(rowBg, null, new Rect(gutterW, y, width - gutterW, RowHeight));

                string[] cells = doc.GetDataRowCells(r);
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

            // Draw Selection Box & Active Cell Crisp Frame
            if (totalRows > 0 && totalCols > 0)
            {
                DrawSelectionOverlay(dc, gutterW, selMinR, selMaxR, selMinC, selMaxC);
            }

            dc.Pop(); // Pop data area clip

            // 2. Render Sticky Column Headers
            dc.DrawRectangle(HeaderBgBrush, null, new Rect(0, 0, width, HeaderHeight));
            dc.PushClip(new RectangleGeometry(new Rect(gutterW, 0, Math.Max(0, width - gutterW), HeaderHeight)));

            string[] headers = doc.GetColumnHeaders();
            double hx = gutterW + colStartOffset - _owner._horizontalOffset;
            for (int c = firstVisCol; c < totalCols && hx < width; c++)
            {
                double cw = _owner._columnWidths[c];
                bool colSelected = c >= selMinC && c <= selMaxC && totalRows > 0;
                if (colSelected)
                {
                    dc.DrawRectangle(GutterActiveBgBrush, null, new Rect(hx, 0, cw, HeaderHeight));
                }

                string colLetter = CsvDialect.GetExcelColumnName(c);
                string title = c < headers.Length ? headers[c] : colLetter;
                string fullHeader = doc.HasHeaderRow && !string.Equals(title, colLetter, StringComparison.Ordinal)
                    ? $"{title}"
                    : colLetter;

                var hText = new FormattedText(
                    fullHeader,
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    HeaderTypeface,
                    12.5,
                    colSelected ? BadgeBrush : TextHeaderBrush,
                    ppd)
                {
                    MaxTextWidth = Math.Max(4, cw - 14),
                    MaxLineCount = 1,
                    Trimming = TextTrimming.CharacterEllipsis
                };

                dc.DrawText(hText, new Point(hx + 7, 7));
                dc.DrawLine(HeaderBorderPen, new Point(hx + cw, 0), new Point(hx + cw, HeaderHeight));
                hx += cw;
            }
            dc.Pop();

            // 3. Render Sticky Row Number Gutter
            dc.DrawRectangle(GutterBgBrush, null, new Rect(0, HeaderHeight, gutterW, Math.Max(0, height - HeaderHeight)));
            dc.PushClip(new RectangleGeometry(new Rect(0, HeaderHeight, gutterW, Math.Max(0, height - HeaderHeight))));

            for (long r = _owner._topRow; r < endRow; r++)
            {
                double y = HeaderHeight + (r - _owner._topRow) * RowHeight;
                bool rowSelected = r >= selMinR && r <= selMaxR;
                if (rowSelected)
                {
                    dc.DrawRectangle(GutterActiveBgBrush, null, new Rect(0, y, gutterW, RowHeight));
                }

                string numStr = (r + 1).ToString("N0", CultureInfo.InvariantCulture);
                var rText = new FormattedText(
                    numStr,
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    MonoTypeface,
                    11.5,
                    rowSelected ? BadgeBrush : TextMutedBrush,
                    ppd);

                double tx = Math.Max(4, gutterW - rText.Width - 8);
                dc.DrawText(rText, new Point(tx, y + 6));
                dc.DrawLine(GridLinePen, new Point(0, y + RowHeight), new Point(gutterW, y + RowHeight));
            }
            dc.Pop();

            // Top-left corner cell + border lines
            dc.DrawRectangle(HeaderBgBrush, null, new Rect(0, 0, gutterW, HeaderHeight));
            dc.DrawLine(HeaderBorderPen, new Point(gutterW, 0), new Point(gutterW, height));
            dc.DrawLine(HeaderBorderPen, new Point(0, HeaderHeight), new Point(width, HeaderHeight));
        }

        private void DrawSelectionOverlay(DrawingContext dc, double gutterW, long minR, long maxR, int minC, int maxC)
        {
            // Multi-cell border
            if (minR != maxR || minC != maxC)
            {
                double left = gutterW + _owner.GetColumnStartX(minC) - _owner._horizontalOffset;
                double right = gutterW + _owner.GetColumnStartX(maxC) + _owner._columnWidths[maxC] - _owner._horizontalOffset;
                double top = HeaderHeight + (minR - _owner._topRow) * RowHeight;
                double bottom = HeaderHeight + (maxR - _owner._topRow + 1) * RowHeight;

                double clampedTop = Math.Max(HeaderHeight - 2, top);
                double clampedBottom = Math.Min(ActualHeight + 2, bottom);
                if (clampedBottom > clampedTop && right > gutterW && left < ActualWidth)
                {
                    dc.DrawRectangle(null, SelectionBorderPen, new Rect(new Point(left, clampedTop), new Point(right, clampedBottom)));
                }
            }

            // Active cell outline
            if (_owner._activeRow >= _owner._topRow &&
                _owner._activeRow <= _owner._topRow + _owner.VisibleRowCapacity + 1 &&
                _owner._activeCol < _owner._columnWidths.Length)
            {
                double ax = gutterW + _owner.GetColumnStartX(_owner._activeCol) - _owner._horizontalOffset;
                double aw = _owner._columnWidths[_owner._activeCol];
                double ay = HeaderHeight + (_owner._activeRow - _owner._topRow) * RowHeight;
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
                else if (ch == '\n')
                {
                    sb.Append(" ↵ ");
                }
                else if (ch == '\t')
                {
                    sb.Append(" → ");
                }
                else
                {
                    sb.Append(ch);
                }
            }
            if (truncated) sb.Append('…');
            return sb.ToString();
        }
    }
}
