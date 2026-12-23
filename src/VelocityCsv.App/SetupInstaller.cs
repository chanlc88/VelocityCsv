using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace VelocityCsv.App;

/// <summary>
/// Built-in zero-dependency Windows GUI & silent installer / uninstaller.
/// When the single-file executable is distributed as VelocityCsv-Setup.exe (or run with --setup),
/// it installs itself to %LOCALAPPDATA%\Programs\VelocityCsv without duplicating runtime payloads.
/// </summary>
public static class SetupInstaller
{
    private const string UninstallRegistryKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\VelocityCsv";

    public static string DefaultInstallDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Programs",
        "VelocityCsv");

    public static bool ShouldLaunchSetupMode(string[] args)
    {
        if (args.Any(a => a.Equals("--setup", StringComparison.OrdinalIgnoreCase) ||
                          a.Equals("--silent", StringComparison.OrdinalIgnoreCase) ||
                          a.Equals("/S", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (args.Length == 0 && !string.IsNullOrEmpty(Environment.ProcessPath))
        {
            string exeName = Path.GetFileNameWithoutExtension(Environment.ProcessPath);
            // Match browser-suffixed downloads too, e.g. "VelocityCsv-Setup (1).exe" or "VelocityCsv-Setup - Copy.exe"
            if (exeName.Contains("-Setup", StringComparison.OrdinalIgnoreCase) ||
                exeName.Contains("_Setup", StringComparison.OrdinalIgnoreCase) ||
                exeName.Contains("Installer", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static string PerformInstall(
        string installDir,
        bool desktopShortcut,
        bool startMenuShortcut,
        bool fileAssoc)
    {
        string? sourceExe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(sourceExe) || !File.Exists(sourceExe))
        {
            throw new InvalidOperationException("Cannot locate running executable image.");
        }

        Directory.CreateDirectory(installDir);
        string targetExe = Path.Combine(installDir, "VelocityCsv.exe");

        if (!string.Equals(Path.GetFullPath(sourceExe), Path.GetFullPath(targetExe), StringComparison.OrdinalIgnoreCase))
        {
            File.Copy(sourceExe, targetExe, overwrite: true);
        }

        if (desktopShortcut)
        {
            string desktopLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "VelocityCSV.lnk");
            CreateWindowsShortcut(desktopLnk, targetExe, "High-speed Windows CSV Editor for multi-GB files");
        }

        if (startMenuShortcut)
        {
            string startLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "VelocityCSV.lnk");
            CreateWindowsShortcut(startLnk, targetExe, "High-speed Windows CSV Editor for multi-GB files");
        }

        if (fileAssoc)
        {
            RegisterExplorerContextMenu(".csv", targetExe);
            RegisterExplorerContextMenu(".tsv", targetExe);
        }

        using RegistryKey? key = Registry.CurrentUser.CreateSubKey(UninstallRegistryKey);
        if (key != null)
        {
            key.SetValue("DisplayName", "VelocityCSV");
            key.SetValue("DisplayVersion", SelfUpdateCoordinator.CurrentVersionDisplay);
            key.SetValue("Publisher", "VelocityCSV");
            key.SetValue("DisplayIcon", targetExe);
            key.SetValue("InstallLocation", installDir);
            key.SetValue("UninstallString", $"\"{targetExe}\" --uninstall");
            key.SetValue("NoModify", 1, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            long sizeKb = new FileInfo(targetExe).Length / 1024;
            key.SetValue("EstimatedSize", (int)sizeKb, RegistryValueKind.DWord);
        }

        return targetExe;
    }

    public static void RunUninstall(bool silent)
    {
        if (!silent)
        {
            var res = MessageBox.Show(
                "Uninstall VelocityCSV from this computer?",
                "VelocityCSV Uninstall",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (res != MessageBoxResult.Yes) return;
        }

        string installDir = DefaultInstallDirectory;
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(UninstallRegistryKey);
            if (key?.GetValue("InstallLocation") is string regDir && !string.IsNullOrWhiteSpace(regDir))
            {
                installDir = regDir;
            }

            string desktopLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "VelocityCSV.lnk");
            string startLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "VelocityCSV.lnk");
            if (File.Exists(desktopLnk)) File.Delete(desktopLnk);
            if (File.Exists(startLnk)) File.Delete(startLnk);

            Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\SystemFileAssociations\.csv\shell\VelocityCSV", throwOnMissingSubKey: false);
            Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\SystemFileAssociations\.tsv\shell\VelocityCSV", throwOnMissingSubKey: false);
            Registry.CurrentUser.DeleteSubKeyTree(UninstallRegistryKey, throwOnMissingSubKey: false);

            if (Directory.Exists(installDir))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/C ping 127.0.0.1 -n 2 > nul & rmdir /S /Q \"{installDir}\"",
                    CreateNoWindow = true,
                    UseShellExecute = false
                });
            }

            if (!silent)
            {
                MessageBox.Show("VelocityCSV has been uninstalled.", "VelocityCSV", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        catch (Exception ex)
        {
            if (!silent)
            {
                MessageBox.Show($"Uninstall encountered an error:\n{ex.Message}", "VelocityCSV Uninstall", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }

    private static void RegisterExplorerContextMenu(string ext, string exePath)
    {
        string keyPath = $@"Software\Classes\SystemFileAssociations\{ext}\shell\VelocityCSV";
        using RegistryKey? shellKey = Registry.CurrentUser.CreateSubKey(keyPath);
        shellKey?.SetValue("", "Edit with VelocityCSV");
        shellKey?.SetValue("Icon", exePath);

        using RegistryKey? cmdKey = Registry.CurrentUser.CreateSubKey(keyPath + @"\command");
        cmdKey?.SetValue("", $"\"{exePath}\" \"%1\"");
    }

    private static void CreateWindowsShortcut(string shortcutPath, string targetExe, string description)
    {
        try
        {
            Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null) return;
            dynamic? shell = Activator.CreateInstance(shellType);
            if (shell == null) return;

            dynamic shortcut = shell.CreateShortcut(shortcutPath);
            shortcut.TargetPath = targetExe;
            shortcut.WorkingDirectory = Path.GetDirectoryName(targetExe);
            shortcut.Description = description;
            shortcut.Save();
        }
        catch
        {
            // Ignore if WSH is disabled
        }
    }
}

public sealed class SetupWindow : Window
{
    private readonly TextBox _pathBox;
    private readonly CheckBox _chkDesktop;
    private readonly CheckBox _chkStartMenu;
    private readonly CheckBox _chkFileAssoc;
    private readonly Button _installBtn;
    private readonly TextBlock _statusText;
    private string? _installedExePath;

    public SetupWindow(string defaultDir)
    {
        WindowThemeHelper.ApplyDarkTitleBar(this);
        Title = "VelocityCSV Setup";
        Width = 540;
        Height = 400;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = new SolidColorBrush(Color.FromRgb(15, 23, 42));
        Foreground = new SolidColorBrush(Color.FromRgb(241, 245, 249));

        var root = new Grid { Margin = new Thickness(26, 22, 26, 22) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var headerRow = new DockPanel { Margin = new Thickness(0, 0, 0, 14) };
        Image logoImg = WindowThemeHelper.CreateLogoImage(58);
        logoImg.Margin = new Thickness(0, 0, 14, 0);
        DockPanel.SetDock(logoImg, Dock.Left);
        headerRow.Children.Add(logoImg);

        var header = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        header.Children.Add(new TextBlock
        {
            Text = "Install VelocityCSV",
            FontSize = 22,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(Color.FromRgb(56, 189, 248))
        });
        header.Children.Add(new TextBlock
        {
            Text = "Self-contained 64-bit Windows CSV Editor for multi-GB files — no external runtimes or libraries required.",
            FontSize = 12.5,
            Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
            Margin = new Thickness(0, 4, 0, 0),
            TextWrapping = TextWrapping.Wrap
        });
        headerRow.Children.Add(header);
        Grid.SetRow(headerRow, 0);
        root.Children.Add(headerRow);

        var body = new StackPanel();
        body.Children.Add(new TextBlock
        {
            Text = "Install Folder:",
            FontSize = 12.5,
            Foreground = new SolidColorBrush(Color.FromRgb(203, 213, 225)),
            Margin = new Thickness(0, 0, 0, 6)
        });

        _pathBox = new TextBox
        {
            Text = defaultDir,
            Padding = new Thickness(8, 6, 8, 6),
            Background = new SolidColorBrush(Color.FromRgb(11, 17, 32)),
            Foreground = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(51, 65, 85)),
            FontSize = 12.5,
            Margin = new Thickness(0, 0, 0, 16)
        };
        body.Children.Add(_pathBox);

        _chkDesktop = CreateCheck("Create Desktop shortcut", true);
        _chkStartMenu = CreateCheck("Create Start Menu shortcut", true);
        _chkFileAssoc = CreateCheck("Add 'Edit with VelocityCSV' to .csv and .tsv context menu", true);

        body.Children.Add(_chkDesktop);
        body.Children.Add(_chkStartMenu);
        body.Children.Add(_chkFileAssoc);

        _statusText = new TextBlock
        {
            Text = "",
            FontSize = 12.5,
            Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153)),
            Margin = new Thickness(0, 14, 0, 0),
            TextWrapping = TextWrapping.Wrap
        };
        body.Children.Add(_statusText);

        Grid.SetRow(body, 1);
        root.Children.Add(body);

        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };

        var closeBtn = new Button
        {
            Content = "Close",
            Width = 96,
            Height = 34,
            Style = (Style)Application.Current.FindResource("ToolbarButtonStyle")
        };
        closeBtn.Click += (_, _) => Close();

        _installBtn = new Button
        {
            Content = "Install Now",
            Width = 150,
            Height = 34,
            Margin = new Thickness(10, 0, 0, 0),
            Style = (Style)Application.Current.FindResource("AccentButtonStyle")
        };
        _installBtn.Click += InstallBtn_Click;

        footer.Children.Add(closeBtn);
        footer.Children.Add(_installBtn);
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);

        Content = root;
    }

    private static CheckBox CreateCheck(string label, bool isChecked) => new()
    {
        Content = label,
        IsChecked = isChecked,
        Foreground = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
        FontSize = 13,
        Margin = new Thickness(0, 5, 0, 5)
    };

    private void InstallBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_installedExePath != null)
        {
            Process.Start(new ProcessStartInfo(_installedExePath) { UseShellExecute = true });
            Close();
            return;
        }

        try
        {
            _installBtn.IsEnabled = false;
            _statusText.Text = "Installing VelocityCSV...";

            _installedExePath = SetupInstaller.PerformInstall(
                _pathBox.Text.Trim(),
                _chkDesktop.IsChecked == true,
                _chkStartMenu.IsChecked == true,
                _chkFileAssoc.IsChecked == true);

            _statusText.Text = "Installation complete! VelocityCSV is ready to use.";
            _installBtn.Content = "Launch VelocityCSV";
            _installBtn.IsEnabled = true;
        }
        catch (Exception ex)
        {
            _installBtn.IsEnabled = true;
            _statusText.Foreground = new SolidColorBrush(Color.FromRgb(248, 113, 113));
            _statusText.Text = $"Error: {ex.Message}";
        }
    }
}
