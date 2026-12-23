using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using VelocityCsv.Core;

namespace VelocityCsv.App.Dialogs;

/// <summary>
/// Interactive Multi-Column Sort builder dialog (Sort by -> Then by -> Then by...).
/// </summary>
public sealed class MultiSortDialog : Window
{
    private sealed class SortRowControls
    {
        public required ComboBox ColumnBox { get; init; }
        public required ComboBox ModeBox { get; init; }
        public required ComboBox DirectionBox { get; init; }
        public required Border RowContainer { get; init; }
    }

    private readonly string[] _columnHeaders;
    private readonly StackPanel _rowsPanel;
    private readonly List<SortRowControls> _rows = [];

    public List<SortCriterion> ResultingCriteria { get; private set; } = [];

    public MultiSortDialog(Window owner, string[] columnHeaders, IReadOnlyList<SortCriterion> currentCriteria)
    {
        WindowThemeHelper.ApplyDarkTitleBar(this);
        Owner = owner;
        _columnHeaders = columnHeaders;

        Title = "Multi-Column Sort — VelocityCSV";
        Width = 650;
        Height = 430;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(15, 23, 42));
        Foreground = new SolidColorBrush(Color.FromRgb(241, 245, 249));

        var root = new Grid { Margin = new Thickness(20, 16, 20, 16) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Header
        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        header.Children.Add(new TextBlock
        {
            Text = "Multi-Column Sort",
            FontSize = 18,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(Color.FromRgb(56, 189, 248))
        });
        header.Children.Add(new TextBlock
        {
            Text = "Tip: You can also click any column header to sort, and Shift+Click additional headers to add tie-breaker levels.",
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
            Margin = new Thickness(0, 3, 0, 0),
            TextWrapping = TextWrapping.Wrap
        });
        Grid.SetRow(header, 0);
        root.Children.Add(header);

        // Toolbar (+ Add Level, Clear All)
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
        var addBtn = new Button
        {
            Content = "+ Add Sort Level",
            Padding = new Thickness(12, 5, 12, 5),
            Style = (Style)Application.Current.FindResource("ToolbarButtonStyle")
        };
        addBtn.Click += (_, _) => AddSortLevelRow(PickNextUnusedColumn(), SortDirection.Ascending, SortValueMode.Auto);

        var clearBtn = new Button
        {
            Content = "Clear All Levels",
            Padding = new Thickness(12, 5, 12, 5),
            Margin = new Thickness(8, 0, 0, 0),
            Style = (Style)Application.Current.FindResource("ToolbarButtonStyle")
        };
        clearBtn.Click += (_, _) =>
        {
            _rows.Clear();
            _rowsPanel?.Children.Clear();
        };

        bar.Children.Add(addBtn);
        bar.Children.Add(clearBtn);
        Grid.SetRow(bar, 1);
        root.Children.Add(bar);

        // Scrollable levels container
        _rowsPanel = new StackPanel();
        var scroller = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = _rowsPanel
        };
        var border = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(11, 17, 32)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(42, 57, 80)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10),
            Child = scroller
        };
        Grid.SetRow(border, 2);
        root.Children.Add(border);

        if (currentCriteria.Count > 0)
        {
            foreach (var c in currentCriteria)
            {
                AddSortLevelRow(c.ColumnIndex, c.Direction, c.Mode);
            }
        }
        else if (_columnHeaders.Length > 0)
        {
            AddSortLevelRow(0, SortDirection.Ascending, SortValueMode.Auto);
        }

        // Footer
        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0)
        };
        var cancelBtn = new Button
        {
            Content = "Cancel",
            Width = 86,
            Height = 32,
            Style = (Style)Application.Current.FindResource("ToolbarButtonStyle"),
            IsCancel = true
        };
        var applyBtn = new Button
        {
            Content = "Apply Sort",
            Width = 120,
            Height = 32,
            Margin = new Thickness(8, 0, 0, 0),
            Style = (Style)Application.Current.FindResource("AccentButtonStyle"),
            IsDefault = true
        };
        applyBtn.Click += ApplyBtn_Click;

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

    private void AddSortLevelRow(int colIndex, SortDirection dir, SortValueMode mode)
    {
        if (_columnHeaders.Length == 0) return;

        var rowGrid = new Grid { Margin = new Thickness(0, 0, 0, 4) };
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(72) });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(165) });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(145) });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var label = new TextBlock
        {
            Text = _rows.Count == 0 ? "Sort by:" : "Then by:",
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
            FontWeight = FontWeights.SemiBold,
            FontSize = 12.5
        };
        Grid.SetColumn(label, 0);
        rowGrid.Children.Add(label);

        var colBox = new ComboBox { Margin = new Thickness(0, 0, 8, 0) };
        for (int c = 0; c < _columnHeaders.Length; c++)
        {
            string letter = CsvDialect.GetExcelColumnName(c);
            string title = _columnHeaders[c] == letter ? $"Column {letter}" : $"{letter}: {_columnHeaders[c]}";
            colBox.Items.Add(title);
        }
        colBox.SelectedIndex = Math.Clamp(colIndex, 0, _columnHeaders.Length - 1);
        Grid.SetColumn(colBox, 1);
        rowGrid.Children.Add(colBox);

        var modeBox = new ComboBox { Margin = new Thickness(0, 0, 8, 0) };
        modeBox.Items.Add("Auto (Num / Date / Text)");
        modeBox.Items.Add("Numeric");
        modeBox.Items.Add("Text (Ignore Case)");
        modeBox.Items.Add("Text (Case-Sensitive)");
        modeBox.SelectedIndex = mode switch
        {
            SortValueMode.Numeric => 1,
            SortValueMode.TextIgnoreCase => 2,
            SortValueMode.TextCaseSensitive => 3,
            _ => 0
        };
        Grid.SetColumn(modeBox, 2);
        rowGrid.Children.Add(modeBox);

        var dirBox = new ComboBox { Margin = new Thickness(0, 0, 8, 0) };
        dirBox.Items.Add("▲ Ascending");
        dirBox.Items.Add("▼ Descending");
        dirBox.SelectedIndex = dir == SortDirection.Descending ? 1 : 0;
        Grid.SetColumn(dirBox, 3);
        rowGrid.Children.Add(dirBox);

        var container = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(19, 28, 49)),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(10, 7, 10, 7),
            Margin = new Thickness(0, 0, 0, 6),
            Child = rowGrid
        };

        SortRowControls? entry = null;
        var removeBtn = new Button
        {
            Content = "✕",
            Padding = new Thickness(8, 3, 8, 3),
            Style = (Style)Application.Current.FindResource("ToolbarButtonStyle"),
            ToolTip = "Remove this sort level"
        };
        removeBtn.Click += (_, _) =>
        {
            if (entry == null) return;
            _rows.Remove(entry);
            _rowsPanel.Children.Remove(container);
            RefreshRowLabels();
        };
        Grid.SetColumn(removeBtn, 4);
        rowGrid.Children.Add(removeBtn);

        entry = new SortRowControls
        {
            ColumnBox = colBox,
            ModeBox = modeBox,
            DirectionBox = dirBox,
            RowContainer = container
        };
        _rows.Add(entry);
        _rowsPanel.Children.Add(container);
    }

    private void RefreshRowLabels()
    {
        for (int i = 0; i < _rows.Count; i++)
        {
            if (_rows[i].RowContainer.Child is Grid g && g.Children[0] is TextBlock tb)
            {
                tb.Text = i == 0 ? "Sort by:" : "Then by:";
            }
        }
    }

    private void ApplyBtn_Click(object sender, RoutedEventArgs e)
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
        DialogResult = true;
    }
}
