using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TbkReport.Models;
using TbkReport.Services;

namespace TbkReport.ViewModels;
public partial class ReportViewModel : ViewModelBase
{
    public ShiftViewModel First { get; } = new();
    public ShiftViewModel Second { get; } = new();
    public ReportHeaderViewModel Header { get; } = new();
    public ProblemsViewModel Problems { get; } = new();
    public EquipmentViewModel Equipment { get; } = new();
    private bool calculateByCount;
    public bool CalculateByCount
    {
        get => calculateByCount;
        set
        {
            if (calculateByCount == value) return;
            try { defaults.SaveCalculationMode(value); }
            catch (Exception ex)
            {
                ShowStatus($"Не удалось сохранить режим расчёта: {ex.Message}", isError: true);
                OnPropertyChanged(nameof(CalculateByCount));
                OnPropertyChanged(nameof(CalculateByNumbers));
                return;
            }
            calculateByCount = value;
            ApplyCalculationMode();
            if (ShiftSnapshot() != savedShiftSnapshot) SaveDraftIfReady();
            ShowStatus("Режим расчёта сохранён.");
        }
    }
    public bool CalculateByNumbers
    {
        get => !CalculateByCount;
        set { if (value) CalculateByCount = false; }
    }
    private bool pendingCalculateByCount;
    public bool PendingCalculateByCount
    {
        get => pendingCalculateByCount;
        set
        {
            if (pendingCalculateByCount == value) return;
            pendingCalculateByCount = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PendingCalculateByNumbers));
        }
    }
    public bool PendingCalculateByNumbers
    {
        get => !PendingCalculateByCount;
        set { if (value) PendingCalculateByCount = false; }
    }

    /// <summary>The applied colour theme; the application shell maps it to light, dark or the system theme.</summary>
    [ObservableProperty] private AppTheme theme;

    // The theme chosen on the settings page; applied together with the other settings by «Сохранить».
    private AppTheme pendingTheme;
    public AppTheme PendingTheme
    {
        get => pendingTheme;
        set
        {
            if (pendingTheme == value) return;
            pendingTheme = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PendingThemeSystem));
            OnPropertyChanged(nameof(PendingThemeLight));
            OnPropertyChanged(nameof(PendingThemeDark));
        }
    }
    public bool PendingThemeSystem
    {
        get => PendingTheme == AppTheme.System;
        set { if (value) PendingTheme = AppTheme.System; }
    }
    public bool PendingThemeLight
    {
        get => PendingTheme == AppTheme.Light;
        set { if (value) PendingTheme = AppTheme.Light; }
    }
    public bool PendingThemeDark
    {
        get => PendingTheme == AppTheme.Dark;
        set { if (value) PendingTheme = AppTheme.Dark; }
    }

    public void BeginSettingsEdit()
    {
        PendingSparesAccounting = SparesAccounting;
        pendingSparesFromStock = SparesFromStock;
        NotifyPendingSparesSource();
        PendingCalculateByCount = CalculateByCount;
        PendingAutoExportExcel = AutoExportExcel;
        PendingAutoExportPdf = AutoExportPdf;
        PendingTheme = Theme;
        ResetPendingMailSettings();
    }

    public void DiscardSettingsEdit()
    {
        PendingSparesAccounting = SparesAccounting;
        pendingSparesFromStock = SparesFromStock;
        NotifyPendingSparesSource();
        PendingCalculateByCount = CalculateByCount;
        PendingAutoExportExcel = AutoExportExcel;
        PendingAutoExportPdf = AutoExportPdf;
        PendingTheme = Theme;
        ResetPendingMailSettings();
    }

    /// <summary>
    /// Saves the settings page. Returns a message when something was not applied: «Учёт ЗИП» is not switched on while
    /// the reports used more of some part than «В наличии» holds; the switch goes back off, the rest is saved.
    /// </summary>
    public string? SaveSettings(string exportPath)
    {
        var warning = RefuseSparesAccountingIfShort();
        SavePendingMailSettings();
        defaults.SaveSettings(exportPath, PendingCalculateByCount, PendingAutoExportExcel, PendingAutoExportPdf, PendingTheme,
            HasSpares ? PendingSparesAccounting : null, HasSpares ? PendingSparesFromStock : null);
        Theme = PendingTheme;
        if (HasSpares)
        {
            // With «Учёт ЗИП» on the source is «из наличия» and stays so after the accounting is switched off again.
            pendingSparesFromStock = PendingSparesFromStock;
            SparesAccounting = PendingSparesAccounting;
            SparesFromStock = pendingSparesFromStock;
        }
        if (calculateByCount != PendingCalculateByCount)
        {
            calculateByCount = PendingCalculateByCount;
            ApplyCalculationMode();
            if (ShiftSnapshot() != savedShiftSnapshot) SaveDraftIfReady();
        }
        AutoExportExcel = PendingAutoExportExcel;
        AutoExportPdf = PendingAutoExportPdf;
        AutoSendEmail = mail?.AutoSend == true && AutoExportPdf;
        NotifySendEmailAvailability();
        return warning;
    }

    private void ApplyCalculationMode()
    {
        var wasApplying = isApplyingReport;
        isApplyingReport = true;
        try
        {
            First.SetCountMode(calculateByCount);
            Second.SetCountMode(calculateByCount);
            UpdateCountSeeds();
        }
        finally { isApplyingReport = wasApplying; }
        OnPropertyChanged(nameof(CalculateByCount));
        OnPropertyChanged(nameof(CalculateByNumbers));
    }

    private void UpdateCountSeeds()
    {
        if (!calculateByCount) return;
        if (First.StartTime is not null || First.WeldedCountText.Length > 0) First.SetAutomaticFirst(reservedNextJointNumber);
        if (Second.StartTime is not null || Second.WeldedCountText.Length > 0) Second.SetAutomaticFirst(GetNextSecondJoint());
    }
    [ObservableProperty] private string exportStatus = "";
    [ObservableProperty] private double exportStatusOpacity = 1;
    [ObservableProperty] private bool isErrorStatus;
    [ObservableProperty] private DateTimeOffset? reportDate = DateTimeOffset.Now.Date;
    /// <summary>Today's date for the «no reports for future dates» rule; the checks replace it.</summary>
    public static Func<DateTime> Today { get; set; } = () => DateTime.Today;
    private static bool IsFutureDate(DateTime date) => date.Date > Today().Date;
    private static string FutureDateMessage(DateTime date) =>
        $"Дата отчёта {date:dd-MM-yyyy} ещё не наступила. Отчёт можно сохранить только за сегодня или прошедшие дни. Проверьте дату.";
    [ObservableProperty] private HistoryReportItem? selectedHistory;
    public ObservableCollection<HistoryReportItem> History { get; } = new();
    public ObservableCollection<HistoryMonthItem> HistoryMonths { get; } = new();
    public ObservableCollection<HistoryDayItem> HistoryDays { get; } = new();
    [ObservableProperty] private HistoryMonthItem? selectedHistoryMonth;
    [ObservableProperty] private HistoryDayItem? selectedHistoryDay;
    [ObservableProperty] private ReportExportData? selectedHistoryReport;
    [ObservableProperty] private bool isHistoryEmpty;
    [ObservableProperty] private bool isHistoryViewVisible;
    [ObservableProperty] private bool isSettingsViewVisible;
    [ObservableProperty] private bool isExportReplacePromptVisible;
    [ObservableProperty] private bool isNewReportConfirmPromptVisible;
    [ObservableProperty] private bool isEditingHistoryReport;
    [ObservableProperty] private string editingHistoryNotice = "";
    [ObservableProperty] private string exportDirectory = "";
    [ObservableProperty] private string monthlyOpeningLastJoint = "";
    [ObservableProperty] private string monthlyOpeningFirstWelded = "";
    [ObservableProperty] private string monthlyOpeningSecondWelded = "";
    [ObservableProperty] private string monthlyOpeningFirstRepairs = "";
    [ObservableProperty] private string monthlyOpeningSecondRepairs = "";
    public string MonthlyOpeningScope => Header.CollectorNumber is { } number
        ? $"Начальные данные для ГК {number}"
        : "Начальные данные для отчётов без ГК";
    [ObservableProperty] private bool autoExportExcel;
    [ObservableProperty] private bool autoExportPdf;
    [ObservableProperty] private bool pendingAutoExportExcel;
    [ObservableProperty] private bool pendingAutoExportPdf;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMonthlyOpeningSectionSelected))]
    private int selectedReportDataSectionIndex;
    public bool IsMonthlyOpeningSectionSelected => SelectedReportDataSectionIndex == 3;
    public bool IsReportViewVisible => !IsHistoryViewVisible && !IsSettingsViewVisible && !IsSparesViewVisible;
    public bool IsReportDateEditable => !IsEditingHistoryReport;
    public string StatusForeground => IsErrorStatus ? "#FFFF3B30" : "#FF4CAF50";
    public bool HasExportStatus => !string.IsNullOrWhiteSpace(ExportStatus);
    public bool IsHistoryMonthListVisible => SelectedHistoryMonth is null;
    public bool IsHistoryDayListVisible => SelectedHistoryMonth is not null && SelectedHistoryDay is null;
    public bool IsHistoryReportVisible => SelectedHistoryReport is not null;
    public string[] SelectedHistoryProblems => (SelectedHistoryReport?.Problems ?? Array.Empty<string>())
        .Select((text, index) => $"{index + 1}) {text}").ToArray();
    partial void OnSelectedHistoryMonthChanged(HistoryMonthItem? value)
    {
        OnPropertyChanged(nameof(IsHistoryMonthListVisible));
        OnPropertyChanged(nameof(IsHistoryDayListVisible));
    }
    partial void OnSelectedHistoryDayChanged(HistoryDayItem? value) => OnPropertyChanged(nameof(IsHistoryDayListVisible));
    partial void OnSelectedHistoryReportChanged(ReportExportData? value)
    {
        OnPropertyChanged(nameof(IsHistoryReportVisible));
        OnPropertyChanged(nameof(SelectedHistoryProblems));
        LoadSelectedHistorySpares(value);
        NotifySendEmailAvailability();
    }
    partial void OnIsHistoryViewVisibleChanged(bool value)
    {
        OnPropertyChanged(nameof(IsReportViewVisible));
        NotifySendEmailAvailability();
    }
    partial void OnIsSettingsViewVisibleChanged(bool value) => OnPropertyChanged(nameof(IsReportViewVisible));
    partial void OnIsErrorStatusChanged(bool value) => OnPropertyChanged(nameof(StatusForeground));
    partial void OnExportStatusChanged(string value) => OnPropertyChanged(nameof(HasExportStatus));
    partial void OnIsEditingHistoryReportChanged(bool value)
    {
        OnPropertyChanged(nameof(IsReportDateEditable));
        RefreshSpareChoices();
    }
    partial void OnReportDateChanged(DateTimeOffset? value)
    {
        NotifySendEmailAvailability();
        isChangingReportDate = true;
        try
        {
            if (value is { } date)
            {
                if (!isApplyingReport && IsFutureDate(date.Date)) ShowStatus(FutureDateMessage(date.Date), isError: true);
                reservedNextJointNumber = history.GetNextJointNumber(date.Date, Header.CollectorNumber);
                LoadMonthlyOpeningInputs(date.Date);
                if (!isApplyingReport)
                {
                    if (First.StartTime is not null) First.SetAutomaticFirst(reservedNextJointNumber);
                    if (Second.StartTime is not null) Second.SetAutomaticFirst(GetNextSecondJoint());
                    UpdateCountSeeds();
                }
            }
        }
        finally { isChangingReportDate = false; }
        if (System.IO.File.Exists(draft.FilePath)) SaveDraftIfReady();
    }
    private readonly ExcelReportExporter exporter = new();
    private readonly PdfReportExporter pdfExporter = new();
    private readonly ReportHistoryStore history;
    private readonly ReportDefaultsStore defaults;
    private readonly ReportDraftStore draft;
    private string reservedNextJointNumber = "1";
    private bool isApplyingReport;
    private bool isChangingReportDate;
    private bool isDraftTrackingReady;
    private string savedShiftSnapshot = "";
    private string savedReportDataSnapshot = "";
    // Header, problems and equipment as last written to (or read from) the defaults store.
    private string savedDefaultsSnapshot = "";
    private string? pendingExportPath;
    private ReportExportData? pendingExportData;
    private bool pendingExportIsPdf;
    private DateTime? editingHistoryDate;
    private int? editingHistoryCollector;
    private readonly string rootDirectory;
    private readonly string pdfFontDirectory;
    private readonly Func<string> findExcelTemplate;
    private readonly Func<string, string> resolveExportLocation;
    public Func<ReportExportData, bool, bool, System.Threading.Tasks.Task>? AutoExportSavedReport { get; set; }

    public ReportViewModel(ReportHistoryStore history, ReportDefaultsStore defaults, ReportDraftStore draft,
        string rootDirectory, string defaultExportDirectory, Func<string> findExcelTemplate,
        Func<string, string> resolveExportLocation, bool calculateByCountByDefault = false,
        string? pdfFontDirectory = null, SpareStore? spares = null)
    {
        this.rootDirectory = rootDirectory;
        // Extracted PDF fonts are application temporary files and must not land in the export folder.
        this.pdfFontDirectory = pdfFontDirectory ?? Path.Combine(rootDirectory, "Temp", "PdfFonts");
        this.findExcelTemplate = findExcelTemplate;
        this.resolveExportLocation = resolveExportLocation;
        exportDirectory = defaultExportDirectory;
        this.history = history;
        this.defaults = defaults;
        this.draft = draft;
        Header.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName != nameof(ReportHeaderViewModel.CollectorNumber)) return;
            // A confirmation shown for another number no longer applies.
            IsCollectorChangePromptVisible = false;
            OnPropertyChanged(nameof(MonthlyOpeningScope));
            NotifySendEmailAvailability();
            if (!isDraftTrackingReady || isApplyingReport) return;
            try
            {
                reservedNextJointNumber = history.GetNextJointNumber(CurrentReportDate, Header.CollectorNumber);
                LoadMonthlyOpeningInputs(CurrentReportDate);
                isApplyingReport = true;
                try
                {
                    First.ChangeCollectorStart(reservedNextJointNumber);
                    Second.ChangeCollectorStart(GetNextSecondJoint());
                }
                finally { isApplyingReport = false; }
                if (File.Exists(draft.FilePath)) SaveDraftIfReady();
            }
            catch (Exception error) { ShowStatus(error.Message, isError: true); }
        };
        calculateByCount = calculateByCountByDefault;
        pendingCalculateByCount = calculateByCountByDefault;
        First.PropertyChanged += (_, e) => {
            if (!isApplyingReport)
            {
                if (e.PropertyName == nameof(ShiftViewModel.StartTime) && First.StartTime is not null)
                    First.SetAutomaticFirst(reservedNextJointNumber);
                if (e.PropertyName == nameof(ShiftViewModel.WeldedCountText) && CalculateByCount && First.WeldedCountText.Length > 0)
                    First.SetAutomaticFirst(reservedNextJointNumber);
                if (e.PropertyName == nameof(ShiftViewModel.Welded) &&
                    (Second.StartTime is not null || (CalculateByCount && Second.WeldedCountText.Length > 0)))
                    Second.SetAutomaticFirst(GetNextSecondJoint());
            }
            if (IsDraftProperty(e.PropertyName)) SaveDraftIfReady();
        };
        Second.PropertyChanged += (_, e) =>
        {
            if (!isApplyingReport && e.PropertyName == nameof(ShiftViewModel.StartTime) && Second.StartTime is not null)
                Second.SetAutomaticFirst(GetNextSecondJoint());
            if (!isApplyingReport && e.PropertyName == nameof(ShiftViewModel.WeldedCountText) && CalculateByCount &&
                Second.WeldedCountText.Length > 0)
                Second.SetAutomaticFirst(GetNextSecondJoint());
            if (IsDraftProperty(e.PropertyName)) SaveDraftIfReady();
        };
        First.Comments.CollectionChanged += (_, _) => SaveDraftIfReady();
        Second.Comments.CollectionChanged += (_, _) => SaveDraftIfReady();
        try { InitializeSpares(spares); }
        catch (Exception ex) { ShowStatus(ex.Message, isError: true); }
        try
        {
            if (defaults.Load() is { } storedDefaults) ApplyDefaults(storedDefaults);
            else ApplyCalculationMode();
        }
        catch (Exception ex) { ShowStatus(ex.Message, isError: true); }
        MarkCurrentStateSaved();
        savedDefaultsSnapshot = savedReportDataSnapshot;
        Problems.ItemsChanged += SaveReportDataIfChanged;
        Equipment.ItemsChanged += SaveReportDataIfChanged;
        Header.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(ReportHeaderViewModel.IsFirstShiftSignatureEditorVisible)
                    or nameof(ReportHeaderViewModel.IsSecondShiftSignatureEditorVisible) &&
                !Header.IsFirstShiftSignatureEditorVisible && !Header.IsSecondShiftSignatureEditorVisible)
                SaveReportDataIfChanged();
        };
        try
        {
            RefreshHistory();
            if (draft.Load() is { } storedDraft)
            {
                ApplyDraft(storedDraft);
                ShowStatus("Черновик восстановлен.");
            }
            else
            {
                reservedNextJointNumber = history.GetNextJointNumber(CurrentReportDate, Header.CollectorNumber);
                LoadMonthlyOpeningInputs(CurrentReportDate);
            }
        }
        catch (Exception ex) { ShowStatus(ex.Message, isError: true); }
        finally { isDraftTrackingReady = true; }
    }

    private void SaveDraftIfReady()
    {
        if (!isDraftTrackingReady || isApplyingReport || isChangingReportDate || IsEditingHistoryReport) return;
        try
        {
            var data = new ReportDraftData(1, CurrentReportDate, First.ToDraftData(), Second.ToDraftData());
            // The date alone is not a draft: with both shifts empty nothing is kept, and an old draft is removed.
            if (data.First.IsEmpty && data.Second.IsEmpty) draft.Delete();
            else draft.Save(data);
        }
        catch (Exception ex) { ShowStatus($"Не удалось сохранить черновик: {ex.Message}", isError: true); }
    }

    private static bool IsDraftProperty(string? propertyName) => propertyName is
        nameof(ShiftViewModel.FirstJoint) or nameof(ShiftViewModel.LastJoint) or
        nameof(ShiftViewModel.WeldedCountText) or
        nameof(ShiftViewModel.StartTime) or nameof(ShiftViewModel.StopTime) or
        nameof(ShiftViewModel.Repairs) or nameof(ShiftViewModel.NewCommentTime) or
        nameof(ShiftViewModel.NewCommentEndTime) or nameof(ShiftViewModel.NewCommentText) or
        nameof(ShiftViewModel.IsCommentTimeRange) or nameof(ShiftViewModel.EditingComment);

    private void ApplyDraft(ReportDraftData data)
    {
        isApplyingReport = true;
        try
        {
            ReportDate = new DateTimeOffset(data.Date.Date);
            reservedNextJointNumber = history.GetNextJointNumber(data.Date, Header.CollectorNumber);
            LoadMonthlyOpeningInputs(data.Date);
            First.LoadDraft(data.First);
            Second.LoadDraft(data.Second);
            UpdateCountSeeds();
        }
        finally { isApplyingReport = false; }
    }

    public DateTime CurrentReportDate => ReportDate?.Date ?? throw new InvalidOperationException("Выберите дату отчёта.");

    private string GetNextSecondJoint() =>
        First.Welded > 0 && int.TryParse(First.LastJoint, out var last)
            ? ((long)last + 1).ToString(CultureInfo.InvariantCulture)
            : reservedNextJointNumber;

    private ReportExportData CurrentReport() => new(CurrentReportDate, ToReportData(First), ToReportData(Second))
        { Header = Header.ToData(), Problems = Problems.ToData(), Equipment = Equipment.ToData() };
    private string ShiftSnapshot() => JsonSerializer.Serialize(new { ReportDate, First = ToReportData(First), Second = ToReportData(Second),
        FirstCountInput = CalculateByCount && First.CountValidation.Length > 0 ? First.WeldedCountText : null,
        SecondCountInput = CalculateByCount && Second.CountValidation.Length > 0 ? Second.WeldedCountText : null,
        FirstSpares = First.Spares.ToData(), SecondSpares = Second.Spares.ToData() });
    private string ReportDataSnapshot() => JsonSerializer.Serialize(new { Header = Header.ToData(), Problems = Problems.ToData(), Equipment = Equipment.ToData() });
    private void MarkCurrentStateSaved()
    {
        savedShiftSnapshot = ShiftSnapshot();
        savedReportDataSnapshot = ReportDataSnapshot();
    }
    private void ValidateReport()
    {
        if (!IsEditingHistoryReport && IsFutureDate(CurrentReportDate))
            throw new InvalidOperationException(FutureDateMessage(CurrentReportDate));
        if (Equipment.HasDraft)
            throw new InvalidOperationException("Сначала добавьте оборудование или сохраните его изменения.");
        if (Problems.HasDraft)
            throw new InvalidOperationException("Сначала добавьте проблему или сохраните её изменения.");
        if (First.Validation.Length > 0 || Second.Validation.Length > 0)
            throw new InvalidOperationException("Проверьте номера, количество стыков и число ремонтов в обеих сменах.");
        if (First.StartTime is null && Second.StartTime is null && First.Comments.Count == 0 && Second.Comments.Count == 0)
        {
            First.HighlightMissingRequiredFields(highlightMissingStart: true);
            Second.HighlightMissingRequiredFields(highlightMissingStart: true);
            throw new InvalidOperationException("Укажите время старта хотя бы в одной смене или добавьте комментарий с причиной отсутствия сварки.");
        }
        ValidateHeader();
        var firstIncomplete = First.HighlightMissingRequiredFields();
        var secondIncomplete = Second.HighlightMissingRequiredFields();
        if (firstIncomplete || secondIncomplete)
            throw new InvalidOperationException("Заполните обязательные поля начатой смены, выделенные красным.");
        var firstWithoutStart = First.HighlightWorkDataWithoutStart();
        var secondWithoutStart = Second.HighlightWorkDataWithoutStart();
        if (firstWithoutStart || secondWithoutStart)
            throw new InvalidOperationException("В смене без времени старта должны быть только комментарии. Укажите время старта или очистите поля, выделенные красным.");
        if (First.NewCommentText.Trim().Length > 0 || Second.NewCommentText.Trim().Length > 0)
            throw new InvalidOperationException("Сначала добавьте комментарий или сохраните его изменения.");
        if (First.Spares.HasDraft || Second.Spares.HasDraft)
            throw new InvalidOperationException("Сначала добавьте расход ЗИП в отчёт или очистите его поля.");
    }

    private void ValidateHeader()
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(Header.Customer)) missing.Add("заказчик");
        if (string.IsNullOrWhiteSpace(Header.Project)) missing.Add("проект");
        if (string.IsNullOrWhiteSpace(Header.Site)) missing.Add("участок");
        if (string.IsNullOrWhiteSpace(Header.Complex)) missing.Add("комплекс");
        if (string.IsNullOrWhiteSpace(Header.Pipe)) missing.Add("труба");
        // Required for every new report. An older history report saved without a collector may stay without one
        // (or get a number while it is edited); a report that has a number cannot lose it.
        if (Header.CollectorNumber is null && !(IsEditingHistoryReport && editingHistoryCollector is null))
            missing.Add("№ газового коллектора");
        if (missing.Count > 0)
            throw new InvalidOperationException($"Заполните обязательные поля шапки отчёта: {string.Join(", ", missing)}.");

        var firstHasReport = ShiftHasReportData(First);
        var secondHasReport = ShiftHasReportData(Second);
        if (firstHasReport && string.IsNullOrWhiteSpace(Header.FirstShiftTechnician1))
            throw new InvalidOperationException("Укажите в шапке хотя бы одного техника первой смены в поле «Техник 1».");
        if (secondHasReport && string.IsNullOrWhiteSpace(Header.SecondShiftTechnician1))
            throw new InvalidOperationException("Укажите в шапке хотя бы одного техника второй смены в поле «Техник 1».");
        if (!string.IsNullOrWhiteSpace(Header.FirstShiftTechnician1) && string.IsNullOrWhiteSpace(Header.FirstShiftSignature))
            throw new InvalidOperationException("Добавьте в шапке подпись первого техника первой смены.");
        if (!string.IsNullOrWhiteSpace(Header.SecondShiftTechnician1) && string.IsNullOrWhiteSpace(Header.SecondShiftSignature))
            throw new InvalidOperationException("Добавьте в шапке подпись первого техника второй смены.");
    }

    private static bool ShiftHasReportData(ShiftViewModel shift) =>
        shift.StartTime is not null || shift.StopTime is not null ||
        !string.IsNullOrWhiteSpace(shift.FirstJoint) || !string.IsNullOrWhiteSpace(shift.LastJoint) ||
        !string.IsNullOrWhiteSpace(shift.WeldedCountText) || !string.IsNullOrWhiteSpace(shift.Repairs) ||
        shift.Comments.Count > 0;

    [RelayCommand]
    private async System.Threading.Tasks.Task SaveHistoryAsync()
    {
        ReportExportData savedReport;
        var savedStatus = "Отчёт сохранён.";
        IsCollectorChangePromptVisible = false;
        try
        {
            ValidateReport();
            savedReport = CurrentReport();
            var firstSpares = First.Spares.ToData();
            var secondSpares = Second.Spares.ToData();
            if (IsEditingHistoryReport)
            {
                if (editingHistoryDate is not { } editedDate)
                    throw new InvalidOperationException("Не выбран редактируемый отчёт.");
                if (CurrentReportDate != editedDate.Date)
                    throw new InvalidOperationException("Дату отчёта при редактировании истории изменять нельзя.");
                var previousCollector = editingHistoryCollector;
                var newCollector = Header.CollectorNumber;
                var collectorChanged = newCollector != previousCollector;
                if (collectorChanged && history.Load(editedDate, newCollector) is not null)
                    throw new InvalidOperationException($"Отчёт за {editedDate:dd-MM-yyyy} для {CollectorName(newCollector)} уже есть в истории. Сначала удалите его или укажите другой номер ГК.");
                // The stock is checked before the report is written and changed right after it.
                spareStore?.EnsureAvailable(editedDate, previousCollector, firstSpares, secondSpares);
                if (collectorChanged && !isCollectorChangeConfirmed)
                {
                    CollectorChangePrompt = $"Номер ГК отчёта за {editedDate.ToString("dd MMMM yyyy", CultureInfo.GetCultureInfo("ru-RU"))} " +
                        $"меняется: {CollectorName(previousCollector)} → {CollectorName(newCollector)}. Номера стыков будут пересчитаны " +
                        $"в этом отчёте, в следующих отчётах {CollectorName(previousCollector)} и в отчётах {CollectorName(newCollector)} " +
                        "с этой даты. Время, количество стыков, комментарии и ЗИП не изменятся. Сохранить?";
                    IsCollectorChangePromptVisible = true;
                    return;
                }
                // A changed report may be sent to the management again; a moved one is a new report for the new collector.
                ForgetSentReport(editedDate, previousCollector);
                if (collectorChanged)
                {
                    history.ChangeCollector(savedReport, previousCollector);
                    spareStore?.RemoveReportUsage(editedDate, previousCollector);
                    spareStore?.ApplyReportUsage(editedDate, newCollector, firstSpares, secondSpares);
                    // The joint numbers were re-chained: export and mail the report as it is stored now.
                    savedReport = history.Load(editedDate, newCollector) ?? savedReport;
                }
                else
                {
                    history.Update(savedReport);
                    spareStore?.ApplyReportUsage(editedDate, previousCollector, firstSpares, secondSpares);
                }
                RestoreDraftAfterHistoryEdit(collectorChanged ? new[] { previousCollector, newCollector } : null);
                RefreshHistory();
                if (collectorChanged) savedStatus = "Отчёт сохранён. Номер ГК изменён, номера стыков пересчитаны.";
            }
            else
            {
                if (history.Load(CurrentReportDate, Header.CollectorNumber) is not null)
                    throw new InvalidOperationException(Header.CollectorNumber is { } number
                        ? $"Отчёт за {CurrentReportDate:dd-MM-yyyy} для ГК {number} уже сохранён. Повторное сохранение запрещено."
                        : $"Отчёт за {CurrentReportDate:dd-MM-yyyy} уже сохранён. Повторное сохранение запрещено.");
                spareStore?.EnsureAvailable(CurrentReportDate, Header.CollectorNumber, firstSpares, secondSpares);
                history.Save(savedReport);
                spareStore?.ApplyReportUsage(CurrentReportDate, Header.CollectorNumber, firstSpares, secondSpares);
                // The form is cleared at once for the next report; the header, equipment and problems stay as they are.
                ClearReportForm(savedReport.Header, savedReport.Problems, savedReport.Equipment);
                RefreshHistory();
                savedStatus = "Отчёт сохранён. Можно заполнять новый.";
            }
            ShowStatus(savedStatus);
        }
        catch (Exception ex)
        {
            ShowStatus($"Не удалось сохранить историю: {ex.Message}", isError: true);
            return;
        }

        var exportData = savedReport with { MonthlyTotals = history.GetMonthlyTotals(savedReport) };
        var exported = false;
        if ((AutoExportExcel || AutoExportPdf) && AutoExportSavedReport is not null)
        {
            try
            {
                await AutoExportSavedReport(exportData, AutoExportExcel, AutoExportPdf);
                exported = true;
            }
            catch (Exception ex)
            {
                // A failed export never sends a mail: the user fixes the export first.
                ShowStatus($"Отчёт сохранён, но не удалось выполнить автоматический экспорт: {ExportErrorMessage(ex)}" +
                    (ShouldAutoSendEmail ? " На почту отчёт не отправлен." : ""), isError: true);
                return;
            }
        }

        if (!ShouldAutoSendEmail)
        {
            if (exported) ShowStatus("Отчёт сохранён. Автоматический экспорт выполнен.");
            return;
        }
        var done = exported ? "Отчёт сохранён и экспортирован" : "Отчёт сохранён";
        if (mail!.FindSent(exportData.Date, exportData.Header?.CollectorNumber) is { } mark)
        {
            ShowStatus($"{done}. На почту не отправлен: этот отчёт уже отправлен {SentText(mark)}.");
            return;
        }
        try
        {
            ShowStatus($"{done}. Отправка на почту…");
            await SendReportByMailAsync(exportData);
            ShowStatus($"{done} и отправлен на почту руководству.");
        }
        catch (Exception ex)
        {
            ShowStatus($"{done}, но не отправлен на почту: {(ex is MailException ? ex.Message : ExportErrorMessage(ex))} " +
                "Отправьте его вручную через «Отправить на почту».", isError: true);
        }
    }

    /// <summary>
    /// Saves the header, problems and equipment for the next reports, if they changed since the last save.
    /// There is no save button: Core calls this after a problem or equipment is added, changed or removed
    /// and after a signature editor closes; views call it when a header field loses focus and when the app
    /// is closed or sent to the background. Typed but not added problem/equipment drafts are not saved.
    /// While a history report is edited its data belongs to that report and is not saved here.
    /// </summary>
    public void SaveReportDataIfChanged()
    {
        if (!isDraftTrackingReady || isApplyingReport || IsEditingHistoryReport || isReportDataSaveBlockedByImport) return;
        var snapshot = ReportDataSnapshot();
        if (snapshot == savedDefaultsSnapshot) return;
        try
        {
            defaults.Save(Header.ToData(), Equipment.ToData(), Problems.ToData(), ExportDirectory);
            savedDefaultsSnapshot = snapshot;
            savedReportDataSnapshot = snapshot;
            ShowStatus("Данные отчёта сохранены.");
        }
        catch (Exception ex) { ShowStatus($"Не удалось сохранить данные отчёта: {ex.Message}", isError: true); }
    }

    [ObservableProperty] private bool isDeleteHistoryPromptVisible;
    [ObservableProperty] private string deleteHistoryPrompt = "";
    private HistoryReportKey[]? pendingHistoryDeletion;

    [RelayCommand]
    private void DeleteHistoryReport()
    {
        if (SelectedHistoryReport is not { } report) return;
        AskHistoryDeletion(new[] { new HistoryReportKey(report.Date.Date, report.Header?.CollectorNumber) });
    }

    private void AskHistoryDeletion(HistoryReportKey[] keys)
    {
        if (keys.Length == 0) return;
        pendingHistoryDeletion = keys;
        var russian = CultureInfo.GetCultureInfo("ru-RU");
        if (keys.Length == 1)
        {
            var key = keys[0];
            var collector = key.CollectorNumber is { } number ? $" для ГК {number}" : "";
            DeleteHistoryPrompt = $"Удалить отчёт за {key.Date.ToString("dd MMMM yyyy", russian)}{collector} из истории? Это действие нельзя отменить.";
        }
        else
            DeleteHistoryPrompt = $"Удалить из истории {keys.Length} {HistoryMonthItem.ReportWord(keys.Length)}? Это действие нельзя отменить.";
        IsDeleteHistoryPromptVisible = true;
    }

    [RelayCommand]
    private void CancelHistoryDeletion()
    {
        pendingHistoryDeletion = null;
        IsDeleteHistoryPromptVisible = false;
    }

    [RelayCommand]
    private void ConfirmHistoryDeletion()
    {
        if (!IsDeleteHistoryPromptVisible || pendingHistoryDeletion is not { Length: > 0 } keys) return;
        var date = keys[0].Date;
        var deletedCount = 0;
        try
        {
            foreach (var key in keys)
            {
                if (history.Delete(key.Date, key.CollectorNumber)) deletedCount++;
                // The spare parts of a deleted report go back to the stock.
                spareStore?.RemoveReportUsage(key.Date, key.CollectorNumber);
                ForgetSentReport(key.Date, key.CollectorNumber);
            }
            ShowStatus(keys.Length == 1
                ? deletedCount == 1 ? "Отчёт удалён из истории." : "Этот отчёт уже отсутствует в истории."
                : $"Удалено из истории: {deletedCount} {HistoryMonthItem.ReportWord(deletedCount)}.");
        }
        catch (Exception ex) { ShowStatus($"Не удалось удалить отчёт: {ex.Message}", isError: true); }
        finally
        {
            // Also after a failure part-way: the lists show what is stored now.
            CancelHistoryDeletion();
            RefreshHistory();
            SelectHistoryMonth(HistoryMonths.FirstOrDefault(month => month.Year == date.Year && month.Month == date.Month));
            reservedNextJointNumber = history.GetNextJointNumber(CurrentReportDate, Header.CollectorNumber);
        }
    }

    // Choosing several reports in the day list (Android: hold a report, then tap others).
    public bool IsHistorySelectionMode => HistoryDays.Any(day => day.IsSelected);
    public int HistorySelectionCount => HistoryDays.Count(day => day.IsSelected);
    public string HistorySelectionText => $"Выбрано: {HistorySelectionCount} {HistoryMonthItem.ReportWord(HistorySelectionCount)}";
    /// <summary>Only one chosen report can be edited; several can only be deleted.</summary>
    public bool CanEditHistorySelection => HistorySelectionCount == 1;
    public IReadOnlyList<HistoryDayItem> SelectedHistoryDays => HistoryDays.Where(day => day.IsSelected).ToArray();

    /// <summary>Marks or unmarks a report of the day list.</summary>
    public void ToggleHistoryDaySelection(HistoryDayItem day)
    {
        var index = HistoryDays.IndexOf(day);
        if (index < 0) return;
        CancelHistoryDeletion();
        HistoryDays[index] = day with { IsSelected = !day.IsSelected };
        NotifyHistorySelection();
    }

    [RelayCommand]
    private void ClearHistorySelection()
    {
        CancelHistoryDeletion();
        for (var i = 0; i < HistoryDays.Count; i++)
            if (HistoryDays[i].IsSelected) HistoryDays[i] = HistoryDays[i] with { IsSelected = false };
        NotifyHistorySelection();
    }

    [RelayCommand]
    private void DeleteSelectedHistoryReports() =>
        AskHistoryDeletion(SelectedHistoryDays.Select(day => new HistoryReportKey(day.Date, day.CollectorNumber)).ToArray());

    /// <summary>Opens the one chosen report (the day list selection ends); editing then goes as from the report.</summary>
    public bool OpenSelectedHistoryReport()
    {
        if (SelectedHistoryDays is not [var day]) return false;
        ClearHistorySelection();
        SelectHistoryDay(HistoryDays.First(item => item.Date == day.Date && item.CollectorNumber == day.CollectorNumber));
        return SelectedHistoryReport is not null;
    }

    private void NotifyHistorySelection()
    {
        OnPropertyChanged(nameof(IsHistorySelectionMode));
        OnPropertyChanged(nameof(HistorySelectionCount));
        OnPropertyChanged(nameof(HistorySelectionText));
        OnPropertyChanged(nameof(CanEditHistorySelection));
    }

    [RelayCommand]
    private void SelectHistoryMonth(HistoryMonthItem? month)
    {
        CancelHistoryDeletion();
        SelectedHistoryMonth = month;
        SelectedHistoryDay = null;
        SelectedHistoryReport = null;
        HistoryDays.Clear();
        if (month is not null)
            foreach (var day in GetFilteredReports(month.Year, month.Month).Select(key => new HistoryDayItem(key.Date, key.CollectorNumber, key.IdleDisplay)))
                HistoryDays.Add(day);
        NotifyHistorySelection();
    }

    [RelayCommand]
    private void SelectHistoryDay(HistoryDayItem? day)
    {
        CancelHistoryDeletion();
        SelectedHistoryDay = day;
        var report = day is null ? null : history.Load(day.Date, day.CollectorNumber);
        SelectedHistoryReport = report is null ? null : report with { MonthlyTotals = history.GetMonthlyTotals(report) };
    }

    /// <summary>
    /// Whether the open history report has a neighbour: direction 1 is the next (later) report, -1 the previous one.
    /// Reports go in history order (date, then collector number on the same date) across months.
    /// </summary>
    public bool CanOpenAdjacentHistoryReport(int direction) => FindAdjacentHistoryReport(direction) is not null;

    /// <summary>Opens the next (1) or previous (-1) report of the history, in another month too.</summary>
    public bool OpenAdjacentHistoryReport(int direction)
    {
        if (FindAdjacentHistoryReport(direction) is not { } target) return false;
        var month = HistoryMonths.FirstOrDefault(item => item.Year == target.Date.Year && item.Month == target.Date.Month);
        if (month is null) return false;
        if (SelectedHistoryMonth != month) SelectHistoryMonth(month);
        var day = HistoryDays.FirstOrDefault(item => item.Date == target.Date && item.CollectorNumber == target.CollectorNumber);
        if (day is null) return false;
        SelectHistoryDay(day);
        return true;
    }

    private HistoryReportKey? FindAdjacentHistoryReport(int direction)
    {
        if (direction == 0 || SelectedHistoryDay is not { } current || SelectedHistoryReport is null) return null;
        var forward = direction > 0;
        // Months are newest first; only the current month and the neighbouring months that hold reports are read.
        var months = HistoryMonths.Select(item => (item.Year, item.Month)).OrderBy(item => item.Year).ThenBy(item => item.Month).ToList();
        var index = months.IndexOf((current.Date.Year, current.Date.Month));
        if (index < 0) return null;
        for (var i = index; i >= 0 && i < months.Count; i += forward ? 1 : -1)
        {
            var ordered = GetFilteredReports(months[i].Year, months[i].Month)
                .OrderBy(item => item.Date).ThenBy(item => item.CollectorNumber ?? -1)
                .Select(item => new HistoryReportKey(item.Date, item.CollectorNumber)).ToList();
            if (i != index) return ordered.Count == 0 ? null : forward ? ordered[0] : ordered[^1];
            var position = ordered.IndexOf(new HistoryReportKey(current.Date, current.CollectorNumber));
            if (position < 0) return null;
            var next = position + (forward ? 1 : -1);
            if (next >= 0 && next < ordered.Count) return ordered[next];
        }
        return null;
    }

    [RelayCommand]
    private void EditHistoryReport()
    {
        if (SelectedHistoryReport is not { } selected) return;
        editingHistoryDate = selected.Date.Date;
        editingHistoryCollector = selected.Header?.CollectorNumber;
        var report = selected with { MonthlyTotals = null };
        CloseHistory();
        ApplyReport(report);
        IsEditingHistoryReport = true;
        LoadSparesOfEditedReport();
        EditingHistoryNotice = $"Редактируется отчёт из истории за {selected.Date.ToString("dd MMMM yyyy", CultureInfo.GetCultureInfo("ru-RU"))}. После сохранения текущий черновик будет восстановлен.";
    }

    [RelayCommand]
    private void CancelHistoryEdit()
    {
        if (!IsEditingHistoryReport) return;
        RestoreDraftAfterHistoryEdit();
        ShowStatus("Редактирование отчёта из истории отменено.");
    }

    // Saving a history report under another collector renumbers joints in other reports, so it is confirmed first.
    [ObservableProperty] private bool isCollectorChangePromptVisible;
    [ObservableProperty] private string collectorChangePrompt = "";
    private bool isCollectorChangeConfirmed;

    [RelayCommand]
    private async System.Threading.Tasks.Task ConfirmCollectorChangeAsync()
    {
        if (!IsCollectorChangePromptVisible) return;
        isCollectorChangeConfirmed = true;
        try { await SaveHistoryAsync(); }
        finally { isCollectorChangeConfirmed = false; }
    }

    [RelayCommand]
    private void CancelCollectorChange() => IsCollectorChangePromptVisible = false;

    private static string CollectorName(int? collectorNumber) => collectorNumber is { } number ? $"ГК {number}" : "без ГК";

    /// <param name="renumberedCollectors">
    /// Collectors whose joint numbers were just re-chained: a restored draft of one of them gets its shifts
    /// moved to the new continuation, keeping its counts, like after changing the collector in the editor.
    /// </param>
    private void RestoreDraftAfterHistoryEdit(IReadOnlyCollection<int?>? renumberedCollectors = null)
    {
        var storedDraft = draft.Load();
        editingHistoryDate = null;
        editingHistoryCollector = null;
        IsEditingHistoryReport = false;
        IsCollectorChangePromptVisible = false;
        EditingHistoryNotice = "";
        var empty = new ShiftReportData("", "", null, null, null, Array.Empty<ReportComment>());
        var storedDefaults = defaults.Load();
        ApplyReport(new ReportExportData(DateTime.Today, empty, empty)
        {
            Header = storedDefaults?.Header,
            Problems = storedDefaults?.Problems ?? Array.Empty<string>(),
            Equipment = storedDefaults?.Equipment ?? Array.Empty<EquipmentData>()
        });
        if (storedDraft is not null)
        {
            ApplyDraft(storedDraft);
            if (renumberedCollectors?.Contains(Header.CollectorNumber) == true)
            {
                isApplyingReport = true;
                try
                {
                    First.ChangeCollectorStart(reservedNextJointNumber);
                    Second.ChangeCollectorStart(GetNextSecondJoint());
                }
                finally { isApplyingReport = false; }
                SaveDraftIfReady();
            }
        }
        else
        {
            draft.Delete();
            reservedNextJointNumber = history.GetNextJointNumber(CurrentReportDate, Header.CollectorNumber);
            LoadMonthlyOpeningInputs(CurrentReportDate);
            MarkCurrentStateSaved();
        }
    }

    [RelayCommand]
    private void BackToHistoryMonths() => SelectHistoryMonth(null);

    [RelayCommand]
    private void BackToHistoryDays() => SelectHistoryDay(null);

    [RelayCommand]
    private void OpenHistory()
    {
        RefreshHistory();
        IsSettingsViewVisible = false;
        IsSparesViewVisible = false;
        IsHistoryViewVisible = true;
    }

    [RelayCommand]
    private void CloseHistory()
    {
        BackToHistoryMonths();
        IsHistoryViewVisible = false;
    }

    [RelayCommand]
    private void OpenSettings()
    {
        IsHistoryViewVisible = false;
        IsSparesViewVisible = false;
        BeginSettingsEdit();
        IsSettingsViewVisible = true;
    }

    [RelayCommand]
    private void CloseSettings()
    {
        if (DataTransfer.IsConfirmationVisible)
        {
            DataTransfer.CancelImport();
            return;
        }
        DiscardSettingsEdit();
        IsSettingsViewVisible = false;
    }

    [RelayCommand]
    private async System.Threading.Tasks.Task SaveExportDirectoryAsync()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(ExportDirectory))
                throw new InvalidOperationException("Укажите папку для экспорта.");
            var path = Path.IsPathRooted(ExportDirectory)
                ? Path.GetFullPath(ExportDirectory)
                : Path.GetFullPath(Path.Combine(rootDirectory, ExportDirectory));
            Directory.CreateDirectory(path);
            var warning = SaveSettings(path);
            ExportDirectory = path;
            if (warning is not null) ShowStatus(warning, isError: true);
            else await ShowStatusAsync("Настройки сохранены.");
        }
        catch (Exception ex) { ShowStatus($"Не удалось сохранить настройки: {ex.Message}", isError: true); }
    }

    private long statusSequence;

    private void ShowStatus(string message, bool isError = false) =>
        _ = ShowStatusAsync(message, isError);

    private async System.Threading.Tasks.Task ShowStatusAsync(string message, bool isError = false)
    {
        var sequence = System.Threading.Interlocked.Increment(ref statusSequence);
        IsErrorStatus = isError;
        ExportStatus = message;
        ExportStatusOpacity = 1;
        await System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(isError ? 10 : 5));
        if (System.Threading.Interlocked.Read(ref statusSequence) != sequence) return;
        ExportStatusOpacity = 0;
        await System.Threading.Tasks.Task.Delay(TimeSpan.FromMilliseconds(800));
        if (System.Threading.Interlocked.Read(ref statusSequence) != sequence) return;
        ExportStatus = "";
        IsErrorStatus = false;
    }

    /// <summary>Removes the message before its time is up (swiped away on Android).</summary>
    [RelayCommand]
    private void DismissStatus()
    {
        System.Threading.Interlocked.Increment(ref statusSequence);
        ExportStatus = "";
        IsErrorStatus = false;
    }

    [RelayCommand]
    private async System.Threading.Tasks.Task ExportCurrentToExcelAsync()
    {
        try
        {
            var data = PrepareExport();
            var directory = Path.IsPathRooted(ExportDirectory)
                ? Path.GetFullPath(ExportDirectory)
                : Path.GetFullPath(Path.Combine(rootDirectory, ExportDirectory));
            Directory.CreateDirectory(directory);
            var outputPath = Path.Combine(directory, data.FileName("xlsx"));
            if (File.Exists(outputPath))
            {
                pendingExportPath = outputPath;
                pendingExportData = data;
                pendingExportIsPdf = false;
                IsExportReplacePromptVisible = true;
                return;
            }
            ExportToExcel(outputPath, data);
            await ShowStatusAsync("Экспорт выполнен.");
        }
        catch (Exception ex) { ShowStatus($"Не удалось создать отчёт: {ExportErrorMessage(ex)}", isError: true); }
    }

    [RelayCommand]
    private async System.Threading.Tasks.Task ExportCurrentToPdfAsync()
    {
        try
        {
            var data = PrepareExport();
            var directory = Path.IsPathRooted(ExportDirectory)
                ? Path.GetFullPath(ExportDirectory)
                : Path.GetFullPath(Path.Combine(rootDirectory, ExportDirectory));
            Directory.CreateDirectory(directory);
            var outputPath = Path.Combine(directory, data.FileName("pdf"));
            if (File.Exists(outputPath))
            {
                pendingExportPath = outputPath;
                pendingExportData = data;
                pendingExportIsPdf = true;
                IsExportReplacePromptVisible = true;
                return;
            }
            ExportToPdf(outputPath, data);
            await ShowStatusAsync("PDF экспортирован.");
        }
        catch (Exception ex) { ShowStatus($"Не удалось создать PDF: {ExportErrorMessage(ex)}", isError: true); }
    }

    [RelayCommand]
    private async System.Threading.Tasks.Task ConfirmExportReplacementAsync()
    {
        var outputPath = pendingExportPath;
        var data = pendingExportData;
        pendingExportData = null;
        pendingExportPath = null;
        IsExportReplacePromptVisible = false;
        if (string.IsNullOrWhiteSpace(outputPath) || data is null) return;
        try
        {
            if (pendingExportIsPdf)
            {
                ExportToPdf(outputPath, data);
                await ShowStatusAsync("PDF экспортирован.");
            }
            else
            {
                ExportToExcel(outputPath, data);
                await ShowStatusAsync("Экспорт выполнен.");
            }
        }
        catch (Exception ex) { ShowStatus($"Не удалось создать отчёт: {ExportErrorMessage(ex)}", isError: true); }
    }

    private static string ExportErrorMessage(Exception exception)
    {
        if (exception is UnauthorizedAccessException ||
            exception is IOException ioException && (ioException.HResult & 0xFFFF) is 32 or 33)
            return "Нет доступа к файлу отчёта. Закройте его в Excel или другой программе и повторите экспорт.";
        return exception.Message;
    }

    [RelayCommand]
    private void CancelExportReplacement()
    {
        pendingExportPath = null;
        pendingExportData = null;
        pendingExportIsPdf = false;
        IsExportReplacePromptVisible = false;
    }

    [RelayCommand]
    private void NewReport()
    {
        if (HasUnsavedChanges())
        {
            IsNewReportConfirmPromptVisible = true;
            return;
        }
        CreateNewReport();
    }

    [RelayCommand]
    private void ConfirmNewReport()
    {
        IsNewReportConfirmPromptVisible = false;
        CreateNewReport();
    }

    [RelayCommand]
    private void CancelNewReport() => IsNewReportConfirmPromptVisible = false;

    private void CreateNewReport()
    {
        try
        {
            var storedDefaults = defaults.Load();
            ClearReportForm(storedDefaults?.Header, storedDefaults?.Problems ?? Array.Empty<string>(),
                storedDefaults?.Equipment ?? Array.Empty<EquipmentData>());
            ShowStatus("Новый отчёт. Выберите дату перед сохранением.");
        }
        catch (Exception ex) { ShowStatus(ex.Message, isError: true); }
    }

    /// <summary>Empties both shifts, sets today and forgets the draft; joint numbers continue from the history.</summary>
    private void ClearReportForm(ReportHeaderData? header, IReadOnlyList<string> problems, IReadOnlyList<EquipmentData> equipment)
    {
        var empty = new ShiftReportData("", "", null, null, null, Array.Empty<ReportComment>());
        ApplyReport(new ReportExportData(DateTime.Today, empty, empty)
        {
            Header = header, Problems = problems, Equipment = equipment
        });
        draft.Delete();
    }

    private bool HasUnsavedChanges() =>
        ShiftSnapshot() != savedShiftSnapshot || ReportDataSnapshot() != savedReportDataSnapshot ||
        First.NewCommentText.Trim().Length > 0 || Second.NewCommentText.Trim().Length > 0 || Problems.HasDraft || Equipment.HasDraft ||
        First.Spares.HasDraft || Second.Spares.HasDraft;

    private void ApplyReport(ReportExportData report)
    {
        isApplyingReport = true;
        try
        {
            Header.Load(report.Header);
            ReportDate = new DateTimeOffset(report.Date.Date);
            reservedNextJointNumber = history.GetNextJointNumber(report.Date, Header.CollectorNumber);
            LoadMonthlyOpeningInputs(report.Date);
            First.LoadReport(report.FirstShift);
            Second.LoadReport(report.SecondShift);
            Problems.Load(report.Problems);
            Equipment.Load(report.Equipment);
            MarkCurrentStateSaved();
        }
        finally { isApplyingReport = false; }
    }

    private void LoadMonthlyOpeningInputs(DateTime date)
    {
        var opening = history.LoadMonthlyOpeningData(date, Header.CollectorNumber);
        MonthlyOpeningLastJoint = opening?.LastJoint?.ToString(CultureInfo.InvariantCulture) ?? "";
        MonthlyOpeningFirstWelded = opening?.FirstWelded?.ToString(CultureInfo.InvariantCulture) ?? "";
        MonthlyOpeningSecondWelded = opening?.SecondWelded?.ToString(CultureInfo.InvariantCulture) ?? "";
        MonthlyOpeningFirstRepairs = opening?.FirstRepairs?.ToString(CultureInfo.InvariantCulture) ?? "";
        MonthlyOpeningSecondRepairs = opening?.SecondRepairs?.ToString(CultureInfo.InvariantCulture) ?? "";
    }

    [RelayCommand]
    private void SaveMonthlyOpening()
    {
        try
        {
            var opening = new MonthlyOpeningData(
                ParseOpeningValue(MonthlyOpeningLastJoint, "последний номер стыка", positive: true),
                ParseOpeningValue(MonthlyOpeningFirstWelded, "сварено стыков первой сменой", positive: false),
                ParseOpeningValue(MonthlyOpeningFirstRepairs, "ремонтов первой смены", positive: false),
                ParseOpeningValue(MonthlyOpeningSecondWelded, "сварено стыков второй сменой", positive: false),
                ParseOpeningValue(MonthlyOpeningSecondRepairs, "ремонтов второй смены", positive: false));
            var existing = history.LoadMonthlyOpeningData(CurrentReportDate, Header.CollectorNumber);
            if (existing == opening)
            {
                ShowStatus(opening is null
                    ? "Начальные данные не заполнены; сохранять нечего."
                    : "Эти начальные данные уже сохранены; повторная запись не требуется.");
                return;
            }
            history.SaveMonthlyOpeningData(CurrentReportDate, opening, Header.CollectorNumber);
            reservedNextJointNumber = history.GetNextJointNumber(CurrentReportDate, Header.CollectorNumber);
            if (First.StartTime is not null) First.SetAutomaticFirst(reservedNextJointNumber);
            if (Second.StartTime is not null) Second.SetAutomaticFirst(GetNextSecondJoint());
            UpdateCountSeeds();
            ShowStatus(Header.CollectorNumber is { } number
                ? $"Начальные данные месяца для ГК {number} сохранены."
                : "Начальные данные месяца для отчётов без ГК сохранены.");
        }
        catch (Exception ex) { ShowStatus($"Не удалось сохранить начальные данные: {ex.Message}", isError: true); }
    }

    private static int? ParseOpeningValue(string value, string label, bool positive)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (!int.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ||
            (positive ? number <= 0 : number < 0))
            throw new InvalidOperationException($"Введите {(positive ? "положительное" : "неотрицательное")} целое число: {label}.");
        return number;
    }

    private void ApplyDefaults(ReportDefaultsData storedDefaults)
    {
        calculateByCount = storedDefaults.CalculateByCount;
        pendingCalculateByCount = calculateByCount;
        AutoExportExcel = storedDefaults.AutoExportExcel;
        AutoExportPdf = storedDefaults.AutoExportPdf;
        PendingAutoExportExcel = AutoExportExcel;
        PendingAutoExportPdf = AutoExportPdf;
        Theme = storedDefaults.Theme;
        PendingTheme = Theme;
        SparesAccounting = storedDefaults.SparesAccounting;
        PendingSparesAccounting = SparesAccounting;
        SparesFromStock = storedDefaults.SparesFromStock || storedDefaults.SparesAccounting;
        pendingSparesFromStock = SparesFromStock;
        NotifyPendingSparesSource();
        ApplyCalculationMode();
        Header.Load(storedDefaults.Header);
        Problems.Load(storedDefaults.Problems);
        Equipment.Load(storedDefaults.Equipment);
        if (!string.IsNullOrWhiteSpace(storedDefaults.ExportPath))
            ExportDirectory = resolveExportLocation(storedDefaults.ExportPath);
    }

    private DataTransferViewModel? dataTransfer;
    public DataTransferViewModel DataTransfer => dataTransfer ??= new(
        new DataTransferService(history, defaults, spareStore), () =>
        {
            // The import may have replaced the stored header, problems and equipment while the screen still
            // shows the old ones until the restart it asks for: saving them now would undo the import.
            isReportDataSaveBlockedByImport = true;
            RefreshHistory();
        });
    private bool isReportDataSaveBlockedByImport;

    private void RefreshHistory()
    {
        CancelHistoryDeletion();
        // Saved, edited or deleted reports change the months and usage of «Отчёт за месяц».
        Spares?.Month?.Refresh();
        var entries = history.GetDates().Select(date => new HistoryReportItem(date)).ToArray();
        History.Clear();
        foreach (var entry in entries) History.Add(entry);
        SelectedHistory = History.FirstOrDefault(item => item.Date == ReportDate?.Date);
        SelectedHistoryMonth = null;
        SelectedHistoryDay = null;
        SelectedHistoryReport = null;
        HistoryDays.Clear();
        HistoryMonths.Clear();
        var reports = history.GetAllReports();
        LoadHistoryFilterOptions(reports);
        LoadHistoryMonths(reports);
        NotifyHistorySelection();
    }

    public ReportExportData PrepareExport()
    {
        if (IsHistoryViewVisible)
        {
            var selected = SelectedHistoryReport
                ?? throw new InvalidOperationException("Откройте отчёт дня в истории для экспорта.");
            var exportReport = ApplySavedSignatures(selected);
            return exportReport with { MonthlyTotals = history.GetMonthlyTotals(selected) };
        }
        ValidateReport();
        var data = CurrentReport();
        return data with { MonthlyTotals = history.GetMonthlyTotals(data) };
    }

    private ReportExportData ApplySavedSignatures(ReportExportData report)
    {
        var header = report.Header;
        var savedHeader = defaults.Load()?.Header;
        if (header is null || savedHeader is null) return report;

        var firstSignature = header.FirstShiftSignature;
        if (string.IsNullOrWhiteSpace(firstSignature) && !string.IsNullOrWhiteSpace(header.FirstShiftTechnician1) &&
            string.Equals(header.FirstShiftTechnician1.Trim(), savedHeader.FirstShiftTechnician1.Trim(), StringComparison.OrdinalIgnoreCase))
            firstSignature = savedHeader.FirstShiftSignature;

        var secondSignature = header.SecondShiftSignature;
        if (string.IsNullOrWhiteSpace(secondSignature) && !string.IsNullOrWhiteSpace(header.SecondShiftTechnician1) &&
            string.Equals(header.SecondShiftTechnician1.Trim(), savedHeader.SecondShiftTechnician1.Trim(), StringComparison.OrdinalIgnoreCase))
            secondSignature = savedHeader.SecondShiftSignature;

        return report with { Header = header with { FirstShiftSignature = firstSignature, SecondShiftSignature = secondSignature } };
    }

    public void ExportToExcel(string outputPath) => ExportToExcel(outputPath, PrepareExport());
    public void ExportToPdf(string outputPath) => ExportToPdf(outputPath, PrepareExport());

    public void ExportToExcel(string outputPath, ReportExportData data) =>
        exporter.Export(findExcelTemplate(), outputPath, data);

    public void ExportToPdf(string outputPath, ReportExportData data) =>
        pdfExporter.Export(findExcelTemplate(), outputPath, data, pdfFontDirectory);

    private static ShiftReportData ToReportData(ShiftViewModel shift) =>
        new(shift.FirstJoint, shift.LastJoint, shift.StartTime, shift.StopTime, shift.RepairCount, shift.Comments.ToArray());
}

