using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using VelocityCsv.Core;

namespace VelocityCsv.App.Dialogs;

/// <summary>
/// Dark-themed Software Update window that checks GitHub Releases, displays release notes,
/// downloads the verified single-file payload with progress, and applies the update seamlessly.
/// </summary>
public sealed class UpdateDialog : Window
{
    private readonly Func<bool> _confirmCanRestartApp;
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

    public UpdateDialog(Window owner, Func<bool> confirmCanRestartApp, UpdateCheckResult? prefetchedResult = null)
    {
        WindowThemeHelper.ApplyDarkTitleBar(this);
        Owner = owner;
        _confirmCanRestartApp = confirmCanRestartApp;
        _currentResult = prefetchedResult;

        Title = "Check for Updates — VelocityCSV";
        Width = 560;
        Height = 430;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(15, 23, 42));
        Foreground = new SolidColorBrush(Color.FromRgb(241, 245, 249));

        var root = new Grid { Margin = new Thickness(22, 18, 22, 18) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Header with VelocityCSV icon
        var headerRow = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        Image logoImg = WindowThemeHelper.CreateLogoImage(46);
        logoImg.Margin = new Thickness(0, 0, 14, 0);
        DockPanel.SetDock(logoImg, Dock.Left);
        headerRow.Children.Add(logoImg);

        var header = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        _headlineText = new TextBlock
        {
            Text = "Checking for updates...",
            FontSize = 18,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(Color.FromRgb(56, 189, 248))
        };
        _subheadText = new TextBlock
        {
            Text = $"Installed version: v{SelfUpdateCoordinator.CurrentVersionDisplay}",
            FontSize = 12.5,
            Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
            Margin = new Thickness(0, 4, 0, 0)
        };
        header.Children.Add(_headlineText);
        header.Children.Add(_subheadText);
        headerRow.Children.Add(header);
        Grid.SetRow(headerRow, 0);
        root.Children.Add(headerRow);

        // Release notes viewer
        var notesBorder = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(11, 17, 32)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(42, 57, 80)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10)
        };
        _notesBox = new TextBox
        {
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = Brushes.Transparent,
            Foreground = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
            BorderThickness = new Thickness(0),
            FontFamily = new FontFamily("Segoe UI"),
            FontSize = 12.5,
            Text = "Contacting GitHub Releases..."
        };
        notesBorder.Child = _notesBox;
        Grid.SetRow(notesBorder, 1);
        root.Children.Add(notesBorder);

        // Progress section
        var progressPanel = new StackPanel { Margin = new Thickness(0, 12, 0, 4) };
        _progressBar = new ProgressBar
        {
            Height = 10,
            Minimum = 0,
            Maximum = 100,
            IsIndeterminate = true,
            Foreground = new SolidColorBrush(Color.FromRgb(56, 189, 248)),
            Background = new SolidColorBrush(Color.FromRgb(30, 41, 59)),
            Visibility = Visibility.Collapsed
        };
        _progressLabel = new TextBlock
        {
            Text = "",
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
            Margin = new Thickness(0, 5, 0, 0),
            Visibility = Visibility.Collapsed
        };
        progressPanel.Children.Add(_progressBar);
        progressPanel.Children.Add(_progressLabel);
        Grid.SetRow(progressPanel, 2);
        root.Children.Add(progressPanel);

        // Footer buttons
        var footer = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        var githubBtn = new Button
        {
            Content = "View on GitHub",
            Padding = new Thickness(12, 6, 12, 6),
            Style = (Style)Application.Current.FindResource("ToolbarButtonStyle"),
            HorizontalAlignment = HorizontalAlignment.Left
        };
        githubBtn.Click += (_, _) =>
        {
            string url = _currentResult?.LatestRelease?.HtmlUrl ?? AppUpdateChecker.ReleasesPageUrl;
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
        };
        DockPanel.SetDock(githubBtn, Dock.Left);
        footer.Children.Add(githubBtn);

        var rightButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };

        _closeBtn = new Button
        {
            Content = "Close",
            Width = 90,
            Height = 32,
            Style = (Style)Application.Current.FindResource("ToolbarButtonStyle")
        };
        _closeBtn.Click += (_, _) =>
        {
            _cts?.Cancel();
            Close();
        };

        _actionBtn = new Button
        {
            Content = "Check Again",
            MinWidth = 175,
            Height = 32,
            Margin = new Thickness(8, 0, 0, 0),
            Style = (Style)Application.Current.FindResource("AccentButtonStyle"),
            IsEnabled = false
        };
        _actionBtn.Click += ActionBtn_Click;

        rightButtons.Children.Add(_closeBtn);
        rightButtons.Children.Add(_actionBtn);
        footer.Children.Add(rightButtons);

        Grid.SetRow(footer, 3);
        root.Children.Add(footer);

        Content = root;

        Loaded += async (_, _) =>
        {
            if (_currentResult.HasValue)
            {
                RenderCheckResult(_currentResult.Value);
            }
            else
            {
                await RunCheckAsync();
            }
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
        _headlineText.Foreground = new SolidColorBrush(Color.FromRgb(56, 189, 248));
        _notesBox.Text = "Checking https://github.com/chanlc88/VelocityCsv/releases ...";
        _progressBar.IsIndeterminate = true;
        _progressBar.Visibility = Visibility.Visible;
        _progressLabel.Visibility = Visibility.Collapsed;

        try
        {
            UpdateCheckResult res = await AppUpdateChecker.CheckForUpdatesAsync(
                SelfUpdateCoordinator.CurrentVersion,
                _cts.Token);

            _currentResult = res;
            RenderCheckResult(res);
        }
        catch (OperationCanceledException)
        {
            // Dialog closed
        }
    }

    private void RenderCheckResult(UpdateCheckResult res)
    {
        _progressBar.Visibility = Visibility.Collapsed;
        _progressLabel.Visibility = Visibility.Collapsed;

        if (!string.IsNullOrEmpty(res.ErrorMessage))
        {
            _headlineText.Text = "Could not check for updates";
            _headlineText.Foreground = new SolidColorBrush(Color.FromRgb(248, 113, 113));
            _notesBox.Text = res.ErrorMessage;
            _actionBtn.Content = "Retry Check";
            _actionBtn.IsEnabled = true;
            return;
        }

        ReleaseUpdateInfo? rel = res.LatestRelease;
        if (res.IsUpdateAvailable && rel != null)
        {
            string sizeInfo = rel.AssetSizeBytes > 0
                ? $"  ·  Download size: {rel.AssetSizeBytes / (1024.0 * 1024.0):F1} MB"
                : "";
            string dateInfo = rel.PublishedAt.HasValue
                ? $"  ·  Published {rel.PublishedAt.Value.LocalDateTime:yyyy-MM-dd}"
                : "";

            _headlineText.Text = $"Update Available: {rel.ReleaseTitle}";
            _headlineText.Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153));
            _subheadText.Text = $"Installed: v{SelfUpdateCoordinator.CurrentVersionDisplay}  →  Latest: {rel.TagName}{sizeInfo}{dateInfo}";
            _notesBox.Text = string.IsNullOrWhiteSpace(rel.ReleaseNotes)
                ? $"A newer version ({rel.TagName}) is ready to download and install."
                : rel.ReleaseNotes;

            if (!string.IsNullOrEmpty(rel.AssetDownloadUrl))
            {
                _actionBtn.Content = $"Download & Install {rel.TagName}";
                _actionBtn.IsEnabled = true;
            }
            else
            {
                _actionBtn.Content = "Check Again";
                _actionBtn.IsEnabled = true;
            }
        }
        else
        {
            _headlineText.Text = "You're up to date!";
            _headlineText.Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153));
            string latestTag = rel?.TagName ?? $"v{SelfUpdateCoordinator.CurrentVersionDisplay}";
            _subheadText.Text = $"Installed version: v{SelfUpdateCoordinator.CurrentVersionDisplay} (Latest release: {latestTag})";
            _notesBox.Text = !string.IsNullOrWhiteSpace(rel?.ReleaseNotes)
                ? $"Current Release Notes ({rel.TagName}):\n\n{rel.ReleaseNotes}"
                : "VelocityCSV is running the latest available version.";
            _actionBtn.Content = "Check Again";
            _actionBtn.IsEnabled = true;
        }
    }

    private async void ActionBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isDownloading)
        {
            return;
        }

        if (_currentResult is { IsUpdateAvailable: true, LatestRelease: { AssetDownloadUrl: not null } release })
        {
            await DownloadAndInstallAsync(release);
        }
        else
        {
            await RunCheckAsync();
        }
    }

    private async Task DownloadAndInstallAsync(ReleaseUpdateInfo release)
    {
        // Confirm unsaved changes in MainWindow BEFORE closing to apply update
        if (!_confirmCanRestartApp())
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
        _progressBar.Visibility = Visibility.Visible;
        _progressLabel.Text = "Starting download...";
        _progressLabel.Visibility = Visibility.Visible;

        var progress = new Progress<(long Received, long Total)>(p =>
        {
            double recMb = p.Received / (1024.0 * 1024.0);
            if (p.Total > 0)
            {
                double totMb = p.Total / (1024.0 * 1024.0);
                double pct = 100.0 * p.Received / p.Total;
                _progressBar.IsIndeterminate = false;
                _progressBar.Value = Math.Clamp(pct, 0, 100);
                _progressLabel.Text = $"Downloading {release.AssetFileName ?? "update"}: {recMb:F1} MB / {totMb:F1} MB ({pct:F0}%)...";
            }
            else
            {
                _progressBar.IsIndeterminate = true;
                _progressLabel.Text = $"Downloading {recMb:F1} MB...";
            }
        });

        try
        {
            string stagedPath = await SelfUpdateCoordinator.DownloadStagedUpdateAsync(release, progress, _cts.Token);
            _progressLabel.Text = "Download verified! Applying update and restarting VelocityCSV...";
            await Task.Delay(350);

            SelfUpdateCoordinator.LaunchStagedUpdaterAndShutdown(stagedPath);
        }
        catch (OperationCanceledException)
        {
            _isDownloading = false;
            _closeBtn.Content = "Close";
            _actionBtn.IsEnabled = true;
            _progressBar.Visibility = Visibility.Collapsed;
            _progressLabel.Text = "Update download cancelled.";
        }
        catch (Exception ex)
        {
            _isDownloading = false;
            _closeBtn.Content = "Close";
            _actionBtn.IsEnabled = true;
            _progressBar.Visibility = Visibility.Collapsed;
            _progressLabel.Foreground = new SolidColorBrush(Color.FromRgb(248, 113, 113));
            _progressLabel.Text = $"Update failed: {ex.Message}";
        }
    }
}
