using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using Microsoft.Win32;
using VelocityCsv.Core;

namespace VelocityCsv.App;

/// <summary>
/// Coordinates atomic self-replacement of the running single-file VelocityCsv.exe on Windows.
/// </summary>
public static class SelfUpdateCoordinator
{
    private const string UninstallRegistryKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\VelocityCsv";

    public static Version CurrentVersion
    {
        get
        {
            Version? v = Assembly.GetExecutingAssembly().GetName().Version;
            return v != null ? AppUpdateChecker.NormalizeVersion(v) : new Version(1, 0, 0, 0);
        }
    }

    public static string CurrentVersionDisplay
    {
        get
        {
            Version v = CurrentVersion;
            return v.Revision > 0
                ? $"{v.Major}.{v.Minor}.{v.Build}.{v.Revision}"
                : $"{v.Major}.{v.Minor}.{v.Build}";
        }
    }

    /// <summary>
    /// Downloads the update next to the current executable (or %TEMP% if the directory is read-only)
    /// and returns the staged executable path ready to apply.
    /// </summary>
    public static async Task<string> DownloadStagedUpdateAsync(
        ReleaseUpdateInfo release,
        IProgress<(long BytesReceived, long TotalBytes)>? progress,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(release.AssetDownloadUrl))
        {
            throw new InvalidOperationException("This release does not contain a downloadable Windows .exe asset.");
        }

        string currentExe = GetCurrentExecutablePath();
        string? exeDir = Path.GetDirectoryName(currentExe);
        string stagingDir = (!string.IsNullOrEmpty(exeDir) && CanWriteToDirectory(exeDir))
            ? exeDir
            : Path.GetTempPath();

        string stagedPath = Path.Combine(stagingDir, $"VelocityCsv.update_{release.ParsedVersion}.exe");
        await AppUpdateChecker.DownloadUpdatePayloadAsync(
            release.AssetDownloadUrl,
            release.AssetSizeBytes,
            stagedPath,
            progress,
            ct);

        return stagedPath;
    }

    /// <summary>
    /// Launches the newly downloaded staged executable in --apply-update mode so it waits for
    /// this process to exit, overwrites the target executable, and relaunches VelocityCSV.
    /// </summary>
    public static void LaunchStagedUpdaterAndShutdown(string stagedExePath)
    {
        string targetExe = GetCurrentExecutablePath();
        int currentPid = Environment.ProcessId;

        var psi = new ProcessStartInfo
        {
            FileName = stagedExePath,
            UseShellExecute = false
        };
        psi.ArgumentList.Add("--apply-update");
        psi.ArgumentList.Add(currentPid.ToString());
        psi.ArgumentList.Add(targetExe);

        Process.Start(psi);
        Application.Current.Shutdown(0);
    }

    /// <summary>
    /// Invoked inside the NEW staged executable: waits for oldPid to terminate, overwrites targetExePath
    /// with itself, updates Registry DisplayVersion if installed, and relaunches targetExePath.
    /// </summary>
    public static void ExecuteApplyUpdateMode(int oldPid, string targetExePath)
    {
        try
        {
            try
            {
                using Process oldProc = Process.GetProcessById(oldPid);
                oldProc.WaitForExit(15_000);
            }
            catch (ArgumentException)
            {
                // Process already exited
            }

            string selfPath = GetCurrentExecutablePath();
            Exception? lastError = null;

            // Retry copy for up to 8 seconds while Windows releases the image lock
            for (int attempt = 0; attempt < 32; attempt++)
            {
                try
                {
                    File.Copy(selfPath, targetExePath, overwrite: true);
                    lastError = null;
                    break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    lastError = ex;
                    Thread.Sleep(250);
                }
            }

            if (lastError != null)
            {
                throw lastError;
            }

            UpdateInstalledRegistryVersionIfPresent(targetExePath);

            var relaunch = new ProcessStartInfo
            {
                FileName = targetExePath,
                UseShellExecute = false
            };
            relaunch.ArgumentList.Add("--updated-cleanup");
            relaunch.ArgumentList.Add(selfPath);

            Process.Start(relaunch);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Failed to apply VelocityCSV update:\n{ex.Message}",
                "VelocityCSV Update Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    /// <summary>
    /// Invoked inside the freshly updated permanent executable on startup to remove the temporary staged file.
    /// </summary>
    public static void CleanupStagedFileInBackground(string stagedFilePath)
    {
        if (string.IsNullOrWhiteSpace(stagedFilePath))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            for (int i = 0; i < 20; i++)
            {
                try
                {
                    if (!File.Exists(stagedFilePath))
                    {
                        return;
                    }
                    File.Delete(stagedFilePath);
                    return;
                }
                catch
                {
                    await Task.Delay(250).ConfigureAwait(false);
                }
            }
        });
    }

    private static void UpdateInstalledRegistryVersionIfPresent(string targetExePath)
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(UninstallRegistryKey, writable: true);
            if (key == null)
            {
                return;
            }

            string? installLoc = key.GetValue("InstallLocation") as string;
            if (!string.IsNullOrWhiteSpace(installLoc) &&
                targetExePath.StartsWith(installLoc, StringComparison.OrdinalIgnoreCase))
            {
                key.SetValue("DisplayVersion", CurrentVersionDisplay);
                long sizeKb = new FileInfo(targetExePath).Length / 1024;
                key.SetValue("EstimatedSize", (int)sizeKb, RegistryValueKind.DWord);
            }
        }
        catch
        {
            // Non-fatal registry metadata update
        }
    }

    private static string GetCurrentExecutablePath()
    {
        string? path = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            throw new InvalidOperationException("Unable to determine running VelocityCSV executable path.");
        }
        return Path.GetFullPath(path);
    }

    private static bool CanWriteToDirectory(string dir)
    {
        try
        {
            string probe = Path.Combine(dir, $".velocity_write_probe_{Guid.NewGuid():N}.tmp");
            using (File.Create(probe, 1, FileOptions.DeleteOnClose)) { }
            return true;
        }
        catch
        {
            return false;
        }
    }
}
