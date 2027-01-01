using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace TbkReport.Services;

/// <summary>A published release newer than the running application, with the file for this platform.</summary>
public sealed record AppUpdateRelease(Version Version, string Tag, string AssetName, Uri DownloadUrl, long Size, string? Sha256)
{
    /// <summary>MAJOR.MINOR, with .PATCH only when it is not zero, like <see cref="AppVersion.Number"/>.</summary>
    public string Number => Version.Build > 0 ? $"{Version.Major}.{Version.Minor}.{Version.Build}" : $"{Version.Major}.{Version.Minor}";
}

/// <summary>Download state: Waiting means the connection is lost and the download continues by itself after a pause.</summary>
public readonly record struct AppUpdateProgress(long Received, long Total, bool Waiting = false);

/// <summary>The connection was lost or went silent. The downloaded part stays on disk and is continued next time.</summary>
public sealed class AppUpdateConnectionException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Looks for the latest release of the public GitHub repository and downloads its file for this platform
/// (the Windows installer «…-Setup.exe» or the Android «…-Android.apk»). Made for a poor connection: every network
/// step has a time limit, lost connections are retried, and a download continues from where it stopped.
/// </summary>
public sealed class AppUpdateService
{
    public const string Repository = "dddVolodyabbb/TBK-Reports";
    private const int CheckAttempts = 3;
    /// <summary>Failures in a row, without a single new byte, after which the download gives up.</summary>
    private const int MaxDownloadFailures = 10;
    private static readonly int[] RetrySeconds = [2, 5, 10, 20, 30, 60];
    private static readonly Uri LatestReleaseUri = new($"https://api.github.com/repos/{Repository}/releases/latest");
    private readonly HttpClient http;
    private readonly TimeSpan checkTimeout;
    private readonly TimeSpan stallTimeout;
    private readonly Func<int, TimeSpan> retryDelay;

    /// <param name="http">Replaced in the checks.</param>
    /// <param name="checkTimeout">Limit of one attempt to ask GitHub for the latest release.</param>
    /// <param name="stallTimeout">Silence after which a download connection counts as lost.</param>
    /// <param name="retryDelay">Pause after the given number of failures in a row.</param>
    public AppUpdateService(HttpClient? http = null, TimeSpan? checkTimeout = null, TimeSpan? stallTimeout = null,
        Func<int, TimeSpan>? retryDelay = null)
    {
        // The limits below replace the client's own one, which does not cover reading the file.
        this.http = http ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        this.checkTimeout = checkTimeout ?? TimeSpan.FromSeconds(20);
        this.stallTimeout = stallTimeout ?? TimeSpan.FromSeconds(30);
        this.retryDelay = retryDelay ?? (failures => TimeSpan.FromSeconds(RetrySeconds[Math.Min(failures, RetrySeconds.Length) - 1]));
        if (!this.http.DefaultRequestHeaders.UserAgent.Any())
            this.http.DefaultRequestHeaders.UserAgent.ParseAdd("TBK-Report-Updater");
    }

    /// <summary>The running version (MAJOR.MINOR.PATCH from Version.props).</summary>
    public static Version CurrentVersion { get; } = Normalize(typeof(AppUpdateService).Assembly.GetName().Version ?? new Version(0, 0));

