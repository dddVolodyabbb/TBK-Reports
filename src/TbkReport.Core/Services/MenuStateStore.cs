using System;
using System.IO;
using System.Text.Json;

namespace TbkReport.Services;

/// <summary>Which groups of the side menu are expanded; both are on a fresh installation.</summary>
public sealed record MenuStateData(bool IsDataOpen = true, bool IsSparesOpen = true);

/// <summary>Keeps <see cref="MenuStateData"/> of this device in its own file (menu.json), so data transfer never copies it.</summary>
public sealed class MenuStateStore(string filePath)
{
    /// <summary>The saved state; a missing or unreadable file gives the defaults.</summary>
    public MenuStateData Load()
    {
        try
        {
            return File.Exists(filePath)
                ? JsonSerializer.Deserialize<MenuStateData>(File.ReadAllText(filePath)) ?? new MenuStateData()
                : new MenuStateData();
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException) { return new MenuStateData(); }
    }

    /// <summary>A failed write is not reported: the menu itself keeps working, only the state is not remembered.</summary>
    public void Save(MenuStateData data)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(filePath))!);
            File.WriteAllText(filePath, JsonSerializer.Serialize(data));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
