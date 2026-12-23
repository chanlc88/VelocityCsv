using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using VelocityCsv.Core;

namespace VelocityCsv.App.Dialogs;

/// <summary>
/// Custom dark About dialog showcasing the VelocityCSV icon, version, and engine capabilities.
/// </summary>
public sealed class AboutDialog : Window
{
    public AboutDialog(Window owner)
    {
        WindowThemeHelper.ApplyDarkTitleBar(this);
        Owner = owner;
        Title = "About VelocityCSV";
        Width = 470;
        Height = 310;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(15, 23, 42));
        Foreground = new SolidColorBrush(Color.FromRgb(241, 245, 249));

        var root = new Grid { Margin = new Thickness(24, 22, 24, 18) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Top Brand Row
        var topPanel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 16) };
        Image logo = WindowThemeHelper.CreateLogoImage(68);
        logo.Margin = new Thickness(0, 0, 16, 0);
        topPanel.Children.Add(logo);

        var titleStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(new TextBlock
        {
            Text = "VelocityCSV",
            FontSize = 22,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(Color.FromRgb(56, 189, 248))
        });
        titleStack.Children.Add(new TextBlock
        {
            Text = $"Version {SelfUpdateCoordinator.CurrentVersionDisplay} (64-bit Self-Contained Windows Build)",
            FontSize = 12.5,
            Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
            Margin = new Thickness(0, 3, 0, 0)
        });
        topPanel.Children.Add(titleStack);
        Grid.SetRow(topPanel, 0);
        root.Children.Add(topPanel);

        // Highlights Body
        var body = new TextBlock
        {
            Text = "High-throughput CSV & TSV editor engineered for multi-gigabyte (10 GB+, 100M+ row) datasets:\n\n" +
                   "• 64-bit Memory-Mapped I/O & SIMD Sparse Row Index\n" +
                   "• Multi-Core Plain-Text & Regex Search and Replace\n" +
                   "• Row Piece-Table, Multi-Step Undo/Redo & Wire-Speed Save",
            FontSize = 12.8,
            LineHeight = 20,
            Foreground = new SolidColorBrush(Color.FromRgb(203, 213, 225)),
            TextWrapping = TextWrapping.Wrap
        };
        Grid.SetRow(body, 1);
        root.Children.Add(body);

        // Footer Buttons
        var footer = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        var repoBtn = new Button
        {
            Content = "GitHub Repository",
            Padding = new Thickness(12, 5, 12, 5),
            Style = (Style)Application.Current.FindResource("ToolbarButtonStyle"),
            HorizontalAlignment = HorizontalAlignment.Left
        };
        repoBtn.Click += (_, _) =>
        {
            try
            {
                Process.Start(new ProcessStartInfo($"https://github.com/{AppUpdateChecker.RepoOwner}/{AppUpdateChecker.RepoName}")
                {
                    UseShellExecute = true
                });
            }
            catch { }
        };
        DockPanel.SetDock(repoBtn, Dock.Left);
        footer.Children.Add(repoBtn);

        var okBtn = new Button
        {
            Content = "OK",
            Width = 88,
            Height = 32,
            HorizontalAlignment = HorizontalAlignment.Right,
            Style = (Style)Application.Current.FindResource("AccentButtonStyle"),
            IsDefault = true,
            IsCancel = true
        };
        okBtn.Click += (_, _) => Close();
        footer.Children.Add(okBtn);

        Grid.SetRow(footer, 2);
        root.Children.Add(footer);

        Content = root;
    }
}
