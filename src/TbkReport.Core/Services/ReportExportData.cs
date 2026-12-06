using System;
using System.Collections.Generic;
using System.Linq;
using TbkReport.Models;

namespace TbkReport.Services;

public sealed record ShiftReportData(
    string FirstJoint,
    string LastJoint,
    TimeSpan? StartTime,
    TimeSpan? StopTime,
    int? Repairs,
    IReadOnlyList<ReportComment> Comments)
{
    public string FirstJointDisplay => FirstJoint.Length > 0 ? FirstJoint : "—";
    public string LastJointDisplay => LastJoint.Length > 0 ? LastJoint : "—";
    public string StartTimeDisplay => StartTime?.ToString(@"hh\:mm") ?? "—";
    public string StopTimeDisplay => StopTime?.ToString(@"hh\:mm") ?? "—";
    public string WeldedDisplay => int.TryParse(FirstJoint, out var first) && int.TryParse(LastJoint, out var last) && first > 0 && last >= first
        ? (last - first + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) : "—";
    public string RepairsDisplay => Repairs?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "—";

    /// <summary>The shift worked: it has a start time (saving then requires its joints, stop time and repairs).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsWorked => StartTime is not null;
    /// <summary>Downtime: no start time, only comments explaining why there was no welding.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsIdle => StartTime is null && Comments is { Count: > 0 };
}

public sealed record ReportExportData(
    DateTime Date,
    ShiftReportData FirstShift,
    ShiftReportData SecondShift)
{
    public MonthlyReportTotals? MonthlyTotals { get; init; }
    public ShiftTotals DailyTotals => new(
        Add(WeldedCount(FirstShift), WeldedCount(SecondShift)),
        Add(FirstShift.Repairs, SecondShift.Repairs));
    public ReportHeaderData? Header { get; init; }
    /// <summary>
    /// History badge for downtime. A shift is worked, idle (only comments) or absent (empty).
    /// No worked shift and at least one idle → the whole report is downtime («Простой»);
    /// one worked and the other idle → only the idle shift is named; otherwise empty (no badge).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string IdleDisplay =>
        (FirstShift.IsWorked, SecondShift.IsWorked) switch
        {
            (false, false) when FirstShift.IsIdle || SecondShift.IsIdle => "Простой",
            (false, true) when FirstShift.IsIdle => "Простой 1-й смены",
            (true, false) when SecondShift.IsIdle => "Простой 2-й смены",
            _ => ""
        };
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasIdle => IdleDisplay.Length > 0;
    public string CollectorDisplay => Header?.CollectorNumber is { } number ? $"№ Газового коллектора: ГК {number}" : "";

    /// <summary>Export file name; the collector is part of it because one date may have a report per collector.</summary>
    public string FileName(string extension) =>
        $"Отчёт-{Date:dd-MM-yyyy}{(Header?.CollectorNumber is { } number ? $"-ГК{number}" : "")}.{extension}";
    public IReadOnlyList<string> Problems { get; init; } = Array.Empty<string>();
    public IReadOnlyList<EquipmentData> Equipment { get; init; } = Array.Empty<EquipmentData>();

    private static int? WeldedCount(ShiftReportData shift) =>
        int.TryParse(shift.FirstJoint, out var first) && int.TryParse(shift.LastJoint, out var last) && first > 0 && last >= first
            ? last - first + 1 : null;

    private static int? Add(int? first, int? second) => first is null && second is null
        ? null : checked((first ?? 0) + (second ?? 0));
}

/// <summary>
/// Equipment of a report. <see cref="Numbers"/> (serial numbers, e.g. «10033, 10032») and <see cref="Manufacturer"/>
/// (chosen from the spare parts catalogue's manufacturers) are optional: older files have neither. The monthly spare
/// parts report puts a part on the equipment of the same manufacturer («куда установили»).
/// </summary>
public sealed record EquipmentData(string Name, int InWork, int InReserve, string Numbers = "", string Manufacturer = "")
{
    /// <summary>«Name №numbers», as in the monthly spare parts report.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string Label => string.IsNullOrWhiteSpace(Numbers) ? Name : $"{Name} №{Numbers.Trim()}";
    /// <summary>Second line in the equipment list: numbers and manufacturer, empty when neither is set.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string Details => string.Join(" · ", new[]
    {
        string.IsNullOrWhiteSpace(Numbers) ? "" : $"№{Numbers.Trim()}",
        string.IsNullOrWhiteSpace(Manufacturer) ? "" : Manufacturer.Trim()
    }.Where(part => part.Length > 0));
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasDetails => Details.Length > 0;
}

public sealed record ReportHeaderData(
    string Customer,
    string Project,
    string Site,
    string Complex,
    string Pipe,
    string FirstShiftTechnician1,
    string FirstShiftTechnician2,
    string SecondShiftTechnician1,
    string SecondShiftTechnician2,
    int? CollectorNumber = null,
    string? FirstShiftSignature = null,
    string? SecondShiftSignature = null);

public sealed record ShiftTotals(int? Welded, int? Repairs)
{
    public string WeldedDisplay => Welded?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "—";
    public string RepairsDisplay => Repairs?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "—";
    public string RepairPercentDisplay => Welded is > 0 && Repairs is { } repairs
        ? (repairs / (double)Welded.Value).ToString("P2", System.Globalization.CultureInfo.InvariantCulture)
        : "0.00%";
}
// Month-to-date totals of each shift on its own (the first shift column counts first shifts only) and of both.
public sealed record MonthlyReportTotals(ShiftTotals First, ShiftTotals Second, ShiftTotals Total);
/// <summary>
/// Opening data of a collector taken over in mid-month: its last joint number and what each shift had already
/// welded and repaired this month. Files written before the split hold one welded/repairs pair under the
/// first shift's names, so those counts read as the first shift's and the month total stays the same.
/// </summary>
public sealed record MonthlyOpeningData(
    int? LastJoint,
    [property: System.Text.Json.Serialization.JsonPropertyName("Welded")] int? FirstWelded,
    [property: System.Text.Json.Serialization.JsonPropertyName("Repairs")] int? FirstRepairs,
    int? SecondWelded = null,
    int? SecondRepairs = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public ShiftTotals First => new(FirstWelded, FirstRepairs);
    [System.Text.Json.Serialization.JsonIgnore]
    public ShiftTotals Second => new(SecondWelded, SecondRepairs);
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsEmpty => LastJoint is null && FirstWelded is null && FirstRepairs is null &&
        SecondWelded is null && SecondRepairs is null;
    /// <summary>The last joint is positive and the counts are not negative; empty fields pass.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsValid => LastJoint is not <= 0 && FirstWelded is not < 0 && FirstRepairs is not < 0 &&
        SecondWelded is not < 0 && SecondRepairs is not < 0;
}
public sealed record MonthlyOpeningEntry(int? CollectorNumber, MonthlyOpeningData Data);
public sealed record HistoryMonthData(int Year, int Month, int ReportCount);
