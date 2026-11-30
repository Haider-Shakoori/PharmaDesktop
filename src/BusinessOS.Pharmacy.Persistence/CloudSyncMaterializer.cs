using System.Globalization;
using System.Text.Json;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;
using BusinessOS.Pharmacy.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Pharmacy.Persistence;

internal static class CloudSyncMaterializer
{
    public static async Task ApplyAsync(
        PharmacyDbContext context,
        string stream,
        IReadOnlyList<CloudSyncRemoteRecord> records,
        CancellationToken cancellationToken)
    {
        foreach (var record in records)
        {
            using var document = JsonDocument.Parse(record.PayloadJson);
            var data = document.RootElement;
            if (data.ValueKind != JsonValueKind.Object)
                continue;

            var localId = ReadString(data, "local_id") ?? record.ServerId;
            var hasPendingLocalChange = await context.Set<CloudSyncOutboxEntity>()
                .AsNoTracking()
                .AnyAsync(
                    x => x.Status == "pending" &&
                         x.PayloadJson.Contains($"\"local_id\":\"{localId}\""),
                    cancellationToken);
            if (hasPendingLocalChange)
                continue;

            switch (stream)
            {
                case "branches":
                    await ApplyBranchAsync(context, data, cancellationToken);
                    break;
                case "stock_locations":
                    await ApplyLocationAsync(context, data, cancellationToken);
                    break;
                case "medicines":
                    await ApplyMedicineAsync(context, data, cancellationToken);
                    break;
                case "inventory":
                    await ApplyBatchAsync(context, data, cancellationToken);
                    break;
                case "suppliers":
                    await ApplySupplierAsync(context, data, cancellationToken);
                    break;
                case "customers":
                    await ApplyCustomerAsync(context, data, cancellationToken);
                    break;
                case "sales":
                    await ApplySaleAsync(context, data, cancellationToken);
                    break;
            }
        }

        await context.SaveChangesAsync(cancellationToken);
    }

    private static async Task ApplyBranchAsync(PharmacyDbContext context, JsonElement data, CancellationToken cancellationToken)
    {
        var id = Required(data, "id");
        var entity = await context.Set<BranchEntity>().SingleOrDefaultAsync(x => x.Id == id, cancellationToken)
            ?? new BranchEntity { Id = id, CreatedAt = ReadDate(data, "server_created_at") ?? DateTimeOffset.UtcNow };
        entity.Code = ReadString(data, "code") ?? entity.Code;
        entity.Name = ReadString(data, "name") ?? entity.Name;
        entity.Address = ReadString(data, "address");
        entity.IsDefault = ReadBool(data, "is_default");
        entity.IsActive = ReadBool(data, "is_active", true);
        entity.UpdatedAt = ReadDate(data, "server_updated_at") ?? DateTimeOffset.UtcNow;
        context.Update(entity);
    }

    private static async Task ApplyLocationAsync(PharmacyDbContext context, JsonElement data, CancellationToken cancellationToken)
    {
        var id = Required(data, "id");
        var branchId = Required(data, "branch_id");
        if (!await context.Set<BranchEntity>().AnyAsync(x => x.Id == branchId, cancellationToken))
            return;
        var entity = await context.Set<StockLocationEntity>().SingleOrDefaultAsync(x => x.Id == id, cancellationToken)
            ?? new StockLocationEntity { Id = id, BranchId = branchId, CreatedAt = ReadDate(data, "server_created_at") ?? DateTimeOffset.UtcNow };
        entity.BranchId = branchId;
        entity.Code = ReadString(data, "code") ?? entity.Code;
        entity.Name = ReadString(data, "name") ?? entity.Name;
        entity.Kind = ReadString(data, "kind") ?? entity.Kind;
        entity.IsDefault = ReadBool(data, "is_default");
        entity.IsActive = ReadBool(data, "is_active", true);
        entity.UpdatedAt = ReadDate(data, "server_updated_at") ?? DateTimeOffset.UtcNow;
        context.Update(entity);
    }

