using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using BusinessOS.Pharmacy.Application.Abstractions.Dashboard;
using Microsoft.Win32;

namespace BusinessOS.Pharmacy.Desktop.Notifications;

public sealed class NotificationDashboardExportService
{
    public string? ExportLowStock(IReadOnlyList<DashboardLowStockItem> items) =>
        Export("Darmaltoon-Low-Stock", "Low Stock", ["Medicine", "Current Stock", "Minimum Stock", "Status"],
            items.Select(x => new[] { x.Medicine, x.CurrentStock.ToString("0.####", CultureInfo.InvariantCulture), x.MinimumStock.ToString("0.####", CultureInfo.InvariantCulture), x.Status }));

    public string? ExportExpiry(IReadOnlyList<DashboardExpiryItem> items) =>
        Export("Darmaltoon-Expiring-Soon", "Expiring Soon", ["Medicine", "Batch", "Expiry Date", "Days Left", "Status"],
            items.Select(x => new[] { x.Medicine, x.BatchNumber, x.ExpiryDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), x.DaysLeft.ToString(CultureInfo.InvariantCulture), x.Status }));

    private static string? Export(string baseName, string title, IReadOnlyList<string> headers, IEnumerable<IReadOnlyList<string>> rows)
    {
        var materialized = rows.Select(x => (IReadOnlyList<string>)x.ToArray()).ToList();
        if (materialized.Count == 0) return null;
        var dialog = new SaveFileDialog
        {
            Title = $"Export {title} to Excel",
            Filter = "Excel Workbook (*.xlsx)|*.xlsx",
            FileName = $"{baseName}-{DateTime.Now:yyyy-MM-dd}.xlsx",
            DefaultExt = ".xlsx",
            AddExtension = true,
        };
        if (dialog.ShowDialog() != true) return null;
        using var archive = ZipFile.Open(dialog.FileName, ZipArchiveMode.Create);
        Entry(archive, "[Content_Types].xml", "<?xml version=\"1.0\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/><Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/><Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/></Types>");
        Entry(archive, "_rels/.rels", "<?xml version=\"1.0\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>");
        Entry(archive, "xl/_rels/workbook.xml.rels", "<?xml version=\"1.0\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/></Relationships>");
        Entry(archive, "xl/workbook.xml", "<?xml version=\"1.0\"?><workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets><sheet name=\"" + Xml(title) + "\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>");
        var sheet = new StringBuilder("<?xml version=\"1.0\"?><worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>");
        Row(sheet, headers);
        foreach (var row in materialized) Row(sheet, row);
        sheet.Append("</sheetData></worksheet>");
        Entry(archive, "xl/worksheets/sheet1.xml", sheet.ToString());
        return dialog.FileName;
    }

    private static void Row(StringBuilder xml, IEnumerable<string> values)
    {
        xml.Append("<row>");
        foreach (var value in values) xml.Append("<c t=\"inlineStr\"><is><t>").Append(Xml(value)).Append("</t></is></c>");
        xml.Append("</row>");
    }

    private static void Entry(ZipArchive archive, string name, string content)
    {
        using var writer = new StreamWriter(archive.CreateEntry(name).Open(), new UTF8Encoding(false));
        writer.Write(content);
    }

    private static string Xml(string value) => System.Security.SecurityElement.Escape(value) ?? string.Empty;
}
