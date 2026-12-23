using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace VelocityCsv.Core;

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
/// Checks GitHub Releases for newer versions of VelocityCSV and downloads verified update payloads.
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
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("VelocityCsv", "1.0"));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    public static async Task<UpdateCheckResult> CheckForUpdatesAsync(
        Version currentVersion,
        CancellationToken ct = default)
    {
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
            if (!TryParseGitHubReleaseJson(json, out ReleaseUpdateInfo? release, out string? parseError) || release == null)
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
        out string? error)
    {
        info = null;
        error = null;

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
            int bestPriority = -1;

            if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement asset in assetsEl.EnumerateArray())
                {
                    string assetName = asset.TryGetProperty("name", out var an) ? (an.GetString() ?? "") : "";
                    string downloadUrl = asset.TryGetProperty("browser_download_url", out var du) ? (du.GetString() ?? "") : "";
                    long size = asset.TryGetProperty("size", out var sz) && sz.TryGetInt64(out long s) ? s : 0;

                    if (string.IsNullOrEmpty(downloadUrl) || !assetName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    // Prefer VelocityCsv.exe directly (exact portable/app binary), then VelocityCsv-Setup.exe (same binary), then any .exe
                    int priority = assetName.Equals("VelocityCsv.exe", StringComparison.OrdinalIgnoreCase) ? 3
                        : assetName.Equals("VelocityCsv-Setup.exe", StringComparison.OrdinalIgnoreCase) ? 2
                        : 1;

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

        // Strip pre-release suffix like -beta1 if present
        int dashIdx = cleaned.IndexOf('-');
        if (dashIdx > 0)
        {
            cleaned = cleaned[..dashIdx];
        }

        // Normalize single number like "2" to "2.0"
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
    /// Downloads the update executable to destinationPath with live progress and verifies
    /// both expected byte length and the Windows PE ("MZ") executable header.
    /// </summary>
    public static async Task DownloadUpdatePayloadAsync(
        string downloadUrl,
        long expectedBytes,
        string destinationPath,
        IProgress<(long BytesReceived, long TotalBytes)>? progress = null,
        CancellationToken ct = default)
    {
        using var downloadClient = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        downloadClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("VelocityCsv", "1.0"));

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

            // Verify Windows PE "MZ" magic bytes so a captive-portal HTML page or corrupt stream is rejected
            byte[] magic = new byte[2];
            await using (var checkFs = new FileStream(partPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                int n = await checkFs.ReadAsync(magic, ct).ConfigureAwait(false);
                if (n < 2 || magic[0] != (byte)'M' || magic[1] != (byte)'Z')
                {
                    throw new InvalidDataException("Downloaded file is not a valid Windows executable (missing MZ header).");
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