    /// <summary>The latest release when it is newer than <paramref name="current"/> and has a file ending with <paramref name="assetSuffix"/>.</summary>
    public async Task<AppUpdateRelease?> FindNewerAsync(string assetSuffix, Version current, CancellationToken cancellation = default)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var json = await WithinAsync(FetchLatestAsync, checkTimeout, cancellation).ConfigureAwait(false);
                var release = ParseRelease(json, assetSuffix);
                return release is not null && release.Version > Normalize(current) ? release : null;
            }
            catch (AppUpdateConnectionException) when (attempt < CheckAttempts)
            {
                await Task.Delay(retryDelay(attempt), cancellation).ConfigureAwait(false);
            }
        }
    }

    private async Task<string> FetchLatestAsync(CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseUri);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await http.SendAsync(request, cancellation).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(cancellation).ConfigureAwait(false);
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
    /// downloaded earlier and still intact is reused; an unfinished one («….part») is continued, also after a restart
    /// of the application. Lost and silent connections are retried. Other files in the folder are deleted.
    /// </summary>
    /// <exception cref="AppUpdateConnectionException">The connection did not come back; the downloaded part is kept.</exception>
    public async Task<string> DownloadAsync(AppUpdateRelease release, string directory, IProgress<AppUpdateProgress>? progress,
        CancellationToken cancellation = default)
    {
        Directory.CreateDirectory(directory);
        var target = Path.Combine(directory, release.AssetName);
        // The checksum in the name keeps a part of a file that was since replaced in the release from being continued.
        var partial = $"{target}.{(release.Sha256 is { Length: >= 12 } hash ? hash[..12] : release.Size.ToString())}.part";
        foreach (var file in Directory.EnumerateFiles(directory))
            if (!string.Equals(file, target, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(file, partial, StringComparison.OrdinalIgnoreCase)) TryDelete(file);
        if (File.Exists(target))
        {
            if (await IsIntactAsync(target, release, cancellation).ConfigureAwait(false))
            {
                TryDelete(partial);
                progress?.Report(new(release.Size, release.Size));
                return target;
            }
            TryDelete(target);
        }

        var best = LengthOf(partial);
        var failures = 0;
        var startedOver = false;
        while (true)
        {
            var continued = LengthOf(partial) > 0;
            try { await ReceiveAsync(release, partial, progress, cancellation).ConfigureAwait(false); }
            catch (AppUpdateConnectionException)
            {
                var received = LengthOf(partial);
                // Any progress starts the count again: a connection that breaks often still gets to the end.
                if (received > best)
                {
                    best = received;
                    failures = 0;
                }
                if (++failures >= MaxDownloadFailures) throw;
                progress?.Report(new(received, release.Size, Waiting: true));
                await Task.Delay(retryDelay(failures), cancellation).ConfigureAwait(false);
                continue;
            }
            if (await IsIntactAsync(partial, release, cancellation).ConfigureAwait(false))
            {
                File.Move(partial, target, overwrite: true);
                return target;
            }
            TryDelete(partial);
            // A file put together from parts gets one more chance from the beginning.
            if (!continued || startedOver)
                throw new InvalidDataException("Скачанный файл обновления повреждён. Попробуйте ещё раз.");
            startedOver = true;
            best = 0;
            failures = 0;
        }
    }

    /// <summary>One connection: receives the missing rest of the file into <paramref name="partial"/>.</summary>
    private async Task ReceiveAsync(AppUpdateRelease release, string partial, IProgress<AppUpdateProgress>? progress,
        CancellationToken cancellation)
    {
        var received = LengthOf(partial);
        if (release.Size > 0 && received == release.Size) return;
        if (release.Size > 0 && received > release.Size)
        {
            TryDelete(partial);
            received = 0;
        }

        var request = new HttpRequestMessage(HttpMethod.Get, release.DownloadUrl);
        if (received > 0) request.Headers.Range = new RangeHeaderValue(received, null);
        var response = await WithinAsync(token => http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token),
            stallTimeout, cancellation).ConfigureAwait(false);
        try
        {
            var continues = response.StatusCode == HttpStatusCode.PartialContent;
            if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable ||
                (continues && response.Content.Headers.ContentRange?.From != received))
            {
                TryDelete(partial);
                throw new AppUpdateConnectionException("The server cannot continue the download from this place.");
            }
            if (IsTemporary(response.StatusCode))
                throw new AppUpdateConnectionException($"The server answered {(int)response.StatusCode}.");
            response.EnsureSuccessStatusCode();
            // A server that ignores the range sends the whole file again.
            if (!continues) received = 0;

            var total = release.Size > 0 ? release.Size : received + (response.Content.Headers.ContentLength ?? 0);
            var input = await WithinAsync(response.Content.ReadAsStreamAsync, stallTimeout, cancellation).ConfigureAwait(false);
            await using var output = new FileStream(partial, continues ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.Read);
            var buffer = new byte[81920];
            var lastReport = Environment.TickCount64;
            progress?.Report(new(received, total));
            while (true)
            {
                var count = await WithinAsync(token => input.ReadAsync(buffer, token).AsTask(), stallTimeout, cancellation).ConfigureAwait(false);
                if (count == 0) break;
                await output.WriteAsync(buffer.AsMemory(0, count), cancellation).ConfigureAwait(false);
                received += count;
                // About ten updates a second keep the progress bar smooth without flooding the interface.
                if (Environment.TickCount64 - lastReport >= 100)
                {
                    lastReport = Environment.TickCount64;
                    progress?.Report(new(received, total));
                }
            }
            progress?.Report(new(received, total));
            if (received < total) throw new AppUpdateConnectionException("The connection closed before the end of the file.");
        }
        finally
        {
            // Closing a silent connection may itself block, so nobody waits for it.
            _ = Task.Run(() =>
            {
                try { response.Dispose(); }
                catch (Exception) { }
            });
        }
    }

    /// <summary>
    /// Runs one network step with a time limit. The step is abandoned rather than awaited on timeout, because a blocked
    /// read on Android does not react to cancellation. Any failure except a final answer of the server is a lost connection.
    /// </summary>
    private static async Task<T> WithinAsync<T>(Func<CancellationToken, Task<T>> step, TimeSpan limit, CancellationToken cancellation)
    {
        var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        Task<T>? task = null;
        try
        {
            task = step(stop.Token);
            var result = await task.WaitAsync(limit, cancellation).ConfigureAwait(false);
            stop.Dispose();
            return result;
        }
        catch (Exception error)
        {
            _ = stop.CancelAsync();
            // The abandoned step may still finish later: close its answer and ignore its error.
            _ = task?.ContinueWith(late =>
            {
                if (late.IsCompletedSuccessfully) (late.Result as IDisposable)?.Dispose();
                else _ = late.Exception;
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            cancellation.ThrowIfCancellationRequested();
            if (error is HttpRequestException { StatusCode: { } status } && !IsTemporary(status)) throw;
            throw new AppUpdateConnectionException(error.Message, error);
        }
    }

    private static bool IsTemporary(HttpStatusCode status) =>
        (int)status >= 500 || status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests;

    private static long LengthOf(string path) => new FileInfo(path) is { Exists: true } file ? file.Length : 0;

    /// <summary>
    /// Deletes downloaded updates: all of them, or only those not newer than <paramref name="installed"/>, so that an
    /// unfinished download of a newer version can be continued.
    /// </summary>
    public static void CleanUp(string directory, Version? installed = null)
    {
        if (!Directory.Exists(directory)) return;
        foreach (var file in Directory.EnumerateFiles(directory))
        {
            var number = Regex.Match(Path.GetFileName(file), @"-v(\d+(?:\.\d+)+)-");
            if (installed is not null && number.Success && TryParseTag(number.Groups[1].Value, out var version) &&
                version > Normalize(installed)) continue;
            TryDelete(file);
        }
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
