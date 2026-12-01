using System;
using System.IO;
using System.Linq;
using System.Reflection;
using GemBox.Spreadsheet;
using TbkReport.Models;

namespace TbkReport.Services;

public sealed class PdfReportExporter
{
    private static readonly string[] EmbeddedFontFiles =
    {
        "Carlito-Regular.ttf",
        "Carlito-Bold.ttf",
        "LiberationSerif-Regular.ttf",
        "LiberationSerif-Bold.ttf"
    };
    private const int TemplateLastRow = 79;
    private const int ReportBodyEndRow = 58;
    private static readonly object LicenseLock = new();
    private static bool licenseConfigured;
    private readonly ExcelReportExporter excelExporter = new();

    public void Export(string templatePath, string outputPath, ReportExportData data) =>
        Export(templatePath, outputPath, data,
            Path.Combine(Path.GetDirectoryName(Path.GetFullPath(outputPath))!, ".pdf-fonts"));

    public void Export(string templatePath, string outputPath, ReportExportData data, string fontCacheDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(templatePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(fontCacheDirectory);
        ArgumentNullException.ThrowIfNull(data);
        if (!File.Exists(templatePath))
            throw new FileNotFoundException("Не найден шаблон отчёта.", templatePath);

        ConfigureLicense();
        var output = Path.GetFullPath(outputPath);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var token = Guid.NewGuid().ToString("N");
        var temporaryExcel = Path.Combine(Path.GetDirectoryName(output)!, $".{Path.GetFileNameWithoutExtension(output)}.{token}.xlsx");
        var temporaryPdf = Path.Combine(Path.GetDirectoryName(output)!, $".{Path.GetFileName(output)}.{token}.tmp.pdf");

        try
        {
            // Column widths in points differ between platforms (Android draws the columns wider
            // relative to the text), so comment wrapping is measured with this device's renderer.
            var templateSheet = ExcelFile.Load(templatePath).Worksheets[0];
            excelExporter.Export(templatePath, temporaryExcel, data,
                column => templateSheet.Columns[column - 1].GetWidth(LengthUnit.Point));
            var workbook = ExcelFile.Load(temporaryExcel);
            workbook.Calculate();
            var sheet = workbook.Worksheets[0];
            var fontSettings = CreateFontSettings(fontCacheDirectory);

            // Keep the second shift time cells identical to the first shift in PDF.
            sheet.Cells["G18"].Style.NumberFormat = sheet.Cells["C18"].Style.NumberFormat;
            sheet.Cells["G20"].Style.NumberFormat = sheet.Cells["C20"].Style.NumberFormat;

            var insertedRows = Math.Max(0, sheet.Rows.Count - TemplateLastRow);
            var reportEndRow = ReportBodyEndRow + insertedRows;
            sheet.NamedRanges.SetPrintArea(sheet.Cells.GetSubrange($"A1:M{reportEndRow}"));

            var print = sheet.PrintOptions;
            print.PaperType = PaperType.A4;
            print.Portrait = true;
            print.TopMargin = 0.75;
            print.BottomMargin = 0.75;
            print.LeftMargin = 0.25;
            print.RightMargin = 0.25;
            print.HeaderMargin = 0.3;
            print.FooterMargin = 0.3;
            print.HorizontalCentered = true;
            // The report always fills the page width; it is never shrunk to fit the height.
            // Whatever does not fit continues on the next page.
            print.FitWorksheetWidthToPages = 1;
            print.FitWorksheetHeightToPages = 0;
            ShrinkTrailingBlankRows(sheet, reportEndRow, print);

            workbook.Save(temporaryPdf, new PdfSaveOptions
            {
                SelectionType = SelectionType.EntireFile,
                RenderingMode = RenderingMode.Skia,
                FontSettings = fontSettings
            });
            File.Move(temporaryPdf, output, overwrite: true);
        }
        catch (FreeLimitReachedException exception)
        {
            throw new InvalidOperationException(
                "Отчёт превышает бесплатный лимит GemBox.Spreadsheet в 150 строк.", exception);
        }
        finally
        {
            if (File.Exists(temporaryExcel)) File.Delete(temporaryExcel);
            if (File.Exists(temporaryPdf)) File.Delete(temporaryPdf);
        }
    }

    // At full page width the template is slightly taller than A4 because of the empty filler
    // rows at the bottom of the comment blocks. Those blank rows are made lower (only as much
    // as needed) so a report whose content fits one page does not get a second page holding
    // nothing but border lines. Rows with any text, including merged text blocks, are kept.
    private static void ShrinkTrailingBlankRows(ExcelWorksheet sheet, int reportEndRow, ExcelPrintOptions print)
    {
        const double a4Width = 595.28, a4Height = 841.89, pointsPerInch = 72, minimumRowHeight = 2;
        var printableWidth = a4Width - (print.LeftMargin + print.RightMargin) * pointsPerInch;
        var printableHeight = a4Height - (print.TopMargin + print.BottomMargin) * pointsPerInch;
        var rangeWidth = Enumerable.Range(0, 13).Sum(column => sheet.Columns[column].GetWidth(LengthUnit.Point));
        var scale = Math.Min(1, printableWidth / rangeWidth);
        // A small reserve for rounding in the renderer's own pagination.
        var pageHeightInSheetPoints = printableHeight / scale * 0.99;

        var rowHeights = Enumerable.Range(0, reportEndRow)
            .Select(row => sheet.Rows[row].GetHeight(LengthUnit.Point))
            .ToArray();
        var excess = rowHeights.Sum() - pageHeightInSheetPoints;
        for (var row = reportEndRow - 1; row >= 0 && excess > 0 && IsBlankRow(sheet, row); row--)
        {
            var reduction = Math.Min(excess, rowHeights[row] - minimumRowHeight);
            if (reduction <= 0) continue;
            sheet.Rows[row].SetHeight(rowHeights[row] - reduction, LengthUnit.Point);
            excess -= reduction;
        }
    }

    private static bool IsBlankRow(ExcelWorksheet sheet, int row)
    {
        for (var column = 0; column < 13; column++)
        {
            var cell = sheet.Cells[row, column];
            var merged = cell.MergedRange;
            var valueCell = merged is null ? cell : sheet.Cells[merged.FirstRowIndex, merged.FirstColumnIndex];
            if (valueCell.ValueType != CellValueType.Null) return false;
        }
        return true;
    }

    internal static FontSettings CreateFontSettings(string fontCacheDirectory)
    {
        ExtractEmbeddedFonts(fontCacheDirectory);
        var settings = new FontSettings { BaseDirectory = fontCacheDirectory };
        settings.Selection += (_, args) =>
        {
            var replacementFamily = args.FontName switch
            {
                "Times New Roman" => "Liberation Serif",
                "Calibri" => "Carlito",
                _ => null
            };
            if (replacementFamily is null) return;

            var requiredWeight = args.Bold ? 700 : 400;
            args.Font = args.FontSettings.FontFiles
                .Where(font => string.Equals(font.FamilyName, replacementFamily, StringComparison.OrdinalIgnoreCase))
                .OrderBy(font => font.Italic == args.Italic ? 0 : 1)
                .ThenBy(font => Math.Abs(font.Weight - requiredWeight))
                .FirstOrDefault()
                ?? throw new InvalidOperationException($"Не найден встроенный PDF-шрифт {replacementFamily}.");
        };
        return settings;
    }

    private static void ExtractEmbeddedFonts(string fontCacheDirectory)
    {
        Directory.CreateDirectory(fontCacheDirectory);
        var assembly = typeof(PdfReportExporter).Assembly;
        foreach (var fileName in EmbeddedFontFiles)
        {
            var resourceName = $"TbkReport.PdfFonts.{fileName}";
            using var source = assembly.GetManifestResourceStream(resourceName)
                ?? throw new InvalidOperationException($"Встроенный PDF-шрифт {fileName} не найден.");
            var destinationPath = Path.Combine(fontCacheDirectory, fileName);
            if (File.Exists(destinationPath) && new FileInfo(destinationPath).Length == source.Length) continue;

            var temporaryPath = destinationPath + ".tmp";
            using (var destination = File.Create(temporaryPath)) source.CopyTo(destination);
            File.Move(temporaryPath, destinationPath, overwrite: true);
        }
    }

    internal static void ConfigureLicense()
    {
        lock (LicenseLock)
        {
            if (licenseConfigured) return;
            SpreadsheetInfo.SetLicense("FREE-LIMITED-KEY");
            licenseConfigured = true;
        }
    }
}
