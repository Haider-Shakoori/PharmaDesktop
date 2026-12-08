using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BusinessOS.Pharmacy.Desktop.Pos;

public sealed record HeldPosLine(string MedicineId, string MedicineCode, decimal Quantity, decimal? UnitPrice, bool OverridePrice, decimal Discount);
public sealed record HeldPosDraft(string Id, string LocationId, string? CustomerId, string CustomerName, DateTimeOffset HeldAt, decimal Total,
    string Notes, string PrescriptionReference, string PrescriberName, string PrescriptionDate, List<HeldPosLine> Lines);

/// <summary>Local draft storage. Never writes sales, stock, payments or sync records.</summary>
internal static class HeldPosDraftStore
{
    private static string PathFor(string tenantId, string userId)
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BusinessOS", "Pharmacy", "held-pos");
        Directory.CreateDirectory(folder);
        var scope = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new[] { tenantId, userId }))));
        return Path.Combine(folder, scope + ".json");
    }

    public static List<HeldPosDraft> Read(string tenantId, string userId)
    {
        var path = PathFor(tenantId, userId);
        return File.Exists(path)
            ? JsonSerializer.Deserialize<List<HeldPosDraft>>(File.ReadAllText(path)) ?? throw new InvalidDataException("Invalid held invoices.")
            : [];
    }

    public static void Write(string tenantId, string userId, List<HeldPosDraft> drafts)
    {
        var path = PathFor(tenantId, userId);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(drafts));
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}
