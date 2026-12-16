using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using TbkReport.Services;

namespace TbkReport;

/// <summary>
/// Runs the downloaded «TBK-Report-v…-Setup.exe» without questions and closes the application, so the installer can
/// replace its files. Windows asks for administrator permission first; the installer starts the application again
/// when it has finished (/RESTARTAPP, see installer/TbkReport.iss).
/// </summary>
public sealed class WindowsUpdateInstaller : IUpdateInstaller
{
    public string AssetSuffix => "-Setup.exe";

    public string? Install(string filePath)
    {
        try
        {
            Process.Start(new ProcessStartInfo(filePath, "/SILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /RESTARTAPP")
            {
                UseShellExecute = true
            });
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223)
        {
            return "Обновление отменено: Windows не получила разрешения на установку.";
        }
        // The draft and the report data are saved by the normal closing of the main window.
        Dispatcher.UIThread.Post(() =>
        {
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
                desktop.MainWindow?.Close();
        });
        return null;
    }
}
