using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using VelocityCsv.Core;

namespace VelocityCsv.App.Dialogs;

/// <summary>
/// Interactive Undo / Redo History Stack viewer allowing multi-step Undo or Redo jumps.
/// </summary>
public sealed class UndoHistoryDialog : Window
{
    private sealed record StackDisplayRow(bool IsUndo, int Steps, string Label)
    {
        public override string ToString() => Label;
    }

    private readonly ListBox _undoList;
    private readonly ListBox _redoList;

    public bool SelectedIsUndo { get; private set; }
    public int SelectedSteps { get; private set; }

    public UndoHistoryDialog(
        Window owner,
        IReadOnlyList<UndoHistoryItem> undoItems,
        IReadOnlyList<UndoHistoryItem> redoItems)
    {
        WindowThemeHelper.ApplyDarkTitleBar(this);
        Owner = owner;
        Title = "Undo / Redo History Stack — VelocityCSV";
        Width = 600;
        Height = 440;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(15, 23, 42));
        Foreground = new SolidColorBrush(Color.FromRgb(241, 245, 249));

        var root = new Grid { Margin = new Thickness(20, 16, 20, 16) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        header.Children.Add(new TextBlock
        {
            Text = "Undo / Redo Stack",
            FontSize = 18,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(Color.FromRgb(56, 189, 248))
        });
        header.Children.Add(new TextBlock
        {
            Text = "Select any entry and click Jump (or double-click it) to undo or redo multiple steps at once.",
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
            Margin = new Thickness(0, 3, 0, 0)
        });
        Grid.SetRow(header, 0);
        root.Children.Add(header);

        var cols = new Grid();
        cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // Left: Undo Stack
        var undoPanel = new Grid();
        undoPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        undoPanel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        undoPanel.Children.Add(new TextBlock
        {
            Text = $"↶ Undo Stack ({undoItems.Count})",
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(203, 213, 225)),
            Margin = new Thickness(0, 0, 0, 6)
        });

        _undoList = new ListBox
        {
            Background = new SolidColorBrush(Color.FromRgb(11, 17, 32)),
            Foreground = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(42, 57, 80)),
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
        _undoList.MouseDoubleClick += (_, _) => TryAcceptSelection();
        Grid.SetRow(_undoList, 1);
        undoPanel.Children.Add(_undoList);
        Grid.SetColumn(undoPanel, 0);
        cols.Children.Add(undoPanel);

        // Right: Redo Stack
        var redoPanel = new Grid();
        redoPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        redoPanel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        redoPanel.Children.Add(new TextBlock
        {
            Text = $"↷ Redo Stack ({redoItems.Count})",
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(203, 213, 225)),
            Margin = new Thickness(0, 0, 0, 6)
        });

        _redoList = new ListBox
        {
            Background = new SolidColorBrush(Color.FromRgb(11, 17, 32)),
            Foreground = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(42, 57, 80)),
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
        _redoList.MouseDoubleClick += (_, _) => TryAcceptSelection();
        Grid.SetRow(_redoList, 1);
        redoPanel.Children.Add(_redoList);
        Grid.SetColumn(redoPanel, 2);
        cols.Children.Add(redoPanel);

        if (_undoList.Items.Count > 0) _undoList.SelectedIndex = 0;
        else if (_redoList.Items.Count > 0) _redoList.SelectedIndex = 0;

        Grid.SetRow(cols, 1);
        root.Children.Add(cols);

        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0)
        };
        var closeBtn = new Button
        {
            Content = "Close",
            Width = 86,
            Height = 32,
            Style = (Style)Application.Current.FindResource("ToolbarButtonStyle"),
            IsCancel = true
        };
        var jumpBtn = new Button
        {
            Content = "Jump to Selected State",
            Padding = new Thickness(14, 5, 14, 5),
            Height = 32,
            Margin = new Thickness(8, 0, 0, 0),
            Style = (Style)Application.Current.FindResource("AccentButtonStyle"),
            IsDefault = true,
            IsEnabled = undoItems.Count > 0 || redoItems.Count > 0
        };
        jumpBtn.Click += (_, _) => TryAcceptSelection();

        footer.Children.Add(closeBtn);
        footer.Children.Add(jumpBtn);
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);

        Content = root;
    }

    private void TryAcceptSelection()
    {
        StackDisplayRow? chosen = (_undoList.SelectedItem as StackDisplayRow) ?? (_redoList.SelectedItem as StackDisplayRow);
        if (chosen == null) return;
        SelectedIsUndo = chosen.IsUndo;
        SelectedSteps = chosen.Steps;
        DialogResult = true;
    }
}
