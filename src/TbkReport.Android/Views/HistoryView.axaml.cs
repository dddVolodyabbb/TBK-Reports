using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using TbkReport.ViewModels;
using MainViewModel = TbkReport.Mobile.ViewModels.MainViewModel;

namespace TbkReport.Mobile.Views;

public partial class HistoryView : UserControl
{
    private ReportViewModel? report;

    public HistoryView()
    {
        InitializeComponent();
        // A new touch starts clean, even if the lift after a hold never reached its button.
        HistoryDayList.AddHandler(PointerPressedEvent, (_, _) => heldDay = false, RoutingStrategies.Tunnel, handledEventsToo: true);
        DataContextChanged += (_, _) =>
        {
            if (report is not null) report.PropertyChanged -= ReportPropertyChanged;
            report = (DataContext as MainViewModel)?.Report;
            if (report is not null) report.PropertyChanged += ReportPropertyChanged;
        };
    }

    // Another report (opened from the day list or by a swipe) starts from its top.
    private void ReportPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ReportViewModel.SelectedHistoryReport) && report?.SelectedHistoryReport is not null)
            HistoryScrollViewer.Offset = new Vector(HistoryScrollViewer.Offset.X, 0);
    }

    private void HistoryMonthClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm && sender is Button { Tag: HistoryMonthItem month })
            vm.Report.SelectHistoryMonthCommand.Execute(month);
    }

    // While reports are chosen a tap chooses or unchooses a report instead of opening it.
    private void HistoryDayClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm || sender is not Button { Tag: HistoryDayItem day }) return;
        // The finger that held a report is lifted: that is not a tap.
        if (heldDay)
        {
            heldDay = false;
            return;
        }
        if (vm.Report.IsHistorySelectionMode) vm.Report.ToggleHistoryDaySelection(day);
        else vm.Report.SelectHistoryDayCommand.Execute(day);
    }

    // Holding a report chooses it and shows the menu with «Редактировать» / «Удалить».
    private void HistoryDayHolding(object? sender, HoldingRoutedEventArgs e)
    {
        if (e.HoldingState != HoldingState.Started) return;
        if (DataContext is not MainViewModel vm || sender is not Button { Tag: HistoryDayItem day }) return;
        heldDay = true;
        e.Handled = true;
        if (!day.IsSelected) vm.Report.ToggleHistoryDaySelection(day);
    }

    private void EditSelectedHistoryClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm && vm.Report.OpenSelectedHistoryReport())
            vm.EditHistoryReportCommand.Execute(null);
    }

    private bool heldDay;
}
