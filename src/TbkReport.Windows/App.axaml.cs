using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using System;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using TbkReport.ViewModels;
using TbkReport.Views;

namespace TbkReport;

public partial class App : Application
{
    public override void Initialize()
    {
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("ru-RU");
        System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("ru-RU");
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var viewModel = new MainViewModel();
            ApplyTheme(viewModel.Theme);
            viewModel.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(MainViewModel.Theme)) ApplyTheme(viewModel.Theme);
            };
            desktop.MainWindow = new MainWindow
            {
                DataContext = viewModel,
            };
            // With automatic update on, the check and the download start once the window is on screen.
            desktop.MainWindow.Opened += (_, _) =>
            {
                if (viewModel.Update is { } update) _ = update.StartAsync();
            };
        }

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime lifetime)
        {
            var activationTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            activationTimer.Tick += (_, _) =>
            {
                if (Program.Instance?.TakeActivationRequest() != true) return;
                var window = lifetime.MainWindow;
                if (window is null) return;
                if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
                window.Show();
                window.Activate();
            };
            lifetime.Exit += (_, _) => activationTimer.Stop();
            activationTimer.Start();
        }
        base.OnFrameworkInitializationCompleted();
    }

    // «Как в системе» is Avalonia's Default variant, which follows the Windows light/dark setting.
    private void ApplyTheme(TbkReport.Services.AppTheme theme) => RequestedThemeVariant = theme switch
    {
        TbkReport.Services.AppTheme.Light => Avalonia.Styling.ThemeVariant.Light,
        TbkReport.Services.AppTheme.Dark => Avalonia.Styling.ThemeVariant.Dark,
        _ => Avalonia.Styling.ThemeVariant.Default
    };
}
