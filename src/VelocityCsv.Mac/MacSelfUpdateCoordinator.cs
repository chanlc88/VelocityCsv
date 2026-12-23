using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using VelocityCsv.Core;

namespace VelocityCsv.Mac;

/// <summary>
/// Coordinates downloading and atomically replacing the running macOS VelocityCSV.app bundle.
/// </summary>
public static class MacSelfUpdateCoordinator
{
    public static Version CurrentVersion
    {
        get
        {
            Version? v = Assembly.GetExecutingAssembly().GetName().Version;
            return v != null ? AppUpdateChecker.NormalizeVersion(v) : new Version(1, 3, 0, 0);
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
    /// Resolves the enclosing .app bundle path when running inside e.g. /Applications/VelocityCSV.app/Contents/MacOS/VelocityCsv.
    /// Returns null if running unpacked during local development.
    /// </summary>
    public static string? GetCurrentAppBundlePath()
    {
        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exePath))
        {
            return null;
        }

        DirectoryInfo? dir = Directory.GetParent(exePath);
        while (dir != null)
        {
            if (dir.Name.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }

        return null;
    }

    public static async Task<(string WorkDir, string ExtractedAppBundle)> DownloadAndExtractMacUpdateAsync(
        ReleaseUpdateInfo release,
        IProgress<(long BytesReceived, long TotalBytes)>? progress,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(release.AssetDownloadUrl))
        {
            throw new InvalidOperationException("No macOS update archive asset was found on this GitHub release.");
        }

        string workDir = Path.Combine(Path.GetTempPath(), $"velocitycsv_update_{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);
        string zipPath = Path.Combine(workDir, "update.app.zip");
        string extractDir = Path.Combine(workDir, "extracted");

        try
        {
            await AppUpdateChecker.DownloadUpdatePayloadAsync(
                release.AssetDownloadUrl,
                release.AssetSizeBytes,
                zipPath,
                progress,
                ct,
                expectZipArchive: true);

            Directory.CreateDirectory(extractDir);
            ZipFile.ExtractToDirectory(zipPath, extractDir, overwriteFiles: true);

            string? appBundle = Directory
                .EnumerateDirectories(extractDir, "*.app", SearchOption.AllDirectories)
                .FirstOrDefault();

            if (string.IsNullOrEmpty(appBundle))
            {
                throw new InvalidDataException("Downloaded macOS update archive did not contain a .app bundle.");
            }

            return (workDir, appBundle);
        }
        catch
        {
            try { if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true); } catch { }
            throw;
        }
    }

    public static void ApplyMacAppBundleUpdateAndShutdown(string workDir, string extractedAppBundle)
    {
        string? targetAppBundle = GetCurrentAppBundlePath();
        if (string.IsNullOrEmpty(targetAppBundle))
        {
            throw new InvalidOperationException(
                "VelocityCSV is currently running outside a macOS .app bundle. Please install from the .dmg release.");
        }

        string scriptPath = Path.Combine(workDir, "apply_update.sh");
        const string scriptContent = """
            #!/bin/bash
            OLD_PID="$1"
            NEW_APP="$2"
            TARGET_APP="$3"
            WORK_DIR="$4"

            for i in $(seq 1 60); do
              if ! kill -0 "$OLD_PID" 2>/dev/null; then
                break
              fi
              sleep 0.25
            done

            chmod -R u+rwX "$NEW_APP"
            chmod +x "$NEW_APP/Contents/MacOS/VelocityCsv" 2>/dev/null || true
            xattr -cr "$NEW_APP" 2>/dev/null || true
            codesign --force --deep --sign - "$NEW_APP" 2>/dev/null || true

            rm -rf "$TARGET_APP"
            mv "$NEW_APP" "$TARGET_APP"
            open -n "$TARGET_APP" --args --updated
            rm -rf "$WORK_DIR"
            """;

        File.WriteAllText(scriptPath, scriptContent.Replace("\r\n", "\n"));

        var psi = new ProcessStartInfo
        {
            FileName = "/bin/bash",
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add(scriptPath);
        psi.ArgumentList.Add(Environment.ProcessId.ToString());
        psi.ArgumentList.Add(extractedAppBundle);
        psi.ArgumentList.Add(targetAppBundle);
        psi.ArgumentList.Add(workDir);

        Process.Start(psi);

        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.Shutdown(0);
        }
        else
        {
            Environment.Exit(0);
        }
    }
}
