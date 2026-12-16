using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TbkReport.Services;

/// <summary>A published release newer than the running application, with the file for this platform.</summary>
public sealed record AppUpdateRelease(Version Version, string Tag, string AssetName, Uri DownloadUrl, long Size, string? Sha256)
{
    /// <summary>MAJOR.MINOR, with .PATCH only when it is not zero, like <see cref="AppVersion.Number"/>.</summary>
    public string Number => Version.Build > 0 ? $"{Version.Major}.{Version.Minor}.{Version.Build}" : $"{Version.Major}.{Version.Minor}";
}

/// <summary>
/// Looks for the latest release of the public GitHub repository and downloads its file for this platform
/// (the Windows installer «…-Setup.exe» or the Android «…-Android.apk»).
/// </summary>
public sealed class AppUpdateService
{
    public const string Repository = "dddVolodyabbb/TBK-Reports";
    private static readonly Uri LatestReleaseUri = new($"https://api.github.com/repos/{Repository}/releases/latest");
    private readonly HttpClient http;

    public AppUpdateService(HttpClient? http = null)
    {
        this.http = http ?? new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        if (!this.http.DefaultRequestHeaders.UserAgent.Any())
            this.http.DefaultRequestHeaders.UserAgent.ParseAdd("TBK-Report-Updater");
    }

    /// <summary>The running version (MAJOR.MINOR.PATCH from Version.props).</summary>
    public static Version CurrentVersion { get; } = Normalize(typeof(AppUpdateService).Assembly.GetName().Version ?? new Version(0, 0));

    /// <summary>The latest release when it is newer than <paramref name="current"/> and has a file ending with <paramref name="assetSuffix"/>.</summary>
    public async Task<AppUpdateRelease?> FindNewerAsync(string assetSuffix, Version current, CancellationToken cancellation = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseUri);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await http.SendAsync(request, cancellation).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync(cancellation).ConfigureAwait(false);
        var release = ParseRelease(json, assetSuffix);
        return release is not null && release.Version > Normalize(current) ? release : null;
    }

    /// <summary>Reads a GitHub release (JSON of the «releases/latest» answer); null without a usable tag or file.</summary>
    public static AppUpdateRelease? ParseRelease(string json, string assetSuffix)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True) return null;
        if (root.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True) return null;
        if (!root.TryGetProperty("tag_name", out var tagElement) || tagElement.GetString() is not { } tag ||
            !TryParseTag(tag, out var version) || !root.TryGetProperty("assets", out var assets) ||
            assets.ValueKind != JsonValueKind.Array)
            return null;
        foreach (var asset in assets.EnumerateArray())
        {
            var name = asset.TryGetProperty("name", out var n) ? n.GetString() : null;
            var url = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
            if (string.IsNullOrWhiteSpace(name) || url is null ||
                !name.EndsWith(assetSuffix, StringComparison.OrdinalIgnoreCase) ||
                name.Contains("-test", StringComparison.OrdinalIgnoreCase) ||
                name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
                continue;
            var size = asset.TryGetProperty("size", out var s) && s.TryGetInt64(out var value) ? value : 0;
            string? sha256 = null;
            if (asset.TryGetProperty("digest", out var digest) && digest.GetString() is { } text &&
                text.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                sha256 = text["sha256:".Length..].Trim().ToLowerInvariant();
            return new AppUpdateRelease(version, tag, name, uri, size, sha256);
        }
        return null;
    }

    /// <summary>«v2.4», «2.4.1» → version; anything else is not a release tag.</summary>
    public static bool TryParseTag(string tag, out Version version)
    {
        var text = tag.Trim().TrimStart('v', 'V');
        if (Version.TryParse(text, out var parsed) && parsed.Major >= 0)
        {
            version = Normalize(parsed);
            return true;
        }
        version = new Version(0, 0);
        return false;
    }

    private static Version Normalize(Version version) =>
        new(version.Major, Math.Max(0, version.Minor), Math.Max(0, version.Build));

    /// <summary>
    /// Downloads the release file into <paramref name="directory"/> and checks its size and SHA-256. A file already
    /// downloaded earlier and still intact is reused. Other files in the folder (older updates) are deleted.
    /// </summary>
    public async Task<string> DownloadAsync(AppUpdateRelease release, string directory, IProgress<(long Received, long Total)>? progress,
        CancellationToken cancellation = default)
    {
        Directory.CreateDirectory(directory);
        var target = Path.Combine(directory, release.AssetName);
        foreach (var file in Directory.EnumerateFiles(directory))
            if (!string.Equals(file, target, StringComparison.OrdinalIgnoreCase)) TryDelete(file);
        if (File.Exists(target))
        {
            if (await IsIntactAsync(target, release, cancellation).ConfigureAwait(false))
            {
                progress?.Report((release.Size, release.Size));
                return target;
            }
            TryDelete(target);
        }

        var partial = target + ".part";
        try
        {
            using (var response = await http.GetAsync(release.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                var total = response.Content.Headers.ContentLength ?? release.Size;
                await using var input = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
                await using var output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None);
                var buffer = new byte[81920];
                long received = 0;
                var lastReport = Environment.TickCount64;
                int count;
                progress?.Report((0, total));
                while ((count = await input.ReadAsync(buffer, cancellation).ConfigureAwait(false)) != 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, count), cancellation).ConfigureAwait(false);
                    received += count;
                    // About ten updates a second keep the progress bar smooth without flooding the interface.
                    if (Environment.TickCount64 - lastReport >= 100)
                    {
                        lastReport = Environment.TickCount64;
                        progress?.Report((received, total));
                    }
                }
                progress?.Report((received, total));
            }
            if (!await IsIntactAsync(partial, release, cancellation).ConfigureAwait(false))
                throw new InvalidDataException("Скачанный файл обновления повреждён. Попробуйте ещё раз.");
            File.Move(partial, target, overwrite: true);
            return target;
        }
        finally { TryDelete(partial); }
    }

    /// <summary>Deletes every downloaded update (after the update is installed or no longer needed).</summary>
    public static void CleanUp(string directory)
    {
        if (!Directory.Exists(directory)) return;
        foreach (var file in Directory.EnumerateFiles(directory)) TryDelete(file);
    }

    private static async Task<bool> IsIntactAsync(string path, AppUpdateRelease release, CancellationToken cancellation)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length == 0 || (release.Size > 0 && info.Length != release.Size)) return false;
        if (release.Sha256 is null) return true;
        await using var stream = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(stream, cancellation).ConfigureAwait(false);
        return string.Equals(Convert.ToHexString(hash), release.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
