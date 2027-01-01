using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using TbkReport.Services;
using TbkReport.ViewModels;

/// <summary>Automatic update: GitHub release parsing, version comparison, download check and the settings group flow.</summary>
static class UpdateChecks
{
    private sealed class FakeGitHub(string releaseJson, byte[] file) : HttpMessageHandler
    {
        public bool Offline { get; set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Offline) throw new HttpRequestException("offline");
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = request.RequestUri!.Host == "api.github.com" ? new StringContent(releaseJson) : new ByteArrayContent(file)
            };
            return Task.FromResult(response);
        }
    }

    /// <summary>A download server whose connections break or go silent after the given number of bytes.</summary>
    private sealed class PoorServer(byte[] file, params int[] bytesPerConnection) : HttpMessageHandler
    {
        public List<long> Starts { get; } = new();
        public bool Silent { get; init; }
        public bool IgnoresRange { get; init; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var from = IgnoresRange ? 0 : (int)(request.Headers.Range?.Ranges.Single().From ?? 0);
            var give = Starts.Count < bytesPerConnection.Length ? bytesPerConnection[Starts.Count] : file.Length;
            Starts.Add(from);
            if (give == 0) throw new HttpRequestException("no connection");
            var end = Math.Min(file.Length, from + give);
            var response = new HttpResponseMessage(from > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
            {
                Content = new StreamContent(new PoorStream(file[from..end], end == file.Length, Silent))
            };
            if (from > 0) response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, file.Length - 1, file.Length);
            return Task.FromResult(response);
        }
    }

    private sealed class PoorStream(byte[] data, bool complete, bool silent) : MemoryStream(data)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position < Length) return Read(buffer.Span);
            if (complete) return 0;
            // Like a blocked read on Android: does not react to cancellation.
            if (silent) await Task.Delay(Timeout.Infinite, CancellationToken.None);
            throw new IOException("connection reset");
        }
    }

    private sealed class SilentServer : HttpMessageHandler
    {
        public int Requests;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            await Task.Delay(Timeout.Infinite, CancellationToken.None);
            throw new InvalidOperationException();
        }
    }

    private sealed class Recorder : IProgress<AppUpdateProgress>
    {
        public List<AppUpdateProgress> Items { get; } = new();
        public void Report(AppUpdateProgress value) => Items.Add(value);
    }

    private static AppUpdateService Service(HttpMessageHandler server) => new(new HttpClient(server),
        checkTimeout: TimeSpan.FromMilliseconds(200), stallTimeout: TimeSpan.FromMilliseconds(200), retryDelay: _ => TimeSpan.Zero);

    private static async Task RunPoorConnection(Action<bool, string> check, string root)
    {
        var file = new byte[300_000];
        new Random(7).NextBytes(file);
        var release = AppUpdateService.ParseRelease(Release("v2.5", file), "-Setup.exe")!;
        bool Intact(string path) => File.ReadAllBytes(path).AsSpan().SequenceEqual(file);

        var server = new PoorServer(file, 100_000, 0, 0, 50_000);
        var seen = new Recorder();
        var path = await Service(server).DownloadAsync(release, Path.Combine(root, "Breaks"), seen);
        check(Intact(path) && server.Starts.SequenceEqual(new long[] { 0, 100_000, 100_000, 100_000, 150_000 }),
            "update: a broken download continues from where it stopped");
        check(seen.Items.Any(item => item.Waiting) && !seen.Items[^1].Waiting && seen.Items[^1].Received == file.Length,
            "update: waiting for the connection is reported and ends");

        server = new PoorServer(file, 120_000) { Silent = true };
        path = await Service(server).DownloadAsync(release, Path.Combine(root, "Silent"), null).WaitAsync(TimeSpan.FromSeconds(20));
        check(Intact(path) && server.Starts.SequenceEqual(new long[] { 0, 120_000 }), "update: a silent connection is dropped and continued");

        server = new PoorServer(file, Enumerable.Repeat(10_000, 29).ToArray());
        path = await Service(server).DownloadAsync(release, Path.Combine(root, "Many"), null);
        check(Intact(path) && server.Starts.Count == 30, "update: many breaks with progress do not stop the download");

        var directory = Path.Combine(root, "Restart");
        server = new PoorServer(file, new[] { 200_000 }.Concat(new int[50]).ToArray());
        var gaveUp = false;
        try { await Service(server).DownloadAsync(release, directory, null); }
        catch (AppUpdateConnectionException) { gaveUp = true; }
        check(gaveUp && server.Starts.Count == 10 && Directory.GetFiles(directory, "*.part").Length == 1,
            "update: without a connection the download gives up and keeps the part");
        AppUpdateService.CleanUp(directory, new Version(2, 4, 0));
        check(Directory.GetFiles(directory).Length == 1, "update: cleaning keeps the part of a newer version");
        server = new PoorServer(file);
        path = await Service(server).DownloadAsync(release, directory, null);
        check(Intact(path) && server.Starts.SequenceEqual(new long[] { 200_000 }) && Directory.GetFiles(directory).Length == 1,
            "update: after a restart the download continues from the kept part");
        AppUpdateService.CleanUp(directory, new Version(2, 5, 0));
        check(Directory.GetFiles(directory).Length == 0, "update: cleaning deletes the installed version");

        server = new PoorServer(file, 100_000) { IgnoresRange = true };
        path = await Service(server).DownloadAsync(release, Path.Combine(root, "NoRange"), null);
        check(Intact(path), "update: a server without continuation sends the file again");

        directory = Path.Combine(root, "Spoiled");
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(Path.Combine(directory, $"{release.AssetName}.{release.Sha256![..12]}.part"), new byte[100_000]);
        server = new PoorServer(file);
        path = await Service(server).DownloadAsync(release, directory, null);
        check(Intact(path) && server.Starts.SequenceEqual(new long[] { 100_000, 0 }), "update: a spoiled part is downloaded again from the beginning");

        var silent = new SilentServer();
        gaveUp = false;
        try { await Service(silent).FindNewerAsync("-Setup.exe", new Version(2, 4, 0)).WaitAsync(TimeSpan.FromSeconds(20)); }
        catch (AppUpdateConnectionException) { gaveUp = true; }
        check(gaveUp && silent.Requests == 3, "update: a check without an answer ends after three attempts");
    }

    private sealed class FakeInstaller : IUpdateInstaller
    {
        public string AssetSuffix => "-Setup.exe";
        public string? Installed { get; private set; }
        public string? Install(string filePath) { Installed = filePath; return null; }
    }

    private static string Release(string tag, byte[] file, string? digest = null) => $$"""
        {"tag_name":"{{tag}}","draft":false,"prerelease":false,"assets":[
          {"name":"TBK-Report-{{tag}}-Android.apk","size":5,"browser_download_url":"https://github.com/x/y/releases/download/{{tag}}/a.apk"},
          {"name":"TBK-Report-{{tag}}-Setup.exe","size":{{file.Length}},"digest":"sha256:{{digest ?? Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant()}}",
           "browser_download_url":"https://github.com/x/y/releases/download/{{tag}}/TBK-Report-{{tag}}-Setup.exe"}]}
        """;

    public static async Task Run(Action<bool, string> check)
    {
        check(AppUpdateService.TryParseTag("v2.4", out var v24) && v24 == new Version(2, 4, 0), "update: tag v2.4 reads as 2.4.0");
        check(AppUpdateService.TryParseTag("2.4.1", out var v241) && v241 > v24, "update: 2.4.1 is newer than 2.4");
        check(!AppUpdateService.TryParseTag("latest", out _), "update: a tag without a version is ignored");

        var file = new byte[] { 1, 2, 3, 4, 5, 6, 7 };
        var parsed = AppUpdateService.ParseRelease(Release("v2.5", file), "-Setup.exe");
        check(parsed is { AssetName: "TBK-Report-v2.5-Setup.exe", Size: 7, Sha256.Length: 64 } && parsed.Number == "2.5",
            "update: the Windows installer is chosen from the release files");
        check(AppUpdateService.ParseRelease(Release("v2.5", file), "-Android.apk")?.AssetName == "TBK-Report-v2.5-Android.apk",
            "update: the Android package is chosen from the release files");

        var root = Path.Combine(Path.GetTempPath(), $"tbk-update-check-{Guid.NewGuid():N}");
        try
        {
            // Same version: nothing to update.
            var sameService = new AppUpdateService(new HttpClient(new FakeGitHub(Release("v2.4", file), file)));
            check(await sameService.FindNewerAsync("-Setup.exe", new Version(2, 4, 0)) is null, "update: the same version is not an update");

            var github = new FakeGitHub(Release("v2.5", file), file);
            var installer = new FakeInstaller();
            var settingsFile = Path.Combine(root, "update.json");
            var update = new UpdateViewModel(new AppUpdateService(new HttpClient(github)), new UpdateSettingsStore(settingsFile),
                installer, Path.Combine(root, "Updates"), new Version(2, 4, 0));
            check(update.AutoUpdate, "update: automatic update is on for a fresh installation");

            await update.CheckCommand.ExecuteAsync(null);
            check(update.IsUpdateAvailable && update.IsUpdateButtonVisible && update.Status.Contains("2.5"),
                "update: a manual check reports the new version and shows «Обновить»");
            await update.UpdateCommand.ExecuteAsync(null);
            check(update.IsInstallPromptVisible && !update.IsDownloading && update.DownloadProgress == 100 &&
                  File.Exists(Path.Combine(root, "Updates", "TBK-Report-v2.5-Setup.exe")),
                "update: «Обновить» downloads the installer and offers to install it");
            update.PostponeCommand.Execute(null);
            check(!update.IsInstallPromptVisible && installer.Installed is null, "update: «Позже» hides the offer without installing");
            await update.UpdateCommand.ExecuteAsync(null);
            check(installer.Installed?.EndsWith("TBK-Report-v2.5-Setup.exe") == true,
                "update: «Обновить» after «Позже» installs the downloaded file");

            update.AutoUpdate = false;
            check(!new UpdateSettingsStore(settingsFile).Load().AutoUpdate, "update: the automatic update switch is saved");

            // A damaged download is refused.
            var badRoot = Path.Combine(root, "Bad");
            var bad = new UpdateViewModel(new AppUpdateService(new HttpClient(new FakeGitHub(Release("v2.5", file, new string('0', 64)), file))),
                new UpdateSettingsStore(Path.Combine(badRoot, "update.json")), new FakeInstaller(), Path.Combine(badRoot, "Updates"), new Version(2, 4, 0));
            await bad.StartAsync();
            check(!bad.IsInstallPromptVisible && bad.IsErrorStatus && !File.Exists(Path.Combine(badRoot, "Updates", "TBK-Report-v2.5-Setup.exe")),
                "update: a download with a wrong checksum is refused");

            // Without the internet the start stays silent, a manual check explains.
            github.Offline = true;
            var offline = new UpdateViewModel(new AppUpdateService(new HttpClient(github), retryDelay: _ => TimeSpan.Zero),
                new UpdateSettingsStore(Path.Combine(root, "offline.json")), new FakeInstaller(), Path.Combine(root, "Off"), new Version(2, 4, 0));
            await offline.StartAsync();
            check(!offline.HasStatus && !offline.IsUpdateAvailable, "update: no internet at start shows nothing");
            await offline.CheckCommand.ExecuteAsync(null);
            check(offline.IsErrorStatus && offline.Status.Contains("интернет"), "update: a manual check without internet explains it");

            await RunPoorConnection(check, root);

            var menuFile = Path.Combine(root, "menu.json");
            check(new MenuStateStore(menuFile).Load() == new MenuStateData(true, true), "menu: both groups are expanded at first");
            new MenuStateStore(menuFile).Save(new MenuStateData(true, false));
            check(new MenuStateStore(menuFile).Load() == new MenuStateData(true, false), "menu: a collapsed group stays collapsed after a restart");
            File.WriteAllText(menuFile, "{");
            check(new MenuStateStore(menuFile).Load() == new MenuStateData(true, true), "menu: a damaged file gives the default state");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
