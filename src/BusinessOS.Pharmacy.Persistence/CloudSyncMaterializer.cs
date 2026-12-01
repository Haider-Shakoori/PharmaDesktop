using System.Globalization;
using System.Text.Json;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;
using BusinessOS.Pharmacy.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BusinessOS.Pharmacy.Persistence;

internal static class CloudSyncMaterializer
{
    public static async Task ApplyAsync(
        PharmacyDbContext context,
        string tenantId,
        string stream,
        IReadOnlyList<CloudSyncRemoteRecord> records,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        foreach (var record in records)
        {
            logger.LogDebug(
                "Cloud sync materializing remote record. Stream={Stream} RemoteRecordId={RemoteRecordId} EntityType={EntityType} Operation={Operation}",
                stream, record.ServerId, EntityTypeForStream(stream), "Upsert");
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
                case "purchase_invoices":
                    await ApplyPurchaseInvoiceAsync(context, data, cancellationToken);
                    break;
                case "supplier_payments":
                    await ApplySupplierPaymentAsync(context, data, cancellationToken);
                    break;
                case "inventory_adjustments":
                    await ApplyInventoryAdjustmentAsync(context, data, cancellationToken);
                    break;
                case "expenses":
                    await ApplyExpenseAsync(context, data, cancellationToken);
                    break;
                case "cashier_shifts":
                    await ApplyCashierShiftAsync(context, data, cancellationToken);
                    break;
                case "daily_closings":
                    await ApplyDailyClosingAsync(context, data, cancellationToken);
                    break;
                case "users":
                    await ApplyUserAsync(context, tenantId, record.ServerId, data, cancellationToken);
                    break;
                case "purchase_orders":
                    await ApplyPurchaseOrderAsync(context, data, cancellationToken);
                    break;
            }
        }

