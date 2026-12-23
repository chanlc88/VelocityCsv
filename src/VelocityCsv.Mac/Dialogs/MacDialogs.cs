using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using VelocityCsv.Core;

namespace VelocityCsv.Mac.Dialogs;

public enum PromptChoice
{
    Yes,
    No,
    Cancel
}

public static class MacMessageBox
{
    public static async Task ShowInfoAsync(Window owner, string title, string message)
    {
        var win = CreateBaseDialog(owner, title, 440, 200);
        var root = new Grid
        {
            Margin = new Thickness(22, 18, 22, 18),
            RowDefinitions = new RowDefinitions("*,Auto")
        };

        var txt = new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brush.Parse("#E2E8F0"),
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetRow(txt, 0);
        root.Children.Add(txt);

        var okBtn = new Button
        {
            Content = "OK",
            Width = 90,
            HorizontalAlignment = HorizontalAlignment.Right,
            HorizontalContentAlignment = HorizontalAlignment.Center
        };
        okBtn.Classes.Add("accent");
        okBtn.Click += (_, _) => win.Close();
        Grid.SetRow(okBtn, 1);
        root.Children.Add(okBtn);

        win.Content = root;
        await win.ShowDialog(owner);
    }

    public static async Task<PromptChoice> AskYesNoCancelAsync(Window owner, string title, string message)
    {
        PromptChoice result = PromptChoice.Cancel;
        var win = CreateBaseDialog(owner, title, 460, 195);
        var root = new Grid
        {
            Margin = new Thickness(22, 18, 22, 18),
            RowDefinitions = new RowDefinitions("*,Auto")
        };

        var txt = new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brush.Parse("#E2E8F0"),
            FontSize = 13.5,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetRow(txt, 0);
        root.Children.Add(txt);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8
        };

        var cancelBtn = new Button { Content = "Cancel", Width = 86, HorizontalContentAlignment = HorizontalAlignment.Center };
        cancelBtn.Classes.Add("toolbar");
        cancelBtn.Click += (_, _) => { result = PromptChoice.Cancel; win.Close(); };

        var noBtn = new Button { Content = "Don't Save", Width = 98, HorizontalContentAlignment = HorizontalAlignment.Center };
        noBtn.Classes.Add("toolbar");
        noBtn.Click += (_, _) => { result = PromptChoice.No; win.Close(); };

        var yesBtn = new Button { Content = "Save", Width = 86, HorizontalContentAlignment = HorizontalAlignment.Center };
        yesBtn.Classes.Add("accent");
        yesBtn.Click += (_, _) => { result = PromptChoice.Yes; win.Close(); };

        buttons.Children.Add(cancelBtn);
        buttons.Children.Add(noBtn);
        buttons.Children.Add(yesBtn);
        Grid.SetRow(buttons, 1);
        root.Children.Add(buttons);

        win.Content = root;
        await win.ShowDialog(owner);
        return result;
    }

    public static async Task<string?> PromptInputAsync(Window owner, string title, string prompt, string defaultValue = "")
    {
        string? output = null;
        var win = CreateBaseDialog(owner, title, 430, 185);
        var root = new StackPanel { Margin = new Thickness(20, 16, 20, 16), Spacing = 10 };

        root.Children.Add(new TextBlock
        {
            Text = prompt,
            FontSize = 13,
            Foreground = Brush.Parse("#CBD5E1"),
            TextWrapping = TextWrapping.Wrap
        });

        var box = new TextBox { Text = defaultValue };
        box.Classes.Add("dark");
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                output = box.Text;
                win.Close();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                output = null;
                win.Close();
                e.Handled = true;
            }
        };
        root.Children.Add(box);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Thickness(0, 6, 0, 0)
        };

        var cancelBtn = new Button { Content = "Cancel", Width = 84, HorizontalContentAlignment = HorizontalAlignment.Center };
        cancelBtn.Classes.Add("toolbar");
        cancelBtn.Click += (_, _) => { output = null; win.Close(); };

        var okBtn = new Button { Content = "OK", Width = 84, HorizontalContentAlignment = HorizontalAlignment.Center };
        okBtn.Classes.Add("accent");
        okBtn.Click += (_, _) => { output = box.Text; win.Close(); };

        buttons.Children.Add(cancelBtn);
        buttons.Children.Add(okBtn);
        root.Children.Add(buttons);

        win.Content = root;
        win.Opened += (_, _) =>
        {
            box.Focus();
            box.SelectAll();
        };

        await win.ShowDialog(owner);
        return output;
    }

    internal static Window CreateBaseDialog(Window owner, string title, double width, double height) => new()
    {
        Title = title,
        Width = width,
        Height = height,
        CanResize = false,
        WindowStartupLocation = WindowStartupLocation.CenterOwner,
        Background = Brush.Parse("#0F172A"),
        Foreground = Brush.Parse("#F1F5F9"),
        Icon = App.SharedWindowIcon
    };
}

