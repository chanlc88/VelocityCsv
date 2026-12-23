using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using VelocityCsv.Core;

namespace VelocityCsv.App.Dialogs;

public enum EncodingActionKind
{
    None,
    ReopenWithEncoding,
    ConvertOnSave
}

public sealed class EncodingDialog : Window
{
    private readonly ListBox _listBox;
    public CsvEncodingOption? SelectedEncoding => _listBox.SelectedItem as CsvEncodingOption;
    public EncodingActionKind ChosenAction { get; private set; } = EncodingActionKind.None;

    public EncodingDialog(Window owner, CsvEncodingOption currentSource, CsvEncodingOption currentSaveTarget, bool canReopenFromDisk)
    {
        WindowThemeHelper.ApplyDarkTitleBar(this);
        Owner = owner;
        Title = "File Encoding — VelocityCSV";
        Width = 500;
        Height = 460;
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
            Text = "Character Encoding",
            FontSize = 18,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(Color.FromRgb(56, 189, 248))
        });

        string statusLine = currentSource.Id == currentSaveTarget.Id
            ? $"Current encoding: {currentSource.DisplayName}"
            : $"Decoded as: {currentSource.DisplayName}  →  Will save as: {currentSaveTarget.DisplayName}";

        header.Children.Add(new TextBlock
        {
            Text = statusLine,
            FontSize = 12.5,
            Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
            Margin = new Thickness(0, 4, 0, 0)
        });
        Grid.SetRow(header, 0);
        root.Children.Add(header);

        _listBox = new ListBox
        {
            Background = new SolidColorBrush(Color.FromRgb(11, 17, 32)),
            Foreground = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(42, 57, 80)),
            BorderThickness = new Thickness(1),
            FontSize = 13,
            ItemsSource = CsvEncodingService.SupportedEncodings
        };

        CsvEncodingOption match = CsvEncodingService.SupportedEncodings
            .FirstOrDefault(e => e.Id == currentSaveTarget.Id)
            ?? CsvEncodingService.SupportedEncodings[0];
        _listBox.SelectedItem = match;

        Grid.SetRow(_listBox, 1);
        root.Children.Add(_listBox);

        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0)
        };

        var cancelBtn = new Button
        {
            Content = "Cancel",
            Width = 80,
            Height = 32,
            Style = (Style)Application.Current.FindResource("ToolbarButtonStyle"),
            IsCancel = true
        };

        var reopenBtn = new Button
        {
            Content = "Reopen with Encoding",
            Padding = new Thickness(12, 5, 12, 5),
            Height = 32,
            Margin = new Thickness(8, 0, 0, 0),
            Style = (Style)Application.Current.FindResource("ToolbarButtonStyle"),
            IsEnabled = canReopenFromDisk,
            ToolTip = "Re-decode the raw file bytes on disk using the selected encoding"
        };
        reopenBtn.Click += (_, _) =>
        {
            if (SelectedEncoding == null) return;
            ChosenAction = EncodingActionKind.ReopenWithEncoding;
            DialogResult = true;
        };

        var convertBtn = new Button
        {
            Content = "Convert on Save",
            Padding = new Thickness(14, 5, 14, 5),
            Height = 32,
            Margin = new Thickness(8, 0, 0, 0),
            Style = (Style)Application.Current.FindResource("AccentButtonStyle"),
            IsDefault = true,
            ToolTip = "Keep current decoded text and write the file using this encoding when saving"
        };
        convertBtn.Click += (_, _) =>
        {
            if (SelectedEncoding == null) return;
            ChosenAction = EncodingActionKind.ConvertOnSave;
            DialogResult = true;
        };

        footer.Children.Add(cancelBtn);
        footer.Children.Add(reopenBtn);
        footer.Children.Add(convertBtn);
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);

        Content = root;
    }
}
