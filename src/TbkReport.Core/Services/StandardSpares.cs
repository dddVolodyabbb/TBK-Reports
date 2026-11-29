using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace TbkReport.Services;

/// <summary>
/// The standard parts catalogue shipped inside the application (`Resources/standard-spares.json`, now
/// «КДС Альфа изм. 3», Xionggu, CRC Evans). A fresh installation, where `zip.json` does not exist yet, starts with it;
/// an update adds to an existing catalogue the built-in parts it has not been offered yet.
/// The ids are fixed, so the same part has the same id on every computer and phone.
/// </summary>
public static class StandardSpares
{
    /// <param name="AddedLater">Parts added to the built-in list after 2.2: catalogues written by older versions have
    /// not been offered them yet, so an update adds them (see <see cref="SpareStore"/>).</param>
    private sealed record StandardFile(string? Source, string[]? AddedLater, SparePart[]? Catalog);

    private static readonly Lazy<StandardFile> file = new(Read);
    private static readonly Lazy<SparePart[]> catalog = new(Load);

    public static SparePart[] Catalog => catalog.Value;

    /// <summary>Ids of the built-in parts that catalogues from before 2.3 have not been offered.</summary>
    public static IReadOnlyList<string> AddedLater => file.Value.AddedLater ?? Array.Empty<string>();

    private static StandardFile Read()
    {
        using var stream = typeof(StandardSpares).Assembly.GetManifestResourceStream("TbkReport.StandardSpares.json")
            ?? throw new InvalidOperationException("В программе нет стандартного набора ЗИП.");
        return JsonSerializer.Deserialize<StandardFile>(stream)
            ?? throw new InvalidDataException("Стандартный набор ЗИП повреждён.");
    }

    private static SparePart[] Load()
    {
        var data = file.Value;
        return (data.Catalog ?? Array.Empty<SparePart>())
            .Where(part => part is { Id: not null, Name: not null } && part.Name.Trim().Length > 0)
            .Select(part => part with
            {
                Name = part.Name.Trim(), Article = (part.Article ?? "").Trim(), Manufacturer = (part.Manufacturer ?? "").Trim()
            })
            .ToArray();
    }
}
