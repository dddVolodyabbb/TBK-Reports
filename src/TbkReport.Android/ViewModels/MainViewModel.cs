using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TbkReport.Services;
using TbkReport.ViewModels;
using System;
using System.Threading.Tasks;

using System.IO;

namespace TbkReport.Mobile.ViewModels;

// Mobile navigation wraps the shared report editor; switching sections retains its state.
public partial class MainViewModel : ObservableObject
{
    public MainViewModel(IAppStoragePaths storagePaths, string defaultExportLocation, string templatePath,
        AndroidExportService exportService, UpdateViewModel update)
    {
        Update = update;
        StoragePaths = storagePaths;
        HistoryStore = new ReportHistoryStore(storagePaths);
        DefaultsStore = new ReportDefaultsStore(storagePaths);
        DraftStore = new ReportDraftStore(storagePaths);
        menuState = new MenuStateStore(Path.Combine(storagePaths.DataDirectory, "menu.json"));
        (isDataMenuOpen, isSparesMenuOpen) = menuState.Load();
        Report = new ReportViewModel(HistoryStore, DefaultsStore, DraftStore,
            storagePaths.DataDirectory, defaultExportLocation,
            () => templatePath, location => location, calculateByCountByDefault: true,
            // A fresh installation starts with the built-in parts catalogue.
            spares: new SpareStore(Path.Combine(storagePaths.DataDirectory, "zip.json"), StandardSpares.Catalog, StandardSpares.AddedLater));
        ExportService = exportService;
        Report.AutoExportSavedReport = AutoExportSavedReportAsync;
        // «Отчёт за месяц» writes its PDF into the export folder chosen in the settings (Android storage access).
        if (Report.Spares?.Month is { } monthReport) monthReport.SaveFile = SaveMonthReportAsync;
        // Mail is switched off until the sign-in method is chosen: the screens have no mail controls, and without
        // Report.Mail nothing is ever sent. To bring it back, restore this line and the controls in the views.
        // Report.Mail = new ReportMailService(new MailSettingsStore(Path.Combine(storagePaths.DataDirectory, "mail.json")),
        //     new AndroidSecretProtector(), new GmailTransport());
        pendingExportLocation = Report.ExportDirectory;
    }

    public IAppStoragePaths StoragePaths { get; }
    public ReportHistoryStore HistoryStore { get; }
    public ReportDefaultsStore DefaultsStore { get; }
    public ReportDraftStore DraftStore { get; }
    public ReportViewModel Report { get; }
    public AndroidExportService ExportService { get; }
    /// <summary>The «Обновление» group of the settings and the install prompt.</summary>
    public UpdateViewModel Update { get; }

