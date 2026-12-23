using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using VelocityCsv.Core;

namespace VelocityCsv.Mac.Dialogs;

public enum MacEncodingAction
{
    None,
    ReopenWithEncoding,
    ConvertOnSave
}

public sealed class MacEncodingDialog : Window
{
    private readonly ListBox _listBox;
    public CsvEncodingOption? SelectedEncoding => _listBox.SelectedItem as CsvEncodingOption;
    public MacEncodingAction ChosenAction { get; private set; } = MacEncodingAction.None;

    public MacEncodingDialog(CsvEncodingOption currentSource, CsvEncodingOption currentSaveTarget, bool canReopenFromDisk)
    {
        Title = "File Encoding — VelocityCSV";
        Width = 500;
        Height = 460;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Brush.Parse("#0F172A");
        Foreground = Brush.Parse("#F1F5F9");
        Icon = App.SharedWindowIcon;

        var root = new Grid
        {
            Margin = new Thickness(20, 16, 20, 16),
            RowDefinitions = new RowDefinitions("Auto,*,Auto")
        };

        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 12), Spacing = 3 };
        header.Children.Add(new TextBlock
        {
            Text = "Character Encoding",
            FontSize = 18,
            FontWeight = FontWeight.Bold,
            Foreground = Brush.Parse("#38BDF8")
        });
        string statusLine = currentSource.Id == currentSaveTarget.Id
            ? $"Current encoding: {currentSource.DisplayName}"
            : $"Decoded as: {currentSource.DisplayName}  →  Will save as: {currentSaveTarget.DisplayName}";
        header.Children.Add(new TextBlock
        {
            Text = statusLine,
            FontSize = 12.5,
            Foreground = Brush.Parse("#94A3B8")
        });
        Grid.SetRow(header, 0);
        root.Children.Add(header);

        _listBox = new ListBox
        {
            Background = Brush.Parse("#0B1120"),
            Foreground = Brush.Parse("#E2E8F0"),
            BorderBrush = Brush.Parse("#2A3950"),
            BorderThickness = new Thickness(1),
            FontSize = 13,
            ItemsSource = CsvEncodingService.SupportedEncodings
        };
        _listBox.SelectedItem = CsvEncodingService.SupportedEncodings
            .FirstOrDefault(e => e.Id == currentSaveTarget.Id)
            ?? CsvEncodingService.SupportedEncodings[0];

        Grid.SetRow(_listBox, 1);
        root.Children.Add(_listBox);

        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Thickness(0, 14, 0, 0)
        };

        var cancelBtn = new Button { Content = "Cancel", Width = 80, HorizontalContentAlignment = HorizontalAlignment.Center };
        cancelBtn.Classes.Add("toolbar");
        cancelBtn.Click += (_, _) => Close();

        var reopenBtn = new Button
        {
            Content = "Reopen with Encoding",
            IsEnabled = canReopenFromDisk
        };
        reopenBtn.Classes.Add("toolbar");
        reopenBtn.Click += (_, _) =>
        {
            if (SelectedEncoding == null) return;
            ChosenAction = MacEncodingAction.ReopenWithEncoding;
            Close();
        };

        var convertBtn = new Button { Content = "Convert on Save" };
        convertBtn.Classes.Add("accent");
        convertBtn.Click += (_, _) =>
        {
            if (SelectedEncoding == null) return;
            ChosenAction = MacEncodingAction.ConvertOnSave;
            Close();
        };

        footer.Children.Add(cancelBtn);
        footer.Children.Add(reopenBtn);
        footer.Children.Add(convertBtn);
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);

        Content = root;
    }
}

public sealed class MacMultiSortDialog : Window
{
    private sealed class SortRowControls
    {
        public required ComboBox ColumnBox { get; init; }
        public required ComboBox ModeBox { get; init; }
        public required ComboBox DirectionBox { get; init; }
        public required Border RowContainer { get; init; }
        public required TextBlock LabelBlock { get; init; }
    }

    private readonly string[] _columnHeaders;
    private readonly StackPanel _rowsPanel;
    private readonly List<SortRowControls> _rows = [];

    public bool Accepted { get; private set; }
    public List<SortCriterion> ResultingCriteria { get; private set; } = [];

