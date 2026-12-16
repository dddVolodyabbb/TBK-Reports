using System;
using System.IO;
using System.Text.Json;

namespace TbkReport.Services;

/// <summary>
/// Update settings of this device. They live in their own file (update.json), so data transfer never copies them.
/// Automatic update is on for a fresh installation.
/// </summary>
public sealed record UpdateSettingsData(int Version = 1, bool AutoUpdate = true);

public sealed class UpdateSettingsStore(string filePath)
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    public string FilePath { get; } = Path.GetFullPath(filePath);

    /// <summary>The saved settings; a missing or unreadable file gives the defaults.</summary>
    public UpdateSettingsData Load()
    {
        try
        {
            return File.Exists(FilePath)
                ? JsonSerializer.Deserialize<UpdateSettingsData>(File.ReadAllText(FilePath)) ?? new UpdateSettingsData()
                : new UpdateSettingsData();
        }
        catch (JsonException) { return new UpdateSettingsData(); }
        catch (IOException) { return new UpdateSettingsData(); }
    }

    public void Save(UpdateSettingsData data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(data with { Version = 1 }, Options));
            File.Move(temporary, FilePath, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}

/// <summary>Starts installing a downloaded update file: the Windows installer or the Android package installer.</summary>
public interface IUpdateInstaller
{
    /// <summary>End of the release file name for this platform: «-Setup.exe» or «-Android.apk».</summary>
    string AssetSuffix { get; }

    /// <summary>
    /// Starts the installation. Returns null when it started, or a message for the user when it did not
    /// (for example, the user refused the administrator permission).
    /// </summary>
    string? Install(string filePath);
}
