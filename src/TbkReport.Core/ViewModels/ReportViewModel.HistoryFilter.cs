using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TbkReport.Services;

namespace TbkReport.ViewModels;

// History filters on the month list: pipe diameter, collector (ГК) and technician. They narrow the month list (counts
// of the matching reports only), the day list of an opened month and the next/previous report swipe.
public partial class ReportViewModel
{
    /// <summary>The first option of each filter: no filtering.</summary>
    public const string HistoryFilterAll = "Все";
    /// <summary>The collector option for reports saved without a collector.</summary>
    public const string HistoryFilterNoCollector = "Без ГК";

    public ObservableCollection<string> HistoryDiameterOptions { get; } = new() { HistoryFilterAll };
    public ObservableCollection<string> HistoryCollectorOptions { get; } = new() { HistoryFilterAll };
    public ObservableCollection<string> HistoryTechnicianOptions { get; } = new() { HistoryFilterAll };
    [ObservableProperty] private string? historyDiameterFilter = HistoryFilterAll;
    [ObservableProperty] private string? historyCollectorFilter = HistoryFilterAll;
    [ObservableProperty] private string? historyTechnicianFilter = HistoryFilterAll;
    /// <summary>History has reports, but none matches the chosen filters.</summary>
    [ObservableProperty] private bool isHistoryFilterEmpty;
    private bool isRebuildingHistoryFilters;

    public bool IsHistoryFilterActive =>
        !IsAll(HistoryDiameterFilter) || !IsAll(HistoryCollectorFilter) || !IsAll(HistoryTechnicianFilter);

    /// <summary>The chosen filters in one line, e.g. «Фильтр: труба 426 · ГК 1 · техник Иванов И.И.».</summary>
    public string HistoryFilterText => !IsHistoryFilterActive ? "" : "Фильтр: " + string.Join(" · ", new[]
    {
        IsAll(HistoryDiameterFilter) ? "" : $"труба {HistoryDiameterFilter}",
        IsAll(HistoryCollectorFilter) ? "" : HistoryCollectorFilter!,
        IsAll(HistoryTechnicianFilter) ? "" : $"техник {HistoryTechnicianFilter}"
    }.Where(part => part.Length > 0));

    partial void OnHistoryDiameterFilterChanged(string? value) => OnHistoryFilterChanged();
    partial void OnHistoryCollectorFilterChanged(string? value) => OnHistoryFilterChanged();
    partial void OnHistoryTechnicianFilterChanged(string? value) => OnHistoryFilterChanged();

    private static bool IsAll(string? filter) => string.IsNullOrEmpty(filter) || filter == HistoryFilterAll;

    /// <summary>The diameter of a pipe as written in the header: its first number («426х12» → «426»), empty without one.</summary>
    public static string PipeDiameter(string? pipe) =>
        pipe is null ? "" : Regex.Match(pipe, @"\d+") is { Success: true } match ? match.Value : "";

    private static string CollectorOption(int? collector) =>
        collector is { } number ? $"ГК {number}" : HistoryFilterNoCollector;

    private bool MatchesHistoryFilter(HistoryReportEntry entry) =>
        (IsAll(HistoryDiameterFilter) || PipeDiameter(entry.Pipe) == HistoryDiameterFilter) &&
        (IsAll(HistoryCollectorFilter) || CollectorOption(entry.CollectorNumber) == HistoryCollectorFilter) &&
        (IsAll(HistoryTechnicianFilter) || (entry.Technicians ?? Array.Empty<string>())
            .Any(name => string.Equals(name, HistoryTechnicianFilter, StringComparison.CurrentCultureIgnoreCase)));

    /// <summary>Reports of one month that match the filters, newest first.</summary>
    private IEnumerable<HistoryReportEntry> GetFilteredReports(int year, int month) =>
        history.GetReports(year, month).Where(MatchesHistoryFilter);

    [RelayCommand]
    private void ResetHistoryFilters()
    {
        isRebuildingHistoryFilters = true;
        HistoryDiameterFilter = HistoryFilterAll;
        HistoryCollectorFilter = HistoryFilterAll;
        HistoryTechnicianFilter = HistoryFilterAll;
        isRebuildingHistoryFilters = false;
        OnHistoryFilterChanged();
    }

    private void OnHistoryFilterChanged()
    {
        // Rebuilding the option lists makes the drop-downs report an empty choice; it is not a new filter.
        if (isRebuildingHistoryFilters) return;
        OnPropertyChanged(nameof(IsHistoryFilterActive));
        OnPropertyChanged(nameof(HistoryFilterText));
        var month = SelectedHistoryMonth;
        LoadHistoryMonths(history.GetAllReports());
        if (month is not null)
            SelectHistoryMonth(HistoryMonths.FirstOrDefault(item => item.Year == month.Year && item.Month == month.Month));
    }

    /// <summary>Fills the filter options from every stored report; a chosen value that no longer exists becomes «Все».</summary>
    private void LoadHistoryFilterOptions(IReadOnlyList<HistoryReportEntry> reports)
    {
        var diameter = HistoryDiameterFilter;
        var collector = HistoryCollectorFilter;
        var technician = HistoryTechnicianFilter;
        isRebuildingHistoryFilters = true;
        try
        {
            Fill(HistoryDiameterOptions, reports.Select(entry => PipeDiameter(entry.Pipe)).Where(value => value.Length > 0)
                .Distinct().OrderBy(value => long.TryParse(value, out var number) ? number : long.MaxValue).ThenBy(value => value));
            Fill(HistoryCollectorOptions, reports.Select(entry => entry.CollectorNumber).Distinct()
                .OrderBy(number => number ?? int.MinValue).Select(CollectorOption));
            Fill(HistoryTechnicianOptions, reports.SelectMany(entry => entry.Technicians ?? Array.Empty<string>())
                .GroupBy(name => name, StringComparer.CurrentCultureIgnoreCase).Select(group => group.First())
                .OrderBy(name => name, StringComparer.Create(CultureInfo.GetCultureInfo("ru-RU"), ignoreCase: true)));
            HistoryDiameterFilter = Keep(HistoryDiameterOptions, diameter);
            HistoryCollectorFilter = Keep(HistoryCollectorOptions, collector);
            HistoryTechnicianFilter = Keep(HistoryTechnicianOptions, technician);
        }
        finally { isRebuildingHistoryFilters = false; }
        OnPropertyChanged(nameof(IsHistoryFilterActive));
        OnPropertyChanged(nameof(HistoryFilterText));

        static void Fill(ObservableCollection<string> options, IEnumerable<string> values)
        {
            options.Clear();
            options.Add(HistoryFilterAll);
            foreach (var value in values) options.Add(value);
        }

        static string Keep(ObservableCollection<string> options, string? value) =>
            value is not null && options.Contains(value) ? value : HistoryFilterAll;
    }

    /// <summary>Months that hold matching reports, newest first, with the count of matching reports.</summary>
    private void LoadHistoryMonths(IReadOnlyList<HistoryReportEntry> reports)
    {
        HistoryMonths.Clear();
        foreach (var month in reports.Where(MatchesHistoryFilter)
                     .GroupBy(entry => (entry.Date.Year, entry.Date.Month))
                     .OrderByDescending(group => group.Key.Year).ThenByDescending(group => group.Key.Month))
            HistoryMonths.Add(new HistoryMonthItem(month.Key.Year, month.Key.Month, month.Count()));
        IsHistoryEmpty = reports.Count == 0;
        IsHistoryFilterEmpty = reports.Count > 0 && HistoryMonths.Count == 0;
    }
}