    [ObservableProperty] private bool isNavigationOpen;
    [ObservableProperty] private string currentSection = "Первая смена";
    [ObservableProperty] private string status = "";
    [ObservableProperty] private double statusOpacity = 1;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusForeground))]
    private bool isErrorStatus;
    public string StatusForeground => IsErrorStatus ? "#FFFF3B30" : "#FF4CAF50";
    public bool HasStatus => !string.IsNullOrWhiteSpace(Status);
    private long statusSequence;

    private void SetStatus(string message, bool isError = false)
    {
        var sequence = System.Threading.Interlocked.Increment(ref statusSequence);
        IsErrorStatus = isError;
        Status = message;
        StatusOpacity = 1;
        _ = HideStatusAsync(sequence, isError ? TimeSpan.FromSeconds(10) : TimeSpan.FromSeconds(5));
    }

    partial void OnStatusChanged(string value) => OnPropertyChanged(nameof(HasStatus));

    private async Task HideStatusAsync(long sequence, TimeSpan delay)
    {
        await Task.Delay(delay);
        if (System.Threading.Interlocked.Read(ref statusSequence) != sequence) return;
        StatusOpacity = 0;
        await Task.Delay(TimeSpan.FromMilliseconds(800));
        if (System.Threading.Interlocked.Read(ref statusSequence) != sequence) return;
        Status = "";
        IsErrorStatus = false;
    }

    /// <summary>Removes the message before its time is up (swiped away).</summary>
    [RelayCommand]
    private void DismissStatus()
    {
        System.Threading.Interlocked.Increment(ref statusSequence);
        Status = "";
        IsErrorStatus = false;
    }

    public void ShowExitNotification(string message) => SetStatus(message);
    // Groups of the side menu: expanded at first, then as the user left them (kept across restarts).
    private readonly MenuStateStore menuState;
    [ObservableProperty] private bool isDataMenuOpen;
    [ObservableProperty] private bool isSparesMenuOpen;

    // Swiping moves only inside the current gallery: the two shifts form one gallery and the
    // report data pages another. Switching between galleries (and opening history) goes
    // through the side menu.
    private static readonly string[] ShiftGallery = ["Первая смена", "Вторая смена"];
    private static readonly string[] DataGallery =
        ["Проблемы", "Оборудование", "Шапка отчёта", "Приём начатого коллектора"];
    private static readonly string[] SparesGallery = ["В наличии", "Комплектующие", "Отчёт за месяц"];

    private string[]? CurrentGallery =>
        Array.IndexOf(ShiftGallery, CurrentSection) >= 0 ? ShiftGallery :
        Array.IndexOf(DataGallery, CurrentSection) >= 0 ? DataGallery :
        Array.IndexOf(SparesGallery, CurrentSection) >= 0 ? SparesGallery : null;

    public bool CanSwipeSections => CurrentGallery is not null || IsHistoryReportSwipe;

    // An open history report swipes to the next (left) or previous (right) report, without page dots. Not while a
    // question about this report (delete, send, replace the exported file) is on screen.
    private bool IsHistoryReportSwipe => IsHistoryVisible && Report.IsHistoryReportVisible &&
        !Report.IsDeleteHistoryPromptVisible && !Report.IsSendEmailPromptVisible && !IsExportReplacePromptVisible;
    private const string NextHistoryReport = "history:next";
    private const string PreviousHistoryReport = "history:previous";

    /// <summary>
    /// The neighbouring page in the current gallery (or the neighbouring history report): direction 1 is the next
    /// page (swipe left), -1 the previous one. Null at the edges and outside the galleries.
    /// </summary>
    public string? GetSwipeTarget(int direction)
    {
        if (IsHistoryReportSwipe)
            return Report.CanOpenAdjacentHistoryReport(direction) ? direction > 0 ? NextHistoryReport : PreviousHistoryReport : null;
        if (CurrentGallery is not { } gallery) return null;
        var index = Array.IndexOf(gallery, CurrentSection) + Math.Sign(direction);
        return index >= 0 && index < gallery.Length ? gallery[index] : null;
    }

    /// <summary>Goes to a target from <see cref="GetSwipeTarget"/>.</summary>
    public void GoToSwipeTarget(string target)
    {
        if (target == NextHistoryReport) Report.OpenAdjacentHistoryReport(1);
        else if (target == PreviousHistoryReport) Report.OpenAdjacentHistoryReport(-1);
        else NavigateCommand.Execute(target);
    }

    public bool IsShiftGalleryVisible => IsFirstShiftVisible || IsSecondShiftVisible;
    [ObservableProperty] private bool isExportReplacePromptVisible;
    private bool pendingExportIsPdf;
    private ReportExportData? pendingExportData;

    public bool IsFirstShiftVisible => CurrentSection == "Первая смена";
    public bool IsSecondShiftVisible => CurrentSection == "Вторая смена";
    public bool IsProblemsVisible => CurrentSection == "Проблемы";
    public bool IsEquipmentVisible => CurrentSection == "Оборудование";
    public bool IsHeaderVisible => CurrentSection == "Шапка отчёта";
    public bool IsMonthlyOpeningVisible => CurrentSection == "Приём начатого коллектора";
    public bool IsDataSectionVisible => IsProblemsVisible || IsEquipmentVisible || IsHeaderVisible || IsMonthlyOpeningVisible;
    public bool IsSpareStockVisible => CurrentSection == "В наличии";
    public bool IsSparePartsVisible => CurrentSection == "Комплектующие";
    public bool IsSpareMonthVisible => CurrentSection == "Отчёт за месяц";
    public bool IsSparesSectionVisible => IsSpareStockVisible || IsSparePartsVisible || IsSpareMonthVisible;
    public bool IsReportVisible => CurrentSection is not ("История отчётов" or "Настройки") && !IsSparesSectionVisible;
    public bool IsHistoryVisible => CurrentSection == "История отчётов";
    public bool IsSettingsVisible => CurrentSection == "Настройки";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ExportLocationDisplay))]
    private string pendingExportLocation = Common.DefaultExportLocation;
    public string ExportLocationDisplay => AndroidExportService.DescribeLocation(PendingExportLocation);

    partial void OnCurrentSectionChanged(string value)
    {
        // A swipe away from «Шапка отчёта» may leave the typed field focused: save the header here too.
        Report.SaveReportDataIfChanged();
        OnPropertyChanged(nameof(IsFirstShiftVisible));
        OnPropertyChanged(nameof(IsSecondShiftVisible));
        OnPropertyChanged(nameof(IsShiftGalleryVisible));
        OnPropertyChanged(nameof(CanSwipeSections));
        OnPropertyChanged(nameof(IsProblemsVisible));
        OnPropertyChanged(nameof(IsEquipmentVisible));
        OnPropertyChanged(nameof(IsHeaderVisible));
        OnPropertyChanged(nameof(IsMonthlyOpeningVisible));
        OnPropertyChanged(nameof(IsDataSectionVisible));
        OnPropertyChanged(nameof(IsSpareStockVisible));
        OnPropertyChanged(nameof(IsSparePartsVisible));
        OnPropertyChanged(nameof(IsSpareMonthVisible));
        OnPropertyChanged(nameof(IsSparesSectionVisible));
        // Reports may have been saved or deleted since the tab was last shown.
        if (IsSpareMonthVisible) Report.Spares?.Month?.Refresh();
        OnPropertyChanged(nameof(IsReportVisible));
        OnPropertyChanged(nameof(IsHistoryVisible));
        OnPropertyChanged(nameof(IsSettingsVisible));
    }

    [RelayCommand]
    private void ToggleDataMenu()
    {
        IsDataMenuOpen = !IsDataMenuOpen;
        SaveMenuState();
    }

    [RelayCommand]
    private void ToggleSparesMenu()
    {
        IsSparesMenuOpen = !IsSparesMenuOpen;
        SaveMenuState();
    }

    private void SaveMenuState() => menuState.Save(new MenuStateData(IsDataMenuOpen, IsSparesMenuOpen));

    [RelayCommand]
    private void ToggleNavigation() => IsNavigationOpen = !IsNavigationOpen;

    [RelayCommand]
    private void Navigate(string section)
    {
        if (section != "Шапка отчёта")
        {
            if (Report.Header.IsFirstShiftSignatureEditorVisible)
                Report.Header.CancelFirstShiftSignatureEditCommand.Execute(null);
            if (Report.Header.IsSecondShiftSignatureEditorVisible)
                Report.Header.CancelSecondShiftSignatureEditCommand.Execute(null);
        }
        if (IsSettingsVisible && section != "Настройки") Report.DiscardSettingsEdit();
        // An unsaved spare parts form is closed when its page is left.
        if (IsSparesSectionVisible && section != CurrentSection) Report.Spares?.CloseForms();
        if (section == "История отчётов") Report.OpenHistoryCommand.Execute(null);
        else if (IsHistoryVisible) Report.CloseHistoryCommand.Execute(null);
        CurrentSection = section;
        Status = "";
        IsNavigationOpen = false;
    }

    [RelayCommand]
    private void OpenSettings()
    {
        PendingExportLocation = Report.ExportDirectory;
        Report.BeginSettingsEdit();
        Navigate("Настройки");
    }

    [RelayCommand]
    private async Task ChooseExportFolderAsync()
    {
        try
        {
            var location = await ExportService.ChooseFolderAsync();
            if (location is not null) PendingExportLocation = location;
        }
        catch (Exception ex) { SetStatus($"Не удалось выбрать папку: {ex.Message}", isError: true); }
    }

    [RelayCommand]
    private void ResetExportFolder() => PendingExportLocation = Common.DefaultExportLocation;

    [RelayCommand]
    private void SaveExportFolder()
    {
        try
        {
            var warning = Report.SaveSettings(PendingExportLocation);
            Report.ExportDirectory = PendingExportLocation;
            // «Учёт ЗИП» refused for missing parts: say which ones instead of «saved».
            SetStatus(warning ?? "Настройки сохранены.", isError: warning is not null);
        }
        catch (Exception ex) { SetStatus($"Не удалось сохранить настройки: {ex.Message}", isError: true); }
    }

    [RelayCommand]
    private void SaveReport()
    {
        IsNavigationOpen = false;
        Status = "";
        Report.SaveHistoryCommand.Execute(null);
    }

    [RelayCommand]
    private void EditHistoryReport()
    {
        Report.EditHistoryReportCommand.Execute(null);
        if (Report.IsEditingHistoryReport) Navigate("Первая смена");
    }

    [RelayCommand]
    private void CancelHistoryEdit()
    {
        Report.CancelHistoryEditCommand.Execute(null);
        Navigate("Первая смена");
    }

    [RelayCommand]
    private async Task ExportReportAsync()
    {
        IsNavigationOpen = false;
        await ExportAsync(false, false);
    }

    [RelayCommand]
    private async Task ExportPdfReportAsync() => await ExportAsync(true, false);

    [RelayCommand]
    private async Task ConfirmExportReplacementAsync() => await ExportAsync(pendingExportIsPdf, true);

    [RelayCommand]
    private void CancelExportReplacement()
    {
        IsExportReplacePromptVisible = false;
        pendingExportData = null;
    }

    private async Task ExportAsync(bool pdf, bool overwrite)
    {
        try
        {
            var data = overwrite ? pendingExportData : Report.PrepareExport();
            if (data is null) return;
            var result = await ExportService.ExportAsync(Report, data, pdf, overwrite);
            if (result.RequiresReplacement)
            {
                pendingExportIsPdf = pdf;
                pendingExportData = data;
                IsExportReplacePromptVisible = true;
                return;
            }
            IsExportReplacePromptVisible = false;
            pendingExportData = null;
            SetStatus(result.Message, isError: !result.Completed);
        }
        catch (IOException ex) { SetStatus($"Не удалось экспортировать отчёт: {ex.Message}", isError: true); }
        catch (Exception ex) { SetStatus($"Не удалось экспортировать отчёт: {ex.Message}", isError: true); }
    }

    private async Task<bool> SaveMonthReportAsync(string name, Action<string> write, bool overwrite)
    {
        var result = await ExportService.ExportFileAsync(Report.ExportDirectory, name, "application/pdf", write, overwrite);
        if (result.RequiresReplacement) return false;
        if (!result.Completed) throw new IOException(result.Message);
        return true;
    }

    private async Task AutoExportSavedReportAsync(ReportExportData data, bool excel, bool pdf)
    {
        if (excel)
        {
            var result = await ExportService.ExportAsync(Report, data, pdf: false, overwrite: true);
            if (!result.Completed) throw new IOException(result.Message);
        }
        if (pdf)
        {
            var result = await ExportService.ExportAsync(Report, data, pdf: true, overwrite: true);
            if (!result.Completed) throw new IOException(result.Message);
        }
    }

    [RelayCommand]
    private void Back() => HandleBack();

    public bool HandleBack()
    {
        if (Report.DataTransfer.IsConfirmationVisible)
        {
            Report.DataTransfer.CancelImport();
            return true;
        }

        if (IsNavigationOpen)
        {
            IsNavigationOpen = false;
            return true;
        }

        if (IsExportReplacePromptVisible)
        {
            CancelExportReplacement();
            return true;
        }

        if (Report.Spares?.Month is { IsReplacePromptVisible: true } monthReport)
        {
            monthReport.CancelReplaceCommand.Execute(null);
            return true;
        }

        if (Report.IsSendEmailPromptVisible)
        {
            Report.CancelSendEmailCommand.Execute(null);
            return true;
        }

        if (Report.IsNewReportConfirmPromptVisible)
        {
            Report.CancelNewReportCommand.Execute(null);
            return true;
        }

        if (Report.IsCollectorChangePromptVisible)
        {
            Report.CancelCollectorChangeCommand.Execute(null);
            return true;
        }

        if (Report.Header.IsFirstShiftSignatureEditorVisible)
        {
            Report.Header.CancelFirstShiftSignatureEditCommand.Execute(null);
            return true;
        }

        if (Report.Header.IsSecondShiftSignatureEditorVisible)
        {
            Report.Header.CancelSecondShiftSignatureEditCommand.Execute(null);
            return true;
        }

        if (IsSparesSectionVisible && Report.Spares?.CloseForms() == true) return true;

        if (IsHistoryVisible)
        {
            if (Report.IsDeleteHistoryPromptVisible)
            {
                Report.CancelHistoryDeletionCommand.Execute(null);
                return true;
            }
            if (Report.IsHistorySelectionMode)
            {
                Report.ClearHistorySelectionCommand.Execute(null);
                return true;
            }
            if (Report.SelectedHistoryDay is not null)
                Report.BackToHistoryDaysCommand.Execute(null);
            else if (Report.SelectedHistoryMonth is not null)
                Report.BackToHistoryMonthsCommand.Execute(null);
            else Navigate("Первая смена");
            return true;
        }

        if (Report.IsEditingHistoryReport)
        {
            CancelHistoryEdit();
            return true;
        }

        if (CurrentSection != "Первая смена")
        {
            Navigate("Первая смена");
            return true;
        }

        return false;
    }
}