public sealed class MacAboutDialog : Window
{
    public MacAboutDialog()
    {
        Title = "About VelocityCSV";
        Width = 480;
        Height = 310;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Brush.Parse("#0F172A");
        Foreground = Brush.Parse("#F1F5F9");
        Icon = App.SharedWindowIcon;

        var root = new Grid
        {
            Margin = new Thickness(24, 22, 24, 18),
            RowDefinitions = new RowDefinitions("Auto,*,Auto")
        };

        var top = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, Margin = new Thickness(0, 0, 0, 16) };
        if (App.SharedLogoBitmap != null)
        {
            top.Children.Add(new Image { Source = App.SharedLogoBitmap, Width = 66, Height = 66 });
        }

        var titleStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 3 };
        titleStack.Children.Add(new TextBlock
        {
            Text = "VelocityCSV",
            FontSize = 22,
            FontWeight = FontWeight.Bold,
            Foreground = Brush.Parse("#38BDF8")
        });
        string osArch = $"{(OperatingSystem.IsMacOS() ? "macOS" : Environment.OSVersion.Platform.ToString())} ({System.Runtime.InteropServices.RuntimeInformation.OSArchitecture})";
        titleStack.Children.Add(new TextBlock
        {
            Text = $"Version {MacSelfUpdateCoordinator.CurrentVersionDisplay} — {osArch}",
            FontSize = 12.5,
            Foreground = Brush.Parse("#94A3B8")
        });
        top.Children.Add(titleStack);
        Grid.SetRow(top, 0);
        root.Children.Add(top);

        var body = new TextBlock
        {
            Text = "High-throughput CSV & TSV editor engineered for multi-gigabyte (10 GB+, 100M+ row) datasets:\n\n" +
                   "• 64-bit POSIX mmap() I/O & SIMD Sparse Row Index\n" +
                   "• Multi-Core Plain-Text & Regex Search and Replace\n" +
                   "• Row Piece-Table, Multi-Step Undo/Redo & Wire-Speed Save",
            FontSize = 13,
            LineHeight = 20,
            Foreground = Brush.Parse("#CBD5E1"),
            TextWrapping = TextWrapping.Wrap
        };
        Grid.SetRow(body, 1);
        root.Children.Add(body);

        var footer = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        var ghBtn = new Button { Content = "GitHub Repository" };
        ghBtn.Classes.Add("toolbar");
        ghBtn.Click += (_, _) => OpenUrl($"https://github.com/{AppUpdateChecker.RepoOwner}/{AppUpdateChecker.RepoName}");
        DockPanel.SetDock(ghBtn, Dock.Left);
        footer.Children.Add(ghBtn);

        var okBtn = new Button
        {
            Content = "OK",
            Width = 88,
            HorizontalAlignment = HorizontalAlignment.Right,
            HorizontalContentAlignment = HorizontalAlignment.Center
        };
        okBtn.Classes.Add("accent");
        okBtn.Click += (_, _) => Close();
        footer.Children.Add(okBtn);

        Grid.SetRow(footer, 2);
        root.Children.Add(footer);

        Content = root;
    }

    internal static void OpenUrl(string url)
    {
        try
        {
            if (OperatingSystem.IsMacOS())
            {
                Process.Start(new ProcessStartInfo("open", url) { UseShellExecute = false });
            }
            else
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
        }
        catch { }
    }
}

public sealed class MacUpdateDialog : Window
{
    private readonly Func<Task<bool>> _confirmCanRestartApp;
    private readonly TextBlock _headlineText;
    private readonly TextBlock _subheadText;
    private readonly TextBox _notesBox;
    private readonly ProgressBar _progressBar;
    private readonly TextBlock _progressLabel;
    private readonly Button _actionBtn;
    private readonly Button _closeBtn;

    private UpdateCheckResult? _currentResult;
    private CancellationTokenSource? _cts;
    private bool _isDownloading;

    public MacUpdateDialog(Func<Task<bool>> confirmCanRestartApp, UpdateCheckResult? prefetched = null)
    {
        _confirmCanRestartApp = confirmCanRestartApp;
        _currentResult = prefetched;

        Title = "Check for Updates — VelocityCSV";
        Width = 560;
        Height = 430;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Brush.Parse("#0F172A");
        Foreground = Brush.Parse("#F1F5F9");
        Icon = App.SharedWindowIcon;

        var root = new Grid
        {
            Margin = new Thickness(22, 18, 22, 18),
            RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto")
        };

        var headerRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14, Margin = new Thickness(0, 0, 0, 12) };
        if (App.SharedLogoBitmap != null)
        {
            headerRow.Children.Add(new Image { Source = App.SharedLogoBitmap, Width = 46, Height = 46 });
        }