    public MacMultiSortDialog(string[] columnHeaders, IReadOnlyList<SortCriterion> currentCriteria)
    {
        _columnHeaders = columnHeaders;
        Title = "Multi-Column Sort — VelocityCSV";
        Width = 660;
        Height = 430;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Brush.Parse("#0F172A");
        Foreground = Brush.Parse("#F1F5F9");
        Icon = App.SharedWindowIcon;

        var root = new Grid
        {
            Margin = new Thickness(20, 16, 20, 16),
            RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto")
        };

        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 10), Spacing = 3 };
        header.Children.Add(new TextBlock
        {
            Text = "Multi-Column Sort",
            FontSize = 18,
            FontWeight = FontWeight.Bold,
            Foreground = Brush.Parse("#38BDF8")
        });
        header.Children.Add(new TextBlock
        {
            Text = "Tip: Click any column header to sort, and Shift+Click additional headers to add tie-breaker levels.",
            FontSize = 12,
            Foreground = Brush.Parse("#94A3B8"),
            TextWrapping = TextWrapping.Wrap
        });
        Grid.SetRow(header, 0);
        root.Children.Add(header);

        var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 0, 0, 10) };
        var addBtn = new Button { Content = "+ Add Sort Level" };
        addBtn.Classes.Add("toolbar");
        addBtn.Click += (_, _) => AddRow(PickNextUnusedColumn(), SortDirection.Ascending, SortValueMode.Auto);

        var clearBtn = new Button { Content = "Clear All Levels" };
        clearBtn.Classes.Add("toolbar");
        clearBtn.Click += (_, _) =>
        {
            _rows.Clear();
            _rowsPanel?.Children.Clear();
        };

        bar.Children.Add(addBtn);
        bar.Children.Add(clearBtn);
        Grid.SetRow(bar, 1);
        root.Children.Add(bar);

        _rowsPanel = new StackPanel { Spacing = 6 };
        var border = new Border
        {
            Background = Brush.Parse("#0B1120"),
            BorderBrush = Brush.Parse("#2A3950"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10),
            Child = new ScrollViewer { Content = _rowsPanel }
        };
        Grid.SetRow(border, 2);
        root.Children.Add(border);

        if (currentCriteria.Count > 0)
        {
            foreach (var c in currentCriteria) AddRow(c.ColumnIndex, c.Direction, c.Mode);
        }
        else if (_columnHeaders.Length > 0)
        {
            AddRow(0, SortDirection.Ascending, SortValueMode.Auto);
        }

        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Thickness(0, 14, 0, 0)
        };
        var cancelBtn = new Button { Content = "Cancel", Width = 86, HorizontalContentAlignment = HorizontalAlignment.Center };
        cancelBtn.Classes.Add("toolbar");
        cancelBtn.Click += (_, _) => Close();

        var applyBtn = new Button { Content = "Apply Sort", Width = 120, HorizontalContentAlignment = HorizontalAlignment.Center };
        applyBtn.Classes.Add("accent");
        applyBtn.Click += (_, _) =>
        {
            var list = new List<SortCriterion>(_rows.Count);
            var seen = new HashSet<int>();
            foreach (var r in _rows)
            {
                int col = r.ColumnBox.SelectedIndex;
                if (col < 0 || !seen.Add(col)) continue;

                SortValueMode mode = r.ModeBox.SelectedIndex switch
                {
                    1 => SortValueMode.Numeric,
                    2 => SortValueMode.TextIgnoreCase,
                    3 => SortValueMode.TextCaseSensitive,
                    _ => SortValueMode.Auto
                };
                SortDirection dir = r.DirectionBox.SelectedIndex == 1
                    ? SortDirection.Descending
                    : SortDirection.Ascending;

                list.Add(new SortCriterion(col, dir, mode));
            }
            ResultingCriteria = list;
            Accepted = true;
            Close();
        };

        footer.Children.Add(cancelBtn);
        footer.Children.Add(applyBtn);
        Grid.SetRow(footer, 3);
        root.Children.Add(footer);

        Content = root;
    }

    private int PickNextUnusedColumn()
    {
        var used = _rows.Select(r => r.ColumnBox.SelectedIndex).ToHashSet();
        for (int c = 0; c < _columnHeaders.Length; c++)
        {
            if (!used.Contains(c)) return c;
        }
        return 0;
    }

    private void AddRow(int colIndex, SortDirection dir, SortValueMode mode)
    {
        if (_columnHeaders.Length == 0) return;

        var rowGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("70,*,168,145,Auto") };

        var lbl = new TextBlock
        {
            Text = _rows.Count == 0 ? "Sort by:" : "Then by:",
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = Brush.Parse("#94A3B8"),
            FontWeight = FontWeight.SemiBold,
            FontSize = 12.5
        };
        Grid.SetColumn(lbl, 0);
        rowGrid.Children.Add(lbl);

        var colItems = new List<string>(_columnHeaders.Length);
        for (int c = 0; c < _columnHeaders.Length; c++)
        {
            string letter = CsvDialect.GetExcelColumnName(c);
            colItems.Add(_columnHeaders[c] == letter ? $"Column {letter}" : $"{letter}: {_columnHeaders[c]}");
        }
        var colBox = new ComboBox
        {
            ItemsSource = colItems,
            SelectedIndex = Math.Clamp(colIndex, 0, _columnHeaders.Length - 1),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 0, 8, 0)
        };
        Grid.SetColumn(colBox, 1);
        rowGrid.Children.Add(colBox);

        var modeBox = new ComboBox
        {
            ItemsSource = new[] { "Auto (Num / Date / Text)", "Numeric", "Text (Ignore Case)", "Text (Case-Sensitive)" },
            SelectedIndex = mode switch
            {
                SortValueMode.Numeric => 1,
                SortValueMode.TextIgnoreCase => 2,
                SortValueMode.TextCaseSensitive => 3,
                _ => 0
            },
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 0, 8, 0)
        };
        Grid.SetColumn(modeBox, 2);
        rowGrid.Children.Add(modeBox);

        var dirBox = new ComboBox
        {
            ItemsSource = new[] { "▲ Ascending", "▼ Descending" },
            SelectedIndex = dir == SortDirection.Descending ? 1 : 0,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 0, 8, 0)
        };
        Grid.SetColumn(dirBox, 3);
        rowGrid.Children.Add(dirBox);

        var container = new Border
        {
            Background = Brush.Parse("#131C31"),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(10, 7),
            Child = rowGrid
        };

        SortRowControls? entry = null;
        var rmBtn = new Button { Content = "✕", Padding = new Thickness(8, 3) };
        rmBtn.Classes.Add("toolbar");
        rmBtn.Click += (_, _) =>
        {
            if (entry == null) return;
            _rows.Remove(entry);
            _rowsPanel.Children.Remove(container);
            for (int i = 0; i < _rows.Count; i++)
            {
                _rows[i].LabelBlock.Text = i == 0 ? "Sort by:" : "Then by:";
            }
        };
        Grid.SetColumn(rmBtn, 4);
        rowGrid.Children.Add(rmBtn);

        entry = new SortRowControls
        {
            ColumnBox = colBox,
            ModeBox = modeBox,
            DirectionBox = dirBox,
            RowContainer = container,
            LabelBlock = lbl
        };
        _rows.Add(entry);
        _rowsPanel.Children.Add(container);
    }
}

