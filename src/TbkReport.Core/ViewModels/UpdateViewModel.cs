using System;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TbkReport.Services;

namespace TbkReport.ViewModels;

/// <summary>
/// The «Обновление» group of the settings and the «install now?» prompt of the main screen, shared by both
/// applications. With automatic update on, the start of the application checks GitHub, downloads a newer
/// release in the background and then offers to install it. «Проверить обновления» checks on request and,
/// when a newer release exists, shows «Обновить», which downloads it and offers to install it the same way.
/// </summary>
public partial class UpdateViewModel : ObservableObject
{
    private readonly AppUpdateService service;
    private readonly UpdateSettingsStore settings;
    private readonly IUpdateInstaller installer;
    private readonly string downloadDirectory;
    private readonly Version currentVersion;
    private AppUpdateRelease? release;
    private string? downloadedFile;

    public UpdateViewModel(AppUpdateService service, UpdateSettingsStore settings, IUpdateInstaller installer,
        string downloadDirectory, Version? currentVersion = null)
    {
        this.service = service;
        this.settings = settings;
        this.installer = installer;
        this.downloadDirectory = downloadDirectory;
        this.currentVersion = currentVersion ?? AppUpdateService.CurrentVersion;
        autoUpdate = settings.Load().AutoUpdate;
    }