        await context.SaveChangesAsync(cancellationToken);
    }

    private static async Task ApplyUserAsync(
        PharmacyDbContext context,
        string tenantId,
        string serverId,
        JsonElement data,
        CancellationToken cancellationToken)
    {
        var entity = await context.Set<LocalLanUserCredentialEntity>()
            .SingleOrDefaultAsync(x => x.UserId == serverId && x.TenantId == tenantId, cancellationToken);
        if (entity is null)
            return;

        entity.Name = ReadString(data, "name") ?? entity.Name;
        entity.Email = ReadString(data, "email") ?? entity.Email;
        entity.RolesJson = ReadCodeArrayJson(data, "roles");
        entity.PermissionsJson = ReadCodeArrayJson(data, "permissions");
        entity.IsActive = ReadBool(data, "is_active", true) && !ReadBool(data, "is_deleted");
        entity.UpdatedAt = ReadDate(data, "server_updated_at") ?? DateTimeOffset.UtcNow;
    }

    private static string ReadCodeArrayJson(JsonElement data, string propertyName)
    {
        if (!data.TryGetProperty(propertyName, out var values) || values.ValueKind != JsonValueKind.Array)
            return "[]";

        var codes = values.EnumerateArray()
            .Select(value => value.ValueKind == JsonValueKind.Object
                ? ReadString(value, "code")
                : value.ValueKind == JsonValueKind.String ? value.GetString() : null)
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .ToArray();
        return JsonSerializer.Serialize(codes);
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
        Upsert(context, entity);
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
        Upsert(context, entity);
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
        Upsert(context, entity);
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
        Upsert(context, entity);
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
        Upsert(context, entity);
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
        Upsert(context, entity);
    }

    private static async Task ApplyPurchaseOrderAsync(PharmacyDbContext context, JsonElement data, CancellationToken cancellationToken)
    {
        var id = Required(data, "id");
        var supplierId = Required(data, "supplier_id");
        if (!await context.Set<SupplierEntity>().AnyAsync(x => x.Id == supplierId, cancellationToken))
            return;

        var entity = await context.Set<PurchaseOrderEntity>().Include(x => x.Lines)
            .SingleOrDefaultAsync(x => x.Id == id, cancellationToken)
            ?? new PurchaseOrderEntity { Id = id, CreatedAt = ReadDate(data, "server_created_at") ?? DateTimeOffset.UtcNow };

        entity.SupplierId = supplierId;
        entity.Number = ReadString(data, "number") ?? entity.Number;
        entity.Status = ReadString(data, "status") ?? entity.Status;
        entity.OrderDate = ReadDateOnly(data, "order_date") ?? DateOnly.FromDateTime(DateTime.UtcNow);
        entity.ExpectedDate = ReadDateOnly(data, "expected_date");
        entity.Currency = ReadString(data, "currency") ?? entity.Currency;
        entity.Subtotal = ReadDecimal(data, "subtotal");
        entity.DiscountTotal = ReadDecimal(data, "discount_total");
        entity.LandedCostTotal = ReadDecimal(data, "landed_cost_total");
        entity.GrandTotal = ReadDecimal(data, "grand_total");
        entity.Notes = ReadString(data, "notes");
        entity.UpdatedAt = ReadDate(data, "server_updated_at") ?? DateTimeOffset.UtcNow;

        if (data.TryGetProperty("lines", out var lines) && lines.ValueKind == JsonValueKind.Array)
        {
            foreach (var line in lines.EnumerateArray())
            {
                var lineId = Required(line, "id");
                var medicineId = Required(line, "medicine_id");
                if (!await context.Set<MedicineEntity>().AnyAsync(x => x.Id == medicineId, cancellationToken))
                    continue;
                var local = entity.Lines.SingleOrDefault(x => x.Id == lineId)
                    ?? new PurchaseOrderLineEntity { Id = lineId, PurchaseOrderId = id };
                local.MedicineId = medicineId;
                local.Description = ReadString(line, "description") ?? string.Empty;
                local.OrderedQuantity = ReadDecimal(line, "ordered_quantity");
                local.ReceivedQuantity = ReadDecimal(line, "received_quantity");
                local.UnitCost = ReadDecimal(line, "unit_cost");
                local.DiscountAmount = ReadDecimal(line, "discount_amount");
                local.LandedCostAllocated = ReadDecimal(line, "landed_cost_allocated");
                local.LineTotal = ReadDecimal(line, "line_total");
                local.CreatedAt = ReadDate(line, "server_created_at") ?? entity.CreatedAt;
                local.UpdatedAt = ReadDate(line, "server_updated_at") ?? entity.UpdatedAt;
                Upsert(context, local);
            }
        }
        Upsert(context, entity);
    }

    private static async Task ApplyExpenseAsync(PharmacyDbContext context, JsonElement data, CancellationToken cancellationToken)
    {
        var id = Required(data, "id");
        var expenseAccountId = Required(data, "expense_account_id");
        var paymentAccountId = Required(data, "payment_account_id");
        if (!await context.Set<LedgerAccountEntity>().AnyAsync(x => x.Id == expenseAccountId, cancellationToken) ||
            !await context.Set<LedgerAccountEntity>().AnyAsync(x => x.Id == paymentAccountId, cancellationToken))
            return;

        var entity = await context.Set<ExpenseEntity>().SingleOrDefaultAsync(x => x.Id == id, cancellationToken)
            ?? new ExpenseEntity { Id = id, CreatedAt = ReadDate(data, "server_created_at") ?? DateTimeOffset.UtcNow };
        entity.ExpenseNumber = ReadString(data, "expense_number") ?? entity.ExpenseNumber;
        entity.ExpenseAccountId = expenseAccountId;
        entity.PaymentAccountId = paymentAccountId;
        entity.StockLocationId = ReadString(data, "stock_location_id");
        entity.BusinessDate = ReadDateOnly(data, "business_date") ?? DateOnly.FromDateTime(DateTime.UtcNow);
        entity.Currency = ReadString(data, "currency") ?? entity.Currency;
        entity.Amount = ReadDecimal(data, "amount");
        entity.Payee = ReadString(data, "payee");
        entity.Reference = ReadString(data, "reference");
        entity.Notes = ReadString(data, "notes");
        entity.Status = ReadString(data, "status") ?? entity.Status;
        entity.IdempotencyKey = ReadString(data, "idempotency_key") ?? entity.IdempotencyKey;
        entity.CreatedBy = ReadString(data, "created_by") ?? entity.CreatedBy;
        entity.PostedAt = ReadDate(data, "posted_at") ?? entity.PostedAt;
        entity.ReversedAt = ReadDate(data, "reversed_at");
        entity.UpdatedAt = ReadDate(data, "server_updated_at") ?? DateTimeOffset.UtcNow;
        Upsert(context, entity);
    }

    private static async Task ApplyCashierShiftAsync(PharmacyDbContext context, JsonElement data, CancellationToken cancellationToken)
    {
        var id = Required(data, "id");
        var locationId = Required(data, "stock_location_id");
        if (!await context.Set<StockLocationEntity>().AnyAsync(x => x.Id == locationId, cancellationToken))
            return;

        var entity = await context.Set<CashierShiftEntity>().SingleOrDefaultAsync(x => x.Id == id, cancellationToken)
            ?? new CashierShiftEntity { Id = id, CreatedAt = ReadDate(data, "server_created_at") ?? DateTimeOffset.UtcNow };
        entity.StockLocationId = locationId;
        entity.UserId = ReadString(data, "user_id") ?? entity.UserId;
        entity.BusinessDate = ReadDateOnly(data, "business_date") ?? DateOnly.FromDateTime(DateTime.UtcNow);
        entity.Status = ReadString(data, "status") ?? entity.Status;
        entity.OpeningCash = ReadDecimal(data, "opening_cash");
        entity.ExpectedCash = ReadNullableDecimal(data, "expected_cash");
        entity.CountedCash = ReadNullableDecimal(data, "counted_cash");
        entity.Variance = ReadNullableDecimal(data, "variance");
        entity.OpenedAt = ReadDate(data, "opened_at") ?? entity.OpenedAt;
        entity.ClosedAt = ReadDate(data, "closed_at");
        entity.ClosingNotes = ReadString(data, "closing_notes");
        entity.UpdatedAt = ReadDate(data, "server_updated_at") ?? DateTimeOffset.UtcNow;
        Upsert(context, entity);
    }

    private static async Task ApplyDailyClosingAsync(PharmacyDbContext context, JsonElement data, CancellationToken cancellationToken)
    {
        var id = Required(data, "id");
        var locationId = Required(data, "stock_location_id");
        if (!await context.Set<StockLocationEntity>().AnyAsync(x => x.Id == locationId, cancellationToken))
            return;

        var entity = await context.Set<DailyClosingEntity>().Include(x => x.Events)
            .SingleOrDefaultAsync(x => x.Id == id, cancellationToken)
            ?? new DailyClosingEntity { Id = id, CreatedAt = ReadDate(data, "server_created_at") ?? DateTimeOffset.UtcNow };
        entity.StockLocationId = locationId;
        entity.BusinessDate = ReadDateOnly(data, "business_date") ?? DateOnly.FromDateTime(DateTime.UtcNow);
        entity.Status = ReadString(data, "status") ?? entity.Status;
        entity.GrossSales = ReadDecimal(data, "gross_sales");
        entity.DiscountTotal = ReadDecimal(data, "discount_total");
        entity.ReturnsTotal = ReadDecimal(data, "returns_total");
        entity.CashCollected = ReadDecimal(data, "cash_collected");
        entity.BankCollected = ReadDecimal(data, "bank_collected");
        entity.MobileCollected = ReadDecimal(data, "mobile_collected");
        entity.CreditSales = ReadDecimal(data, "credit_sales");
        entity.OpeningCash = ReadDecimal(data, "opening_cash");
        entity.ExpectedCash = ReadDecimal(data, "expected_cash");
        entity.CountedCash = ReadNullableDecimal(data, "counted_cash");
        entity.Variance = ReadNullableDecimal(data, "variance");
        entity.FinalizedBy = ReadString(data, "finalized_by");
        entity.ApprovedBy = ReadString(data, "approved_by");
        entity.ReopenedBy = ReadString(data, "reopened_by");
        entity.FinalizedAt = ReadDate(data, "finalized_at");
        entity.ApprovedAt = ReadDate(data, "approved_at");
        entity.ReopenedAt = ReadDate(data, "reopened_at");
        entity.ClosingNotes = ReadString(data, "closing_notes");
        entity.ReopenReason = ReadString(data, "reopen_reason");
        entity.UpdatedAt = ReadDate(data, "server_updated_at") ?? DateTimeOffset.UtcNow;

        if (data.TryGetProperty("events", out var events) && events.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in events.EnumerateArray())
            {
                var eventId = Required(item, "id");
                var local = entity.Events.SingleOrDefault(x => x.Id == eventId)
                    ?? new DailyClosingEventEntity { Id = eventId, DailyClosingId = id };
                local.EventType = ReadString(item, "event_type") ?? local.EventType;
                local.ActorId = ReadString(item, "actor_id");
                local.Reason = ReadString(item, "reason");
                local.SnapshotJson = item.TryGetProperty("snapshot", out var snapshot) && snapshot.ValueKind != JsonValueKind.Null
                    ? snapshot.GetRawText() : null;
                local.OccurredAt = ReadDate(item, "occurred_at") ?? entity.UpdatedAt;
                local.CreatedAt = entity.CreatedAt;
                local.UpdatedAt = entity.UpdatedAt;
                Upsert(context, local);
            }
        }

        Upsert(context, entity);
    }

    private static async Task ApplyInventoryAdjustmentAsync(PharmacyDbContext context, JsonElement data, CancellationToken cancellationToken)
    {
        var id = Required(data, "id");
        var locationId = Required(data, "stock_location_id");
        if (!await context.Set<StockLocationEntity>().AnyAsync(x => x.Id == locationId, cancellationToken))
            return;

        var entity = await context.Set<InventoryAdjustmentEntity>().Include(x => x.Lines)
            .SingleOrDefaultAsync(x => x.Id == id, cancellationToken)
            ?? new InventoryAdjustmentEntity { Id = id, CreatedAt = ReadDate(data, "server_created_at") ?? DateTimeOffset.UtcNow };

        entity.Number = ReadString(data, "number") ?? entity.Number;
        entity.StockLocationId = locationId;
        entity.ReasonCode = ReadString(data, "reason_code") ?? entity.ReasonCode;
        entity.Status = ReadString(data, "status") ?? entity.Status;
        entity.Notes = ReadString(data, "notes");
        entity.CreatedBy = ReadString(data, "created_by") ?? entity.CreatedBy;
        entity.PostedBy = ReadString(data, "posted_by");
        entity.PostedAt = ReadDate(data, "posted_at");
        entity.UpdatedAt = ReadDate(data, "server_updated_at") ?? DateTimeOffset.UtcNow;

        if (data.TryGetProperty("lines", out var lines) && lines.ValueKind == JsonValueKind.Array)
        {
            foreach (var line in lines.EnumerateArray())
            {
                var lineId = Required(line, "id");
                var local = entity.Lines.SingleOrDefault(x => x.Id == lineId)
                    ?? new InventoryAdjustmentLineEntity { Id = lineId, InventoryAdjustmentId = id };
                local.ProductBatchId = Required(line, "product_batch_id");
                local.QuantityDelta = ReadDecimal(line, "quantity_delta");
                local.Reason = ReadString(line, "reason");
                local.CreatedAt = ReadDate(line, "created_at") ?? entity.CreatedAt;
                local.UpdatedAt = ReadDate(line, "updated_at") ?? entity.UpdatedAt;
                Upsert(context, local);
            }
        }

        Upsert(context, entity);
    }

    private static async Task ApplySupplierPaymentAsync(PharmacyDbContext context, JsonElement data, CancellationToken cancellationToken)
    {
        var id = Required(data, "id");
        var invoiceId = Required(data, "purchase_invoice_id");
        var supplierId = Required(data, "supplier_id");
        if (!await context.Set<PurchaseInvoiceEntity>().AnyAsync(x => x.Id == invoiceId, cancellationToken) ||
            !await context.Set<SupplierEntity>().AnyAsync(x => x.Id == supplierId, cancellationToken))
            return;

        var entity = await context.Set<SupplierPaymentEntity>().SingleOrDefaultAsync(x => x.Id == id, cancellationToken)
            ?? new SupplierPaymentEntity { Id = id, PurchaseInvoiceId = invoiceId, SupplierId = supplierId, CreatedAt = ReadDate(data, "server_created_at") ?? DateTimeOffset.UtcNow };
        entity.PurchaseInvoiceId = invoiceId;
        entity.SupplierId = supplierId;
        entity.PaymentNumber = ReadString(data, "payment_number") ?? entity.PaymentNumber;
        entity.Amount = ReadDecimal(data, "amount");
        entity.Currency = ReadString(data, "currency") ?? entity.Currency;
        entity.Method = ReadString(data, "method") ?? entity.Method;
        entity.Reference = ReadString(data, "reference");
        entity.PaidAt = ReadDate(data, "paid_at") ?? entity.PaidAt;
        entity.IdempotencyKey = ReadString(data, "idempotency_key");
        entity.CreatedBy = ReadString(data, "created_by") ?? entity.CreatedBy;
        entity.Notes = ReadString(data, "notes");
        entity.UpdatedAt = ReadDate(data, "server_updated_at") ?? DateTimeOffset.UtcNow;
        Upsert(context, entity);
    }

    private static async Task ApplyPurchaseInvoiceAsync(PharmacyDbContext context, JsonElement data, CancellationToken cancellationToken)
    {
        var id = Required(data, "id");
        var supplierId = Required(data, "supplier_id");
        if (!await context.Set<SupplierEntity>().AnyAsync(x => x.Id == supplierId, cancellationToken))
            return;

        var purchaseOrderId = ReadString(data, "purchase_order_id");
        if (!string.IsNullOrWhiteSpace(purchaseOrderId) &&
            !await context.Set<PurchaseOrderEntity>().AnyAsync(x => x.Id == purchaseOrderId, cancellationToken))
            purchaseOrderId = null;

        var goodsReceiptId = ReadString(data, "goods_receipt_id");
        if (!string.IsNullOrWhiteSpace(goodsReceiptId) &&
            !await context.Set<GoodsReceiptEntity>().AnyAsync(x => x.Id == goodsReceiptId, cancellationToken))
            goodsReceiptId = null;

        var entity = await context.Set<PurchaseInvoiceEntity>().SingleOrDefaultAsync(x => x.Id == id, cancellationToken)
            ?? new PurchaseInvoiceEntity { Id = id, CreatedAt = ReadDate(data, "server_created_at") ?? DateTimeOffset.UtcNow };
        entity.SupplierId = supplierId;
        entity.PurchaseOrderId = purchaseOrderId;
        entity.GoodsReceiptId = goodsReceiptId;
        entity.InvoiceNumber = ReadString(data, "invoice_number") ?? entity.InvoiceNumber;
        entity.SupplierInvoiceNumber = ReadString(data, "supplier_invoice_number");
        entity.InvoiceDate = ReadDateOnly(data, "invoice_date") ?? DateOnly.FromDateTime(DateTime.UtcNow);
        entity.DueDate = ReadDateOnly(data, "due_date");
        entity.Currency = ReadString(data, "currency") ?? entity.Currency;
        entity.Status = ReadString(data, "status") ?? entity.Status;
        entity.Subtotal = ReadDecimal(data, "subtotal");
        entity.DiscountTotal = ReadDecimal(data, "discount_total");
        entity.LandedCostTotal = ReadDecimal(data, "landed_cost_total");
        entity.GrandTotal = ReadDecimal(data, "grand_total");
        entity.PaidTotal = ReadDecimal(data, "paid_total");
        entity.BalanceDue = ReadDecimal(data, "balance_due");
        entity.CreatedBy = ReadString(data, "created_by") ?? entity.CreatedBy;
        entity.Notes = ReadString(data, "notes");
        entity.UpdatedAt = ReadDate(data, "server_updated_at") ?? DateTimeOffset.UtcNow;
        Upsert(context, entity);
    }

    private static async Task ApplySaleAsync(PharmacyDbContext context, JsonElement data, CancellationToken cancellationToken)
    {
        var id = Required(data, "id");
        var locationId = Required(data, "stock_location_id");
        if (!await context.Set<StockLocationEntity>().AnyAsync(x => x.Id == locationId, cancellationToken))
            return;

        var entity = await context.Set<SaleEntity>().Include(x => x.Lines).Include(x => x.Payments)
            .SingleOrDefaultAsync(x => x.Id == id, cancellationToken)
            ?? new SaleEntity { Id = id, CreatedAt = ReadDate(data, "server_created_at") ?? DateTimeOffset.UtcNow };

        entity.SaleNumber = ReadString(data, "sale_number") ?? entity.SaleNumber;
        entity.StockLocationId = locationId;
        entity.CustomerId = ReadString(data, "customer_id");
        entity.PrescriptionReference = ReadString(data, "prescription_reference");
        entity.PrescriberName = ReadString(data, "prescriber_name");
        entity.PrescriptionDate = ReadDateOnly(data, "prescription_date");
        entity.BusinessDate = ReadDateOnly(data, "business_date") ?? DateOnly.FromDateTime(DateTime.UtcNow);
        entity.Status = ReadString(data, "status") ?? entity.Status;
        entity.Currency = ReadString(data, "currency") ?? entity.Currency;
        entity.Subtotal = ReadDecimal(data, "subtotal");
        entity.DiscountTotal = ReadDecimal(data, "discount_total");
        entity.TaxTotal = ReadDecimal(data, "tax_total");
        entity.GrandTotal = ReadDecimal(data, "grand_total");
        entity.PaidTotal = ReadDecimal(data, "paid_total");
        entity.DueTotal = ReadDecimal(data, "due_total");
        entity.ChangeTotal = ReadDecimal(data, "change_total");
        entity.PaymentStatus = ReadString(data, "payment_status") ?? entity.PaymentStatus;
        entity.IdempotencyKey = ReadString(data, "idempotency_key") ?? entity.IdempotencyKey;
        entity.Notes = ReadString(data, "notes");
        entity.CreatedBy = ReadString(data, "created_by") ?? entity.CreatedBy;
        entity.HeldAt = ReadDate(data, "held_at");
        entity.CompletedAt = ReadDate(data, "completed_at");
        entity.UpdatedAt = ReadDate(data, "server_updated_at") ?? DateTimeOffset.UtcNow;

        if (data.TryGetProperty("lines", out var lines) && lines.ValueKind == JsonValueKind.Array)
        {
            foreach (var line in lines.EnumerateArray())
            {
                var lineId = Required(line, "id");
                var local = entity.Lines.SingleOrDefault(x => x.Id == lineId)
                    ?? new SaleLineEntity { Id = lineId, SaleId = id };
                local.MedicineId = Required(line, "medicine_id");
                local.Description = ReadString(line, "description") ?? string.Empty;
                local.SaleUnit = ReadString(line, "sale_unit") ?? string.Empty;
                local.Quantity = ReadDecimal(line, "quantity");
                local.UnitPrice = ReadDecimal(line, "unit_price");
                local.DiscountAmount = ReadDecimal(line, "discount_amount");
                local.TaxAmount = ReadDecimal(line, "tax_amount");
                local.LineTotal = ReadDecimal(line, "line_total");
                local.CostTotal = ReadDecimal(line, "cost_total");
                local.PrescriptionRequired = ReadBool(line, "prescription_required");
                local.CreatedAt = ReadDate(line, "created_at") ?? entity.CreatedAt;
                local.UpdatedAt = ReadDate(line, "updated_at") ?? entity.UpdatedAt;
                Upsert(context, local);
            }
        }

        if (data.TryGetProperty("payments", out var payments) && payments.ValueKind == JsonValueKind.Array)
        {
            foreach (var payment in payments.EnumerateArray())
            {
                var paymentId = Required(payment, "id");
                var local = entity.Payments.SingleOrDefault(x => x.Id == paymentId)
                    ?? new SalePaymentEntity { Id = paymentId, SaleId = id };
                local.PaymentNumber = ReadString(payment, "payment_number") ?? local.PaymentNumber;
                local.Method = ReadString(payment, "method") ?? local.Method;
                local.Amount = ReadDecimal(payment, "amount");
                local.Currency = ReadString(payment, "currency") ?? local.Currency;
                local.Reference = ReadString(payment, "reference");
                local.PaidAt = ReadDate(payment, "paid_at") ?? entity.UpdatedAt;
                local.CreatedBy = ReadString(payment, "created_by") ?? local.CreatedBy;
                local.CreatedAt = ReadDate(payment, "created_at") ?? entity.CreatedAt;
                local.UpdatedAt = ReadDate(payment, "updated_at") ?? entity.UpdatedAt;
                Upsert(context, local);
            }
        }

        Upsert(context, entity);
    }

    private static string Required(JsonElement data, string name) =>
        ReadString(data, name) ?? throw new JsonException($"Missing synchronized field '{name}'.");

    private static string EntityTypeForStream(string stream) => stream switch
    {
        "branches" => nameof(BranchEntity),
        "stock_locations" => nameof(StockLocationEntity),
        "medicines" => nameof(MedicineEntity),
        "inventory" => nameof(ProductBatchEntity),
        "suppliers" => nameof(SupplierEntity),
        "customers" => nameof(CustomerEntity),
        "sales" => nameof(SaleEntity),
        "purchase_orders" => nameof(PurchaseOrderEntity),
        "purchase_invoices" => nameof(PurchaseInvoiceEntity),
        "supplier_payments" => nameof(SupplierPaymentEntity),
        "expenses" => nameof(ExpenseEntity),
        "cashier_shifts" => nameof(CashierShiftEntity),
        "daily_closings" => nameof(DailyClosingEntity),
        _ => "Unknown",
    };

    private static void Upsert<TEntity>(PharmacyDbContext context, TEntity entity)
        where TEntity : class
    {
        if (context.Entry(entity).State == EntityState.Detached)
            context.Add(entity);
        else
            context.Update(entity);
    }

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
