using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace VelocityCsv.App.Dialogs;

/// <summary>
/// Clean dark-themed modal input prompt for Go To Row, Rename Column, and Generate Test CSV.
/// </summary>
public sealed class InputDialog : Window
{
    private readonly TextBox _inputBox;
    public string InputText => _inputBox.Text;

    public InputDialog(Window owner, string title, string prompt, string defaultValue = "")
    {
        WindowThemeHelper.ApplyDarkTitleBar(this);
        Owner = owner;
        Title = title;
        Width = 420;
        Height = 185;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        Background = new SolidColorBrush(Color.FromRgb(19, 28, 49));
        Foreground = new SolidColorBrush(Color.FromRgb(241, 245, 249));

        var root = new StackPanel { Margin = new Thickness(18, 16, 18, 16) };

        root.Children.Add(new TextBlock
        {
            Text = prompt,
            FontSize = 13,
            Foreground = new SolidColorBrush(Color.FromRgb(203, 213, 225)),
            Margin = new Thickness(0, 0, 0, 10)
        });

        _inputBox = new TextBox
        {
            Text = defaultValue,
            Style = (Style)Application.Current.FindResource("DarkTextBoxStyle"),
            Height = 32
        };
        _inputBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                DialogResult = true;
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                DialogResult = false;
                e.Handled = true;
            }
        };
        root.Children.Add(_inputBox);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0)
        };

        var cancelBtn = new Button
        {
            Content = "Cancel",
            Width = 82,
            Style = (Style)Application.Current.FindResource("ToolbarButtonStyle"),
            IsCancel = true
        };
        var okBtn = new Button
        {
            Content = "OK",
            Width = 82,
            Margin = new Thickness(8, 0, 0, 0),
            Style = (Style)Application.Current.FindResource("AccentButtonStyle"),
            IsDefault = true
        };
        okBtn.Click += (_, _) => DialogResult = true;

        buttons.Children.Add(cancelBtn);
        buttons.Children.Add(okBtn);
        root.Children.Add(buttons);

        Content = root;

        Loaded += (_, _) =>
        {
            _inputBox.Focus();
            _inputBox.SelectAll();
        };
    }

    public static string? Prompt(Window owner, string title, string prompt, string defaultValue = "")
    {
        var dlg = new InputDialog(owner, title, prompt, defaultValue);
        return dlg.ShowDialog() == true ? dlg.InputText : null;
    }
}