public sealed record HistoryReportItem(DateTime Date)
{
    public string Label => Date.ToString("dd MMMM yyyy", CultureInfo.GetCultureInfo("ru-RU"));
}

public sealed record HistoryMonthItem(int Year, int Month, int ReportCount)
{
    public string Label => $"{CultureInfo.GetCultureInfo("ru-RU").DateTimeFormat.GetMonthName(Month)} {Year}";
    public string Details => $"{ReportCount} {ReportWord(ReportCount)}";

    // Russian plural forms: 1, 21, 31 → «отчёт»; 2–4, 22–24 → «отчёта»; 0, 5–20, 25–30 → «отчётов».
    internal static string ReportWord(int count)
    {
        var lastTwo = Math.Abs(count) % 100;
        if (lastTwo is >= 11 and <= 14) return "отчётов";
        return (lastTwo % 10) switch
        {
            1 => "отчёт",
            >= 2 and <= 4 => "отчёта",
            _ => "отчётов"
        };
    }
}

public sealed record HistoryDayItem(DateTime Date, int? CollectorNumber = null, string IdleDisplay = "")
{
    /// <summary>Marked in the day list while several reports are chosen (Android: hold a report).</summary>
    public bool IsSelected { get; init; }
    public bool HasIdle => IdleDisplay.Length > 0;
    public string Label => Date.ToString("dd MMMM yyyy, dddd", CultureInfo.GetCultureInfo("ru-RU")) +
        (CollectorNumber is { } number ? $" · ГК {number}" : "");
}