    private static async Task ApplyMedicineAsync(PharmacyDbContext context, JsonElement data, CancellationToken cancellationToken)
    {
        var id = Required(data, "id");
        var entity = await context.Set<MedicineEntity>().SingleOrDefaultAsync(x => x.Id == id, cancellationToken)
            ?? new MedicineEntity { Id = id, CreatedAt = ReadDate(data, "server_created_at") ?? DateTimeOffset.UtcNow };
        entity.MedicineCategoryId = ReadString(data, "medicine_category_id");
        entity.ManufacturerId = ReadString(data, "manufacturer_id");
        entity.MedicineCode = ReadString(data, "medicine_code") ?? entity.MedicineCode;
        entity.Barcode = ReadString(data, "barcode");
        entity.BrandName = ReadString(data, "brand_name") ?? entity.BrandName;
        entity.GenericName = ReadString(data, "generic_name");
        entity.Strength = ReadString(data, "strength");
        entity.DosageForm = ReadString(data, "dosage_form");
        entity.PurchaseUnit = ReadString(data, "purchase_unit") ?? entity.PurchaseUnit;
        entity.SaleUnit = ReadString(data, "sale_unit") ?? entity.SaleUnit;
        entity.UnitsPerPurchaseUnit = ReadDecimal(data, "units_per_purchase_unit");
        entity.ReorderLevel = ReadDecimal(data, "reorder_level");
        entity.PrescriptionRequired = ReadBool(data, "prescription_required");
        entity.BatchTrackingRequired = ReadBool(data, "batch_tracking_required", true);
        entity.ExpiryTrackingRequired = ReadBool(data, "expiry_tracking_required", true);
        entity.IsActive = ReadBool(data, "is_active", true);
        entity.Notes = ReadString(data, "notes");
        entity.UpdatedAt = ReadDate(data, "server_updated_at") ?? DateTimeOffset.UtcNow;
        context.Update(entity);
    }

    private static async Task ApplyBatchAsync(PharmacyDbContext context, JsonElement data, CancellationToken cancellationToken)
    {
        var id = Required(data, "id");
        var medicineId = Required(data, "medicine_id");
        var branchId = Required(data, "branch_id");
        var locationId = Required(data, "stock_location_id");
        if (!await context.Set<MedicineEntity>().AnyAsync(x => x.Id == medicineId, cancellationToken) ||
            !await context.Set<BranchEntity>().AnyAsync(x => x.Id == branchId, cancellationToken) ||
            !await context.Set<StockLocationEntity>().AnyAsync(x => x.Id == locationId, cancellationToken))
            return;
        var entity = await context.Set<ProductBatchEntity>().SingleOrDefaultAsync(x => x.Id == id, cancellationToken)
            ?? new ProductBatchEntity { Id = id, CreatedAt = ReadDate(data, "server_created_at") ?? DateTimeOffset.UtcNow };
        entity.MedicineId = medicineId;
        entity.SupplierId = ReadString(data, "supplier_id");
        entity.PurchaseOrderId = ReadString(data, "purchase_order_id");
        entity.GoodsReceiptId = ReadString(data, "goods_receipt_id");
        entity.BranchId = branchId;
        entity.StockLocationId = locationId;
        entity.BatchNumber = ReadString(data, "batch_number");
        entity.BatchKey = ReadString(data, "batch_key") ?? entity.BatchKey;
        entity.ManufacturedAt = ReadDateOnly(data, "manufactured_at");
        entity.ExpiresAt = ReadDateOnly(data, "expires_at");
        entity.AvailableQuantity = ReadDecimal(data, "available_quantity");
        entity.ReceivedQuantity = ReadDecimal(data, "received_quantity");
        entity.SalePrice = ReadNullableDecimal(data, "sale_price");
        entity.PurchaseCost = ReadDecimal(data, "purchase_cost");
        entity.Status = ReadString(data, "status") ?? entity.Status;
        entity.LastMovementAt = ReadDate(data, "last_movement_at");
        entity.UpdatedAt = ReadDate(data, "server_updated_at") ?? DateTimeOffset.UtcNow;
        context.Update(entity);
    }