    [ObservableProperty] private bool autoUpdate;
    [ObservableProperty] private string status = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusForeground))]
    private bool isErrorStatus;
    public string StatusForeground => IsErrorStatus ? "#FFE53935" : "#FF4CAF50";
    public bool HasStatus => !string.IsNullOrWhiteSpace(Status);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUpdateButtonVisible))]
    [NotifyCanExecuteChangedFor(nameof(CheckCommand), nameof(UpdateCommand))]
    private bool isChecking;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUpdateButtonVisible))]
    [NotifyCanExecuteChangedFor(nameof(CheckCommand), nameof(UpdateCommand))]
    private bool isDownloading;

    /// <summary>0–100 while downloading.</summary>
    [ObservableProperty] private double downloadProgress;
    [ObservableProperty] private string downloadText = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUpdateButtonVisible))]
    private bool isUpdateAvailable;

    [ObservableProperty] private bool isInstallPromptVisible;
    [ObservableProperty] private string installPrompt = "";

    /// <summary>«Обновить» in the settings: a newer release is known and nothing is running.</summary>
    public bool IsUpdateButtonVisible => IsUpdateAvailable && !IsDownloading && !IsChecking;

    private bool IsBusy => IsChecking || IsDownloading;

    partial void OnStatusChanged(string value) => OnPropertyChanged(nameof(HasStatus));

    partial void OnAutoUpdateChanged(bool value)
    {
        try { settings.Save(settings.Load() with { AutoUpdate = value }); }
        catch (Exception error) { SetStatus("Не удалось сохранить настройку обновления: " + error.Message, true); }
    }

    /// <summary>Called once at the start of the application: with automatic update on, checks and downloads quietly.</summary>
    public async Task StartAsync()
    {
        if (!AutoUpdate)
        {
            // A newer version, even half downloaded, stays for «Обновить»; what is already installed goes.
            AppUpdateService.CleanUp(downloadDirectory, currentVersion);
            return;
        }
        if (await CheckCoreAsync(quiet: true) && release is not null) await DownloadAsync();
    }

    [RelayCommand(CanExecute = nameof(CanCheck))]
    private async Task CheckAsync() => await CheckCoreAsync(quiet: false);

    private bool CanCheck() => !IsBusy;

    /// <summary>Returns true when the check reached GitHub.</summary>
    private async Task<bool> CheckCoreAsync(bool quiet)
    {
        IsChecking = true;
        SetStatus("Проверка обновлений…");
        try
        {
            var found = await service.FindNewerAsync(installer.AssetSuffix, currentVersion);
            if (found is null)
            {
                release = null;
                downloadedFile = null;
                IsUpdateAvailable = false;
                AppUpdateService.CleanUp(downloadDirectory);
                SetStatus($"Установлена последняя версия ({AppVersion.Number}).");
                return true;
            }
            if (release?.AssetName != found.AssetName) downloadedFile = null;
            release = found;
            IsUpdateAvailable = true;
            SetStatus(downloadedFile is null
                ? $"Доступна новая версия {found.Number}."
                : $"Обновление {found.Number} скачано.");
            return true;
        }
        catch (Exception)
        {
            // At start without the internet the application stays silent; a manual check explains.
            SetStatus(quiet ? "" : "Не удалось проверить обновления. Проверьте подключение к интернету.", !quiet);
            return false;
        }
        finally { IsChecking = false; }
    }

    /// <summary>«Обновить» in the settings: downloads the update, or installs it right away when it is already downloaded.</summary>
    [RelayCommand(CanExecute = nameof(CanCheck))]
    private async Task UpdateAsync()
    {
        if (release is null) return;
        if (downloadedFile is not null && System.IO.File.Exists(downloadedFile))
        {
            Install();
            return;
        }
        await DownloadAsync();
    }

    private async Task DownloadAsync()
    {
        if (release is not { } target) return;
        IsDownloading = true;
        IsInstallPromptVisible = false;
        DownloadProgress = 0;
        DownloadText = "";
        SetStatus($"Загрузка обновления {target.Number}…");
        var wasWaiting = false;
        var progress = new Progress<AppUpdateProgress>(value =>
        {
            if (!IsDownloading) return;
            if (value.Waiting != wasWaiting)
            {
                wasWaiting = value.Waiting;
                SetStatus(wasWaiting
                    ? "Нет связи. Загрузка продолжится сама, когда связь появится."
                    : $"Загрузка обновления {target.Number}…");
            }
            DownloadProgress = value.Total > 0 ? Math.Clamp(value.Received * 100.0 / value.Total, 0, 100) : 0;
            DownloadText = value.Total > 0
                ? $"{value.Received / 1048576.0:0.0} из {value.Total / 1048576.0:0.0} МБ"
                : $"{value.Received / 1048576.0:0.0} МБ";
        });
        try
        {
            downloadedFile = await service.DownloadAsync(target, downloadDirectory, progress);
            DownloadProgress = 100;
            SetStatus($"Обновление {target.Number} скачано.");
            InstallPrompt = $"Скачана новая версия ТБК Отчёт {target.Number}. Обновить сейчас?";
            IsInstallPromptVisible = true;
        }
        catch (Exception error)
        {
            downloadedFile = null;
            SetStatus(error switch
            {
                System.IO.InvalidDataException => error.Message,
                AppUpdateConnectionException => "Связь не появилась. Скачанное сохранено: нажмите «Обновить», чтобы продолжить загрузку.",
                System.IO.IOException or UnauthorizedAccessException => "Не удалось сохранить файл обновления: " + error.Message,
                _ => "Не удалось скачать обновление. Проверьте подключение к интернету и нажмите «Обновить» ещё раз."
            }, true);
        }
        finally { IsDownloading = false; }
    }

    /// <summary>«Обновить» in the prompt: starts the installation of the downloaded file.</summary>
    [RelayCommand]
    private void Install()
    {
        IsInstallPromptVisible = false;
        if (downloadedFile is null || !System.IO.File.Exists(downloadedFile))
        {
            downloadedFile = null;
            SetStatus("Файл обновления не найден. Нажмите «Обновить», чтобы скачать его снова.", true);
            return;
        }
        string? problem;
        try { problem = installer.Install(downloadedFile); }
        catch (Exception error) { problem = "Не удалось запустить установку: " + error.Message; }
        if (problem is not null) SetStatus(problem, true);
    }

    /// <summary>«Позже»: hides the prompt; «Обновить» in the settings installs the downloaded file later.</summary>
    [RelayCommand]
    private void Postpone() => IsInstallPromptVisible = false;

    private void SetStatus(string message, bool isError = false)
    {
        IsErrorStatus = isError;
        Status = message;
    }
}