public sealed class MacUndoHistoryDialog : Window
{
    private sealed record StackDisplayRow(bool IsUndo, int Steps, string Label)
    {
        public override string ToString() => Label;
    }

    private readonly ListBox _undoList;
    private readonly ListBox _redoList;

    public bool Accepted { get; private set; }
    public bool SelectedIsUndo { get; private set; }
    public int SelectedSteps { get; private set; }

    public MacUndoHistoryDialog(
        IReadOnlyList<UndoHistoryItem> undoItems,
        IReadOnlyList<UndoHistoryItem> redoItems)
    {
        Title = "Undo / Redo History Stack — VelocityCSV";
        Width = 600;
        Height = 440;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Brush.Parse("#0F172A");
        Foreground = Brush.Parse("#F1F5F9");
        Icon = App.SharedWindowIcon;

        var root = new Grid
        {
            Margin = new Thickness(20, 16, 20, 16),
            RowDefinitions = new RowDefinitions("Auto,*,Auto")
        };

        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 12), Spacing = 3 };
        header.Children.Add(new TextBlock
        {
            Text = "Undo / Redo Stack",
            FontSize = 18,
            FontWeight = FontWeight.Bold,
            Foreground = Brush.Parse("#38BDF8")
        });
        header.Children.Add(new TextBlock
        {
            Text = "Select any entry and click Jump (or double-tap it) to undo or redo multiple steps at once.",
            FontSize = 12,
            Foreground = Brush.Parse("#94A3B8")
        });
        Grid.SetRow(header, 0);
        root.Children.Add(header);

        var cols = new Grid { ColumnDefinitions = new ColumnDefinitions("*,12,*") };

        var undoGrid = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        undoGrid.Children.Add(new TextBlock
        {
            Text = $"↶ Undo Stack ({undoItems.Count})",
            FontWeight = FontWeight.SemiBold,
            Foreground = Brush.Parse("#CBD5E1"),
            Margin = new Thickness(0, 0, 0, 6)
        });
        _undoList = new ListBox
        {
            Background = Brush.Parse("#0B1120"),
            Foreground = Brush.Parse("#E2E8F0"),
            BorderBrush = Brush.Parse("#2A3950"),
            BorderThickness = new Thickness(1),
            FontSize = 12.5,
            ItemsSource = undoItems
                .Select(u => new StackDisplayRow(true, u.StepsCount, $"[-{u.StepsCount}]  {u.Description}  ({u.Timestamp:HH:mm:ss})"))
                .ToList()
        };
        _undoList.SelectionChanged += (_, _) =>
        {
            if (_undoList.SelectedItem != null && _redoList != null) _redoList.SelectedItem = null;
        };
        _undoList.DoubleTapped += (_, _) => TryAccept();
        Grid.SetRow(_undoList, 1);
        undoGrid.Children.Add(_undoList);
        Grid.SetColumn(undoGrid, 0);
        cols.Children.Add(undoGrid);

        var redoGrid = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        redoGrid.Children.Add(new TextBlock
        {
            Text = $"↷ Redo Stack ({redoItems.Count})",
            FontWeight = FontWeight.SemiBold,
            Foreground = Brush.Parse("#CBD5E1"),
            Margin = new Thickness(0, 0, 0, 6)
        });
        _redoList = new ListBox
        {
            Background = Brush.Parse("#0B1120"),
            Foreground = Brush.Parse("#E2E8F0"),
            BorderBrush = Brush.Parse("#2A3950"),
            BorderThickness = new Thickness(1),
            FontSize = 12.5,
            ItemsSource = redoItems
                .Select(r => new StackDisplayRow(false, r.StepsCount, $"[+{r.StepsCount}]  {r.Description}  ({r.Timestamp:HH:mm:ss})"))
                .ToList()
        };
        _redoList.SelectionChanged += (_, _) =>
        {
            if (_redoList.SelectedItem != null) _undoList.SelectedItem = null;
        };
        _redoList.DoubleTapped += (_, _) => TryAccept();
        Grid.SetRow(_redoList, 1);
        redoGrid.Children.Add(_redoList);
        Grid.SetColumn(redoGrid, 2);
        cols.Children.Add(redoGrid);

        if (undoItems.Count > 0) _undoList.SelectedIndex = 0;
        else if (redoItems.Count > 0) _redoList.SelectedIndex = 0;

        Grid.SetRow(cols, 1);
        root.Children.Add(cols);

        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Thickness(0, 14, 0, 0)
        };
        var closeBtn = new Button { Content = "Close", Width = 86, HorizontalContentAlignment = HorizontalAlignment.Center };
        closeBtn.Classes.Add("toolbar");
        closeBtn.Click += (_, _) => Close();

        var jumpBtn = new Button
        {
            Content = "Jump to Selected State",
            IsEnabled = undoItems.Count > 0 || redoItems.Count > 0
        };
        jumpBtn.Classes.Add("accent");
        jumpBtn.Click += (_, _) => TryAccept();

        footer.Children.Add(closeBtn);
        footer.Children.Add(jumpBtn);
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);

        Content = root;
    }

    private void TryAccept()
    {
        StackDisplayRow? chosen = (_undoList.SelectedItem as StackDisplayRow) ?? (_redoList.SelectedItem as StackDisplayRow);
        if (chosen == null) return;
        SelectedIsUndo = chosen.IsUndo;
        SelectedSteps = chosen.Steps;
        Accepted = true;
        Close();
    }
}
