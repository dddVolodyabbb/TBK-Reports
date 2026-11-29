using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TbkReport.Services;

/// <summary>Colour theme of the application. System follows the Windows or Android setting.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AppTheme>))]
public enum AppTheme
{
    System,
    Light,
    Dark
}

public sealed record ReportDefaultsData(
    int Version,
    ReportHeaderData? Header,
    EquipmentData[] Equipment,
    string[] Problems,
    string? ExportPath = null,
    bool CalculateByCount = true,
    bool AutoExportExcel = false,
    bool AutoExportPdf = false,
    AppTheme Theme = AppTheme.System,
    // «Учёт ЗИП»: off until a technician fills «В наличии» and switches it on.
    bool SparesAccounting = false,
    // Where the shift offers parts: false = the catalogue («Комплектующие»), true = «В наличии». With «Учёт ЗИП» on the
    // parts always come from «В наличии», whatever is stored here.
    bool SparesFromStock = false);

// Persistent defaults shared by new reports and stored separately from dated history.
public sealed class ReportDefaultsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    public string FilePath { get; }

    public ReportDefaultsStore(IAppStoragePaths paths) : this(paths.SettingsFile) { }

    public ReportDefaultsStore(string filePath) => FilePath =
        Path.GetFullPath(filePath ?? throw new ArgumentNullException(nameof(filePath)));

    public ReportDefaultsData? Load()
    {
        if (!File.Exists(FilePath)) return null;
        try
        {
            using var stream = File.OpenRead(FilePath);
            var data = JsonSerializer.Deserialize<ReportDefaultsData>(stream);
            if (data is null || data.Version != 1 || data.Equipment is null || data.Problems is null ||
                data.Equipment.Any(item => item is null || string.IsNullOrWhiteSpace(item.Name) || item.InWork < 0 || item.InReserve < 0) ||
                data.Problems.Any(problem => problem is null))
                throw new InvalidDataException("Файл постоянных данных отчёта имеет неверный формат.");
            // An out-of-range numeric theme value falls back to the system theme.
            return Enum.IsDefined(data.Theme) ? data : data with { Theme = AppTheme.System };
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Не удалось прочитать файл постоянных данных отчёта.", ex);
        }
    }

    public void Save(ReportHeaderData? header, IReadOnlyList<EquipmentData> equipment, IReadOnlyList<string> problems, string? exportPath = null)
    {
        if (equipment.Any(item => string.IsNullOrWhiteSpace(item.Name) || item.InWork < 0 || item.InReserve < 0))
            throw new InvalidDataException("Проверьте названия и количество оборудования.");
        var current = Load();
        var data = new ReportDefaultsData(1, header, equipment.ToArray(), problems.ToArray(), exportPath,
            current?.CalculateByCount ?? true, current?.AutoExportExcel ?? false, current?.AutoExportPdf ?? false,
            current?.Theme ?? AppTheme.System, current?.SparesAccounting ?? false, current?.SparesFromStock ?? false);
        Write(data);
    }

    public void SaveExportPath(string exportPath)
    {
        var current = Load() ?? new ReportDefaultsData(1, null, Array.Empty<EquipmentData>(), Array.Empty<string>(), CalculateByCount: true);
        Write(current with { ExportPath = exportPath });
    }

    public void SaveSettings(string exportPath, bool calculateByCount, bool autoExportExcel = false, bool autoExportPdf = false,
        AppTheme? theme = null, bool? sparesAccounting = null, bool? sparesFromStock = null)
    {
        var current = Load() ?? new ReportDefaultsData(1, null, Array.Empty<EquipmentData>(), Array.Empty<string>(), CalculateByCount: true);
        Write(current with
        {
            ExportPath = exportPath,
            CalculateByCount = calculateByCount,
            AutoExportExcel = autoExportExcel,
            AutoExportPdf = autoExportPdf,
            // Callers that do not manage the theme or the spare parts accounting keep the stored values.
            Theme = theme ?? current.Theme,
            SparesAccounting = sparesAccounting ?? current.SparesAccounting,
            SparesFromStock = sparesFromStock ?? current.SparesFromStock
        });
    }

    public void SaveCalculationMode(bool calculateByCount)
    {
        var current = Load() ?? new ReportDefaultsData(1, null, Array.Empty<EquipmentData>(), Array.Empty<string>(), CalculateByCount: true);
        Write(current with { CalculateByCount = calculateByCount });
    }

    public void SaveData(ReportDefaultsData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Equipment is null || data.Problems is null ||
            data.Equipment.Any(item => item is null || string.IsNullOrWhiteSpace(item.Name) || item.InWork < 0 || item.InReserve < 0) ||
            data.Problems.Any(problem => problem is null))
            throw new InvalidDataException("Некорректные постоянные данные отчёта.");
        Write(data with { Version = 1 });
    }

    private void Write(ReportDefaultsData data)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(FilePath))!;
        Directory.CreateDirectory(directory);
        var temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, data, JsonOptions);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, FilePath, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
