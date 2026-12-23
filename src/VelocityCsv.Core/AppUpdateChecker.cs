using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace VelocityCsv.Core;

public enum UpdatePlatformTarget
{
    WindowsX64,
    MacOsArm64,
    MacOsX64
}

public sealed record ReleaseUpdateInfo(
    string TagName,
    Version ParsedVersion,
    string ReleaseTitle,
    string ReleaseNotes,
    string HtmlUrl,
    string? AssetDownloadUrl,
    string? AssetFileName,
    long AssetSizeBytes,
    DateTimeOffset? PublishedAt);

public readonly record struct UpdateCheckResult(
    bool IsUpdateAvailable,
    Version CurrentVersion,
    ReleaseUpdateInfo? LatestRelease,
    string? ErrorMessage);

/// <summary>
/// Checks GitHub Releases for newer versions of VelocityCSV and downloads verified update payloads
/// for Windows (.exe) and macOS (.app.zip).
/// </summary>
public static class AppUpdateChecker
{
    public const string RepoOwner = "chanlc88";
    public const string RepoName = "VelocityCsv";
    public const string LatestReleaseApiUrl = $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest";
    public const string ReleasesPageUrl = $"https://github.com/{RepoOwner}/{RepoName}/releases";

    private static readonly HttpClient SharedHttp = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(20)
        };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("VelocityCsv", "1.3"));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    public static UpdatePlatformTarget DetectCurrentPlatform()
    {
        if (OperatingSystem.IsMacOS())
        {
            return RuntimeInformation.OSArchitecture == Architecture.Arm64
                ? UpdatePlatformTarget.MacOsArm64
                : UpdatePlatformTarget.MacOsX64;
        }

        return UpdatePlatformTarget.WindowsX64;
    }

    public static async Task<UpdateCheckResult> CheckForUpdatesAsync(
        Version currentVersion,
        CancellationToken ct = default,
        UpdatePlatformTarget? overridePlatform = null)
    {
        UpdatePlatformTarget platform = overridePlatform ?? DetectCurrentPlatform();
        try
        {
            using HttpResponseMessage resp = await SharedHttp.GetAsync(LatestReleaseApiUrl, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return new UpdateCheckResult(
                    false,
                    currentVersion,
                    null,
                    $"GitHub API returned {(int)resp.StatusCode} ({resp.ReasonPhrase}).");
            }

            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!TryParseGitHubReleaseJson(json, out ReleaseUpdateInfo? release, out string? parseError, platform) || release == null)
            {
                return new UpdateCheckResult(false, currentVersion, null, parseError ?? "Could not parse release metadata.");
            }

            bool newer = IsNewerVersion(currentVersion, release.ParsedVersion);
            return new UpdateCheckResult(newer, currentVersion, release, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult(false, currentVersion, null, $"Network error checking updates: {ex.Message}");
        }
    }

    public static bool TryParseGitHubReleaseJson(
        string json,
        out ReleaseUpdateInfo? info,
        out string? error,
        UpdatePlatformTarget? targetPlatform = null)
    {
        info = null;
        error = null;
        UpdatePlatformTarget platform = targetPlatform ?? DetectCurrentPlatform();

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;

            string tagName = root.TryGetProperty("tag_name", out var tagEl) ? (tagEl.GetString() ?? "") : "";
            if (!TryParseTagVersion(tagName, out Version? parsedVer) || parsedVer == null)
            {
                error = $"Invalid version tag '{tagName}'.";
                return false;
            }

            string title = root.TryGetProperty("name", out var nameEl) && !string.IsNullOrWhiteSpace(nameEl.GetString())
                ? nameEl.GetString()!
                : $"VelocityCSV {tagName}";

            string body = root.TryGetProperty("body", out var bodyEl)
                ? (bodyEl.GetString() ?? "")
                : "";

            string htmlUrl = root.TryGetProperty("html_url", out var urlEl) && !string.IsNullOrWhiteSpace(urlEl.GetString())
                ? urlEl.GetString()!
                : ReleasesPageUrl;

            DateTimeOffset? publishedAt = null;
            if (root.TryGetProperty("published_at", out var pubEl) &&
                pubEl.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(pubEl.GetString(), out DateTimeOffset dto))
            {
                publishedAt = dto;
            }

            string? bestAssetUrl = null;
            string? bestAssetName = null;
            long bestAssetSize = 0;
            int bestPriority = 0;

            if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement asset in assetsEl.EnumerateArray())
                {
                    string assetName = asset.TryGetProperty("name", out var an) ? (an.GetString() ?? "") : "";
                    string downloadUrl = asset.TryGetProperty("browser_download_url", out var du) ? (du.GetString() ?? "") : "";
                    long size = asset.TryGetProperty("size", out var sz) && sz.TryGetInt64(out long s) ? s : 0;

                    if (string.IsNullOrEmpty(downloadUrl))
                    {
                        continue;
                    }

                    int priority = ScoreAssetForPlatform(assetName, platform);
                    if (priority > bestPriority)
                    {
                        bestPriority = priority;
                        bestAssetUrl = downloadUrl;
                        bestAssetName = assetName;
                        bestAssetSize = size;
                    }
                }
            }

            info = new ReleaseUpdateInfo(
                tagName,
                parsedVer,
                title,
                body,
                htmlUrl,
                bestAssetUrl,
                bestAssetName,
                bestAssetSize,
                publishedAt);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static int ScoreAssetForPlatform(string assetName, UpdatePlatformTarget platform)
    {
        switch (platform)
        {
            case UpdatePlatformTarget.WindowsX64:
                if (!assetName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return 0;
                if (assetName.Equals("VelocityCsv.exe", StringComparison.OrdinalIgnoreCase)) return 3;
                if (assetName.Equals("VelocityCsv-Setup.exe", StringComparison.OrdinalIgnoreCase)) return 2;
                return 1;

            case UpdatePlatformTarget.MacOsArm64:
                if (assetName.Equals("VelocityCSV-macOS-arm64.app.zip", StringComparison.OrdinalIgnoreCase)) return 4;
                if (assetName.Contains("macOS", StringComparison.OrdinalIgnoreCase) &&
                    assetName.Contains("arm64", StringComparison.OrdinalIgnoreCase) &&
                    assetName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) return 3;
                return 0;

            case UpdatePlatformTarget.MacOsX64:
                if (assetName.Equals("VelocityCSV-macOS-x64.app.zip", StringComparison.OrdinalIgnoreCase)) return 4;
                if (assetName.Contains("macOS", StringComparison.OrdinalIgnoreCase) &&
                    assetName.Contains("x64", StringComparison.OrdinalIgnoreCase) &&
                    assetName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) return 3;
                return 0;

            default:
                return 0;
        }
    }

    public static bool TryParseTagVersion(string tag, out Version? version)
    {
        version = null;
        if (string.IsNullOrWhiteSpace(tag))
        {
            return false;
        }

        string cleaned = tag.Trim();
        if (cleaned.StartsWith('v') || cleaned.StartsWith('V'))
        {
            cleaned = cleaned[1..];
        }

        int dashIdx = cleaned.IndexOf('-');
        if (dashIdx > 0)
        {
            cleaned = cleaned[..dashIdx];
        }

        if (!cleaned.Contains('.'))
        {
            cleaned += ".0";
        }

        if (!Version.TryParse(cleaned, out Version? raw) || raw == null)
        {
            return false;
        }

        version = NormalizeVersion(raw);
        return true;
    }

    public static Version NormalizeVersion(Version v)
    {
        int major = Math.Max(0, v.Major);
        int minor = Math.Max(0, v.Minor);
        int build = v.Build < 0 ? 0 : v.Build;
        int rev = v.Revision < 0 ? 0 : v.Revision;
        return new Version(major, minor, build, rev);
    }

    public static bool IsNewerVersion(Version current, Version candidate)
        => NormalizeVersion(candidate) > NormalizeVersion(current);

    /// <summary>
    /// Downloads the update payload to destinationPath with live progress and verifies
    /// expected byte length plus magic signature ("MZ" for Windows .exe, "PK" for macOS .zip).
    /// </summary>
    public static async Task DownloadUpdatePayloadAsync(
        string downloadUrl,
        long expectedBytes,
        string destinationPath,
        IProgress<(long BytesReceived, long TotalBytes)>? progress = null,
        CancellationToken ct = default,
        bool expectZipArchive = false)
    {
        using var downloadClient = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        downloadClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("VelocityCsv", "1.3"));

        using HttpResponseMessage resp = await downloadClient
            .GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        long totalBytes = resp.Content.Headers.ContentLength ?? expectedBytes;
        string partPath = destinationPath + ".part";

        try
        {
            await using (Stream netStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var outStream = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024))
            {
                byte[] buffer = new byte[128 * 1024];
                long received = 0;
                int read;
                while ((read = await netStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await outStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    received += read;
                    progress?.Report((received, totalBytes));
                }
                await outStream.FlushAsync(ct).ConfigureAwait(false);

                if (expectedBytes > 0 && received != expectedBytes)
                {
                    throw new IOException($"Downloaded size ({received:N0} bytes) did not match expected release size ({expectedBytes:N0} bytes).");
                }
                if (received < 1024)
                {
                    throw new IOException("Downloaded update payload is unexpectedly small.");
                }
            }

            byte[] magic = new byte[2];
            await using (var checkFs = new FileStream(partPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                int n = await checkFs.ReadAsync(magic, ct).ConfigureAwait(false);
                if (expectZipArchive)
                {
                    if (n < 2 || magic[0] != (byte)'P' || magic[1] != (byte)'K')
                    {
                        throw new InvalidDataException("Downloaded file is not a valid ZIP archive (missing PK header).");
                    }
                }
                else
                {
                    if (n < 2 || magic[0] != (byte)'M' || magic[1] != (byte)'Z')
                    {
                        throw new InvalidDataException("Downloaded file is not a valid Windows executable (missing MZ header).");
                    }
                }
            }

            File.Move(partPath, destinationPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
            throw;
        }
    }
}