        var headerText = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 3 };
        _headlineText = new TextBlock
        {
            Text = "Checking for updates...",
            FontSize = 18,
            FontWeight = FontWeight.Bold,
            Foreground = Brush.Parse("#38BDF8")
        };
        _subheadText = new TextBlock
        {
            Text = $"Installed version: v{MacSelfUpdateCoordinator.CurrentVersionDisplay}",
            FontSize = 12.5,
            Foreground = Brush.Parse("#94A3B8")
        };
        headerText.Children.Add(_headlineText);
        headerText.Children.Add(_subheadText);
        headerRow.Children.Add(headerText);
        Grid.SetRow(headerRow, 0);
        root.Children.Add(headerRow);

        _notesBox = new TextBox
        {
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Background = Brush.Parse("#0B1120"),
            Foreground = Brush.Parse("#E2E8F0"),
            BorderBrush = Brush.Parse("#2A3950"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10),
            FontSize = 12.5,
            Text = "Contacting GitHub Releases..."
        };
        Grid.SetRow(_notesBox, 1);
        root.Children.Add(_notesBox);

        var progPanel = new StackPanel { Margin = new Thickness(0, 10, 0, 4), Spacing = 5 };
        _progressBar = new ProgressBar
        {
            Height = 8,
            Minimum = 0,
            Maximum = 100,
            IsIndeterminate = true,
            IsVisible = false
        };
        _progressLabel = new TextBlock
        {
            Text = "",
            FontSize = 12,
            Foreground = Brush.Parse("#94A3B8"),
            IsVisible = false
        };
        progPanel.Children.Add(_progressBar);
        progPanel.Children.Add(_progressLabel);
        Grid.SetRow(progPanel, 2);
        root.Children.Add(progPanel);

        var footer = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        var ghBtn = new Button { Content = "View on GitHub" };
        ghBtn.Classes.Add("toolbar");
        ghBtn.Click += (_, _) => MacAboutDialog.OpenUrl(_currentResult?.LatestRelease?.HtmlUrl ?? AppUpdateChecker.ReleasesPageUrl);
        DockPanel.SetDock(ghBtn, Dock.Left);
        footer.Children.Add(ghBtn);

        var rightBtns = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8
        };

        _closeBtn = new Button { Content = "Close", Width = 90, HorizontalContentAlignment = HorizontalAlignment.Center };
        _closeBtn.Classes.Add("toolbar");
        _closeBtn.Click += (_, _) =>
        {
            _cts?.Cancel();
            Close();
        };

        _actionBtn = new Button
        {
            Content = "Check Again",
            MinWidth = 175,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            IsEnabled = false
        };
        _actionBtn.Classes.Add("accent");
        _actionBtn.Click += ActionBtn_Click;

        rightBtns.Children.Add(_closeBtn);
        rightBtns.Children.Add(_actionBtn);
        footer.Children.Add(rightBtns);
        Grid.SetRow(footer, 3);
        root.Children.Add(footer);

        Content = root;

        Opened += async (_, _) =>
        {
            if (_currentResult.HasValue)
                RenderResult(_currentResult.Value);
            else
                await RunCheckAsync();
        };

        Closed += (_, _) =>
        {
            _cts?.Cancel();
            _cts?.Dispose();
        };
    }

    private async Task RunCheckAsync()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();

        _actionBtn.IsEnabled = false;
        _headlineText.Text = "Checking for updates...";
        _headlineText.Foreground = Brush.Parse("#38BDF8");
        _progressBar.IsIndeterminate = true;
        _progressBar.IsVisible = true;
        _progressLabel.IsVisible = false;

        try
        {
            UpdateCheckResult res = await AppUpdateChecker.CheckForUpdatesAsync(
                MacSelfUpdateCoordinator.CurrentVersion,
                _cts.Token);
            _currentResult = res;
            RenderResult(res);
        }
        catch (OperationCanceledException) { }
    }

    private void RenderResult(UpdateCheckResult res)
    {
        _progressBar.IsVisible = false;
        _progressLabel.IsVisible = false;

        if (!string.IsNullOrEmpty(res.ErrorMessage))
        {
            _headlineText.Text = "Could not check for updates";
            _headlineText.Foreground = Brush.Parse("#F87171");
            _notesBox.Text = res.ErrorMessage;
            _actionBtn.Content = "Retry Check";
            _actionBtn.IsEnabled = true;
            return;
        }

        ReleaseUpdateInfo? rel = res.LatestRelease;
        if (res.IsUpdateAvailable && rel != null)
        {
            string sizeStr = rel.AssetSizeBytes > 0 ? $"  ·  {rel.AssetSizeBytes / (1024.0 * 1024.0):F1} MB" : "";
            _headlineText.Text = $"Update Available: {rel.ReleaseTitle}";
            _headlineText.Foreground = Brush.Parse("#34D399");
            _subheadText.Text = $"Installed: v{MacSelfUpdateCoordinator.CurrentVersionDisplay}  →  Latest: {rel.TagName}{sizeStr}";
            _notesBox.Text = string.IsNullOrWhiteSpace(rel.ReleaseNotes)
                ? $"A newer version ({rel.TagName}) is available."
                : rel.ReleaseNotes;

            bool canSelfUpdate = OperatingSystem.IsMacOS() &&
                                 !string.IsNullOrEmpty(rel.AssetDownloadUrl) &&
                                 MacSelfUpdateCoordinator.GetCurrentAppBundlePath() != null;

            _actionBtn.Content = canSelfUpdate ? $"Download & Install {rel.TagName}" : "Open Release Download";
            _actionBtn.IsEnabled = true;
        }
        else
        {
            _headlineText.Text = "You're up to date!";
            _headlineText.Foreground = Brush.Parse("#34D399");
            _subheadText.Text = $"Installed version: v{MacSelfUpdateCoordinator.CurrentVersionDisplay}";
            _notesBox.Text = !string.IsNullOrWhiteSpace(rel?.ReleaseNotes)
                ? $"Current Release Notes ({rel.TagName}):\n\n{rel.ReleaseNotes}"
                : "VelocityCSV is running the latest available version.";
            _actionBtn.Content = "Check Again";
            _actionBtn.IsEnabled = true;
        }
    }

    private async void ActionBtn_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_isDownloading) return;

        if (_currentResult is { IsUpdateAvailable: true, LatestRelease: { } rel })
        {
            if (!OperatingSystem.IsMacOS() ||
                string.IsNullOrEmpty(rel.AssetDownloadUrl) ||
                MacSelfUpdateCoordinator.GetCurrentAppBundlePath() == null)
            {
                MacAboutDialog.OpenUrl(rel.HtmlUrl);
                return;
            }

            if (!await _confirmCanRestartApp())
            {
                return;
            }

            _isDownloading = true;
            _actionBtn.IsEnabled = false;
            _closeBtn.Content = "Cancel";
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = new CancellationTokenSource();

            _progressBar.IsIndeterminate = false;
            _progressBar.Value = 0;
            _progressBar.IsVisible = true;
            _progressLabel.Text = "Starting download...";
            _progressLabel.IsVisible = true;

            var prog = new Progress<(long Rec, long Tot)>(p =>
            {
                double recMb = p.Rec / (1024.0 * 1024.0);
                if (p.Tot > 0)
                {
                    double totMb = p.Tot / (1024.0 * 1024.0);
                    double pct = 100.0 * p.Rec / p.Tot;
                    _progressBar.IsIndeterminate = false;
                    _progressBar.Value = Math.Clamp(pct, 0, 100);
                    _progressLabel.Text = $"Downloading {rel.AssetFileName}: {recMb:F1} MB / {totMb:F1} MB ({pct:F0}%)...";
                }
                else
                {
                    _progressBar.IsIndeterminate = true;
                    _progressLabel.Text = $"Downloading {recMb:F1} MB...";
                }
            });

            try
            {
                var (workDir, appBundle) = await MacSelfUpdateCoordinator.DownloadAndExtractMacUpdateAsync(rel, prog, _cts.Token);
                _progressLabel.Text = "Update verified! Replacing VelocityCSV.app and restarting...";
                await Task.Delay(350);
                MacSelfUpdateCoordinator.ApplyMacAppBundleUpdateAndShutdown(workDir, appBundle);
            }
            catch (OperationCanceledException)
            {
                _isDownloading = false;
                _closeBtn.Content = "Close";
                _actionBtn.IsEnabled = true;
                _progressBar.IsVisible = false;
                _progressLabel.Text = "Update download cancelled.";
            }
            catch (Exception ex)
            {
                _isDownloading = false;
                _closeBtn.Content = "Close";
                _actionBtn.IsEnabled = true;
                _progressBar.IsVisible = false;
                _progressLabel.Foreground = Brush.Parse("#F87171");
                _progressLabel.Text = $"Update failed: {ex.Message}";
            }
        }
        else
        {
            await RunCheckAsync();
        }
    }
}