    private static async Task ApplySupplierAsync(PharmacyDbContext context, JsonElement data, CancellationToken cancellationToken)
    {
        var id = Required(data, "id");
        var entity = await context.Set<SupplierEntity>().SingleOrDefaultAsync(x => x.Id == id, cancellationToken)
            ?? new SupplierEntity { Id = id, CreatedAt = ReadDate(data, "server_created_at") ?? DateTimeOffset.UtcNow };
        entity.Code = ReadString(data, "code") ?? entity.Code;
        entity.Name = ReadString(data, "name") ?? entity.Name;
        entity.ContactPerson = ReadString(data, "contact_person");
        entity.Phone = ReadString(data, "phone");
        entity.Whatsapp = ReadString(data, "whatsapp");
        entity.Email = ReadString(data, "email");
        entity.Address = ReadString(data, "address");
        entity.City = ReadString(data, "city");
        entity.Province = ReadString(data, "province");
        entity.PaymentTermsDays = ReadInt(data, "payment_terms_days");
        entity.IsActive = ReadBool(data, "is_active", true);
        entity.Notes = ReadString(data, "notes");
        entity.UpdatedAt = ReadDate(data, "server_updated_at") ?? DateTimeOffset.UtcNow;
        context.Update(entity);
    }

    private static async Task ApplyCustomerAsync(PharmacyDbContext context, JsonElement data, CancellationToken cancellationToken)
    {
        var id = Required(data, "id");
        var entity = await context.Set<CustomerEntity>().SingleOrDefaultAsync(x => x.Id == id, cancellationToken)
            ?? new CustomerEntity { Id = id, CreatedAt = ReadDate(data, "server_created_at") ?? DateTimeOffset.UtcNow };
        entity.Name = ReadString(data, "name") ?? entity.Name;
        entity.Phone = ReadString(data, "phone");
        entity.Email = ReadString(data, "email");
        entity.CreditLimit = ReadDecimal(data, "credit_limit");
        entity.IsActive = ReadBool(data, "is_active", true);
        entity.Notes = ReadString(data, "notes");
        entity.UpdatedAt = ReadDate(data, "server_updated_at") ?? DateTimeOffset.UtcNow;
        context.Update(entity);
    }

    private static string Required(JsonElement data, string name) =>
        ReadString(data, name) ?? throw new JsonException($"Missing synchronized field '{name}'.");

    private static string? ReadString(JsonElement data, string name) =>
        data.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null
            ? value.ToString()
            : null;

    private static bool ReadBool(JsonElement data, string name, bool fallback = false) =>
        data.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null
            ? value.ValueKind == JsonValueKind.True || (value.ValueKind == JsonValueKind.String && bool.TryParse(value.GetString(), out var parsed) && parsed)
            : fallback;

    private static int ReadInt(JsonElement data, string name) =>
        int.TryParse(ReadString(data, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : 0;

    private static decimal ReadDecimal(JsonElement data, string name) =>
        decimal.TryParse(ReadString(data, name), NumberStyles.Any, CultureInfo.InvariantCulture, out var value) ? value : 0m;

    private static decimal? ReadNullableDecimal(JsonElement data, string name) =>
        data.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null
            ? decimal.TryParse(value.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed) ? parsed : null
            : null;

    private static DateTimeOffset? ReadDate(JsonElement data, string name) =>
        DateTimeOffset.TryParse(ReadString(data, name), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var value) ? value : null;

    private static DateOnly? ReadDateOnly(JsonElement data, string name) =>
        DateOnly.TryParse(ReadString(data, name), CultureInfo.InvariantCulture, DateTimeStyles.None, out var value) ? value : null;
}
