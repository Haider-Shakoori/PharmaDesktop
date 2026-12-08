using BusinessOS.Pharmacy.Application.Abstractions.Authentication;
using BusinessOS.Pharmacy.Application.Abstractions.DailyClosing;
using BusinessOS.Pharmacy.Application.Abstractions.Inventory;
using BusinessOS.Pharmacy.Application.Abstractions.Licensing;
using BusinessOS.Pharmacy.Application.Abstractions.Medicines;
using BusinessOS.Pharmacy.Application.Abstractions.Persistence;
using BusinessOS.Pharmacy.Application.Abstractions.Purchasing;
using BusinessOS.Pharmacy.Domain.Authentication;
using BusinessOS.Pharmacy.Infrastructure;
using BusinessOS.Pharmacy.Infrastructure.Storage;
using BusinessOS.Pharmacy.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BusinessOS.Pharmacy.IntegrationTests.Persistence;

public sealed class PurchasingTests
{
    [Fact]
    public async Task Supplier_create_update_search_and_duplicate_code_are_enforced()
    {
        var root = CreateTemporaryRoot();

        try
        {
            await using var provider = BuildProvider(root);
            await InitializeAsync(provider);

            var suppliers = provider.GetRequiredService<ISupplierService>();

            var id = await suppliers.CreateAsync(
                new SaveSupplierRequest(
                    "SUP-001",
                    "Kabul Medical Supply",
                    "Ahmad",
                    "0700000000",
                    "0700000000",
                    "supplier@example.test",
                    "Shahr-e-Naw",
                    "Kabul",
                    "Kabul",
                    30,
                    1250.50m,
                    true,
                    "Primary wholesaler"));

            var created = await suppliers.GetAsync(id);
            Assert.NotNull(created);
            Assert.Equal("SUP-001", created!.Code);
            Assert.Equal("Kabul Medical Supply", created.Name);
            Assert.Equal(30, created.PaymentTermsDays);
            Assert.Equal(1250.50m, created.OpeningBalance);

            await suppliers.UpdateAsync(
                id,
                new SaveSupplierRequest(
                    "SUP-001",
                    "Kabul Medical Supply Ltd",
                    "Ahmad",
                    "0700000001",
                    "0700000000",
                    "supplier@example.test",
                    "Shahr-e-Naw",
                    "Kabul",
                    "Kabul",
                    45,
                    9999m,
                    true,
                    "Updated terms"));

            var search = await suppliers.SearchAsync(
                new SupplierSearchFilter("Medical Supply", IsActive: true));

            var updated = Assert.Single(search);
            Assert.Equal(id, updated.Id);
            Assert.Equal("Kabul Medical Supply Ltd", updated.Name);
            Assert.Equal(45, updated.PaymentTermsDays);
            Assert.Equal(1250.50m, updated.OpeningBalance);

            await Assert.ThrowsAsync<ArgumentException>(() =>
                suppliers.CreateAsync(
                    new SaveSupplierRequest(
                        "SUP-001",
                        "Duplicate Supplier",
                        null,
                        null,
                        null,
                        null,
                        null,
                        null,
                        null,
                        0,
                        0m,
                        true,
                        null)));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Supplier_summary_combines_deals_payments_and_opening_balances()
    {
        var root = CreateTemporaryRoot();

        try
        {
            await using var provider = BuildProvider(root);
            await InitializeAsync(provider);

            var suppliers = provider.GetRequiredService<ISupplierService>();
            var purchasing = provider.GetRequiredService<IPurchasingService>();

            var supplierId = await suppliers.CreateAsync(
                new SaveSupplierRequest(
                    "SUP-SUMMARY",
                    "Summary Supplier",
                    null,
                    "0700000099",
                    null,
                    null,
                    null,
                    "Kabul",
                    "Kabul",
                    30,
                    200m,
                    true,
                    null));

            var medicineId = await CreateMedicineAsync(provider, "SUP-SUM-MED", "Summary Medicine");
            var orderId = await purchasing.CreateOrderAsync(
                new CreatePurchaseOrderRequest(
                    supplierId,
                    new DateOnly(2026, 10, 4),
                    null,
                    "AFN",
                    null,
                    [new CreatePurchaseOrderLineRequest(medicineId, 10m, 50m)]));

            await purchasing.SubmitOrderAsync(orderId);
            await purchasing.ApproveOrderAsync(orderId);

            var invoiceId = await purchasing.CreateInvoiceAsync(
                orderId,
                new CreatePurchaseInvoiceRequest(
                    "SUP-SUM-INV",
                    null,
                    new DateOnly(2026, 10, 4),
                    null,
                    null));

            await purchasing.RecordSupplierPaymentAsync(
                invoiceId,
                new RecordSupplierPaymentRequest(
                    125m,
                    "AFN",
                    "cash",
                    null,
                    DateTimeOffset.Parse("2026-10-04T09:00:00+04:30"),
                    "supplier-summary-payment",
                    null));

            var summary = await suppliers.GetSummaryAsync();

            Assert.Equal(1, summary.TotalSuppliers);
            Assert.Equal(500m, summary.TotalDealValue);
            Assert.Equal(125m, summary.TotalPaid);
            Assert.Equal(575m, summary.OutstandingPayable);
            Assert.Equal(200m, summary.TotalOpeningBalance);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Purchase_order_totals_and_approval_lifecycle_match_web_rules()
    {
        var root = CreateTemporaryRoot();

        try
        {
            await using var provider = BuildProvider(root);
            await InitializeAsync(provider);

            var purchasing = provider.GetRequiredService<IPurchasingService>();
            var supplierId = await CreateSupplierAsync(provider, paymentTermsDays: 15);
            var medicineId = await CreateMedicineAsync(provider, "PO-001", "Amoxicillin");

            var orderId = await purchasing.CreateOrderAsync(
                new CreatePurchaseOrderRequest(
                    supplierId,
                    new DateOnly(2026, 9, 30),
                    new DateOnly(2026, 10, 5),
                    "afn",
                    "Initial pharmacy order",
                    [
                        new CreatePurchaseOrderLineRequest(
                            medicineId,
                            10m,
                            20m,
                            DiscountAmount: 10m,
                            LandedCostAllocated: 5m)
                    ]));

            var draft = await purchasing.GetOrderAsync(orderId);
            Assert.NotNull(draft);
            Assert.Equal("draft", draft!.Order.Status);
            Assert.Equal("AFN", draft.Order.Currency);
            Assert.Equal(200m, draft.Order.Subtotal);
            Assert.Equal(10m, draft.Order.DiscountTotal);
            Assert.Equal(5m, draft.Order.LandedCostTotal);
            Assert.Equal(195m, draft.Order.GrandTotal);

            var line = Assert.Single(draft.Lines);
            Assert.Equal(10m, line.OrderedQuantity);
            Assert.Equal(0m, line.ReceivedQuantity);
            Assert.Equal(195m, line.LineTotal);

            await purchasing.SubmitOrderAsync(orderId);
            Assert.Equal("submitted", (await purchasing.GetOrderAsync(orderId))!.Order.Status);

            await purchasing.ApproveOrderAsync(orderId);
            var approved = await purchasing.GetOrderAsync(orderId);
            Assert.NotNull(approved);
            Assert.Equal("approved", approved!.Order.Status);
            Assert.NotNull(approved.ApprovedAt);
            Assert.Equal("user-purchasing", approved.ApprovedBy);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                purchasing.SubmitOrderAsync(orderId));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Simplified_purchase_with_zero_payment_saves_po_posts_inventory_and_supplier_payable()
    {
        var root = CreateTemporaryRoot();

        try
        {
            await using var provider = BuildProvider(root);
            await InitializeAsync(provider);

            var purchasing = provider.GetRequiredService<IPurchasingService>();
            var inventory = provider.GetRequiredService<IInventoryService>();
            var suppliers = provider.GetRequiredService<ISupplierService>();

            await inventory.EnsureDefaultsAsync();

            var supplierId = await CreateSupplierAsync(provider, paymentTermsDays: 30);
            var medicineId = await CreateMedicineAsync(provider, "SIMPLE-PO-001", "Simple Purchase Medicine");

            var orderId = await purchasing.CompletePurchaseAsync(
                new CompletePurchaseRequest(
                    supplierId,
                    new DateOnly(2026, 10, 6),
                    "AFN",
                    "One-step pharmacy purchase",
                    0m,
                    "cash",
                    null,
                    "Nothing paid at purchase time",
                    [
                        new CompletePurchaseLineRequest(
                            medicineId,
                            10m,
                            20m,
                            DiscountAmount: 10m,
                            LandedCostAllocated: 5m,
                            BatchNumber: "LOT-SIMPLE-1",
                            ExpiresAt: new DateOnly(2027, 10, 6),
                            SalePrice: 30m)
                    ]));

            var order = await purchasing.GetOrderAsync(orderId);
            Assert.NotNull(order);
            Assert.Equal("received", order!.Order.Status);
            Assert.Equal(195m, order.Order.GrandTotal);
            Assert.Equal(10m, Assert.Single(order.Lines).ReceivedQuantity);

            var receipt = Assert.Single(order.Receipts);
            Assert.Equal("posted", receipt.Status);
            Assert.NotNull(receipt.InventoryPostedAt);
            Assert.NotNull(receipt.StockLocationId);

            var invoice = Assert.Single(order.Invoices);
            Assert.Equal("open", invoice.Status);
            Assert.Equal(195m, invoice.GrandTotal);
            Assert.Equal(0m, invoice.PaidTotal);
            Assert.Equal(195m, invoice.BalanceDue);
            Assert.Empty(invoice.Payments);

            var batch = Assert.Single(
                await inventory.SearchBatchesAsync(
                    new InventoryBatchFilter(Search: "LOT-SIMPLE-1", Take: 20)));

            Assert.Equal(10m, batch.ReceivedQuantity);
            Assert.Equal(10m, batch.AvailableQuantity);
            Assert.Equal(19.5m, batch.PurchaseCost);
            Assert.Equal(30m, batch.SalePrice);

            Assert.Empty(await purchasing.GetReturnCandidatesAsync(orderId));
            var line = Assert.Single(receipt.Lines);
            var preview = await purchasing.PreviewReturnAsync(new PurchaseReturnPreviewRequest(
                invoice.Id, line.Id, batch.Id, 2m, RefundableLanded: false));
            Assert.Equal(40m, preview.Subtotal);
            Assert.Equal(2m, preview.Discount);
            Assert.Equal(1m, preview.Landed);
            Assert.Equal(39m, preview.InventoryValue);
            Assert.Equal(38m, preview.SupplierCredit);
            Assert.Equal(1m, preview.RetainedLanded);
            Assert.Equal(157m, preview.RevisedDue);
            var refundable = await purchasing.PreviewReturnAsync(new PurchaseReturnPreviewRequest(
                invoice.Id, line.Id, batch.Id, 2m, RefundableLanded: true));
            Assert.Equal(39m, refundable.SupplierCredit);
            Assert.Equal(156m, refundable.RevisedDue);
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                purchasing.PreviewReturnAsync(new PurchaseReturnPreviewRequest(
                    invoice.Id, line.Id, batch.Id, 11m, RefundableLanded: false)));
            var unchanged = await purchasing.GetOrderAsync(orderId);
            Assert.Equal(195m, Assert.Single(unchanged!.Invoices).BalanceDue);

            var summary = await suppliers.GetSummaryAsync();
            Assert.Equal(195m, summary.TotalDealValue);
            Assert.Equal(0m, summary.TotalPaid);
            Assert.Equal(195m, summary.OutstandingPayable);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Unnumbered_receipts_with_same_expiry_keep_distinct_stock_provenance()
    {
        var root = CreateTemporaryRoot();
        try
        {
            await using var provider = BuildProvider(root);
            await InitializeAsync(provider);
            var purchasing = provider.GetRequiredService<IPurchasingService>();
            var inventory = provider.GetRequiredService<IInventoryService>();
            await inventory.EnsureDefaultsAsync();
            var supplier = await CreateSupplierAsync(provider, paymentTermsDays: 30);
            var medicine = await CreateMedicineAsync(provider, "UNNUMBERED-LOT", "Unnumbered lot medicine");
            var expiry = new DateOnly(2035, 1, 2);

            async Task<string> ReceiveAsync(decimal cost) =>
                await purchasing.CompletePurchaseAsync(new CompletePurchaseRequest(
                    supplier, new DateOnly(2026, 10, 6), "AFN", null, 0m, "cash", null, null,
                    [new CompletePurchaseLineRequest(
                        medicine, 5m, cost, BatchNumber: null, ExpiresAt: expiry, SalePrice: 30m)]));

            var first = await ReceiveAsync(10m);
            var second = await ReceiveAsync(20m);
            Assert.NotEqual(first, second);
            var paths = provider.GetRequiredService<ApplicationPaths>();
            await using var db = new SqliteConnection($"Data Source={paths.DatabasePath};Mode=ReadOnly");
            await db.OpenAsync();
            await using var query = db.CreateCommand();
            query.CommandText = "SELECT COUNT(*) FROM product_batches WHERE batch_number IS NULL";
            Assert.Equal(2L, Convert.ToInt64(await query.ExecuteScalarAsync()));
            query.CommandText = "SELECT COUNT(DISTINCT goods_receipt_id) FROM product_batches WHERE batch_number IS NULL";
            Assert.Equal(2L, Convert.ToInt64(await query.ExecuteScalarAsync()));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteTemporaryRoot(root);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Purchase_stock_commit_refusal_keeps_pending_receipt_or_leaves_no_one_step_records(bool oneStep, bool omitLot)
    {
        var root = CreateTemporaryRoot();
        var gate = new TestPurchaseReceiptWriteGate { RefuseCommit = true };

        try
        {
            await using var provider = BuildProvider(root, gate);
            await InitializeAsync(provider);
            var purchasing = provider.GetRequiredService<IPurchasingService>();
            var inventory = provider.GetRequiredService<IInventoryService>();
            await inventory.EnsureDefaultsAsync();
            var location = Assert.Single((await inventory.GetReferenceDataAsync()).Locations);
            var supplier = await CreateSupplierAsync(provider, paymentTermsDays: 30);
            var medicine = await CreateMedicineAsync(provider, "GRN-COMMIT-GUARD", "Commit guard receipt medicine");
            var orderDate = new DateOnly(2026, 10, 6);
            var expires = new DateOnly(2035, 1, 2);
            string? lot = omitLot ? null : "GRN-GUARD-LOT";

            string? orderId = null;
            string? receiptId = null;
            var complete = new CompletePurchaseRequest(
                supplier, orderDate, "AFN", null, 3m, "cash", null, null,
                [new CompletePurchaseLineRequest(
                    medicine, 5m, 10m, DiscountAmount: 0m, LandedCostAllocated: 0m,
                    BatchNumber: lot, ExpiresAt: expires, SalePrice: 15m)]);

            if (!oneStep)
            {
                orderId = await purchasing.CreateOrderAsync(new CreatePurchaseOrderRequest(
                    supplier, orderDate, null, "AFN", null,
                    [new CreatePurchaseOrderLineRequest(medicine, 5m, 10m, DiscountAmount: 0m, LandedCostAllocated: 0m)]));
                await purchasing.SubmitOrderAsync(orderId);
                await purchasing.ApproveOrderAsync(orderId);
                var line = Assert.Single((await purchasing.GetOrderAsync(orderId))!.Lines);
                receiptId = await purchasing.CaptureGoodsReceiptAsync(orderId, new CaptureGoodsReceiptRequest(
                    DateTimeOffset.Parse("2026-10-06T09:00:00+04:30"), "commit-guard-standard-receipt", null,
                    [new CaptureGoodsReceiptLineRequest(line.Id, 5m, 0m, lot, null, expires, 10m, 15m)]));
            }

            async Task PostAsync()
            {
                if (oneStep)
                    orderId = await purchasing.CompletePurchaseAsync(complete);
                else
                    await purchasing.PostGoodsReceiptAsync(receiptId!, location.Id);
            }

            var blocked = await Assert.ThrowsAsync<OperationalWriteBlockedException>(PostAsync);
            Assert.Equal(OperationalWriteBlock.Expired, blocked.Reason);
            Assert.Equal(1, gate.Admissions);
            Assert.Equal(1, gate.Commits);

            var paths = provider.GetRequiredService<ApplicationPaths>();
            await using var db = new SqliteConnection($"Data Source={paths.DatabasePath};Mode=ReadOnly");
            await db.OpenAsync();

            async Task<long> CountAsync(string sql)
            {
                await using var query = db.CreateCommand();
                query.CommandText = sql;
                return Convert.ToInt64(await query.ExecuteScalarAsync());
            }

            Assert.Equal(0L, await CountAsync("SELECT COUNT(*) FROM product_batches"));
            Assert.Equal(0L, await CountAsync("SELECT COUNT(*) FROM stock_movements"));
            Assert.Equal(0L, await CountAsync("SELECT COUNT(*) FROM cloud_sync_outbox WHERE event_type='goods.receipt.posted'"));
            Assert.Equal(0L, await CountAsync("SELECT COUNT(*) FROM purchase_invoices"));
            Assert.Equal(0L, await CountAsync("SELECT COUNT(*) FROM supplier_payments"));
            if (oneStep)
            {
                Assert.Null(orderId);
                Assert.Equal(0L, await CountAsync("SELECT COUNT(*) FROM purchase_orders"));
                Assert.Equal(0L, await CountAsync("SELECT COUNT(*) FROM goods_receipts"));
                Assert.Equal(0L, await CountAsync("SELECT COUNT(*) FROM goods_receipt_lines"));
            }
            else
            {
                var pending = await purchasing.GetOrderAsync(orderId!);
                Assert.Equal("approved", pending!.Order.Status);
                Assert.Equal(0m, Assert.Single(pending.Lines).ReceivedQuantity);
                var preserved = Assert.Single(pending.Receipts);
                Assert.Equal("pending_inventory", preserved.Status);
                Assert.Null(preserved.InventoryPostedAt);
            }

            gate.RefuseCommit = false;
            await PostAsync();
            var posted = await purchasing.GetOrderAsync(orderId!);
            Assert.Equal("received", posted!.Order.Status);
            Assert.Equal("posted", Assert.Single(posted.Receipts).Status);
            Assert.Equal(5m, Assert.Single(posted.Lines).ReceivedQuantity);
            if (oneStep)
                Assert.Equal(3m, Assert.Single(posted.Invoices).PaidTotal);
            Assert.Equal(1L, await CountAsync("SELECT COUNT(*) FROM product_batches"));
            Assert.Equal(1L, await CountAsync("SELECT COUNT(*) FROM stock_movements"));
            Assert.Equal(1L, await CountAsync("SELECT COUNT(*) FROM cloud_sync_outbox WHERE event_type='goods.receipt.posted'"));
            Assert.Equal(oneStep ? 1L : 0L, await CountAsync("SELECT COUNT(*) FROM purchase_invoices"));
            Assert.Equal(oneStep ? 1L : 0L, await CountAsync("SELECT COUNT(*) FROM supplier_payments"));

            if (!oneStep)
            {
                await PostAsync();
                Assert.Equal(2, gate.Commits);
                Assert.Equal(1L, await CountAsync("SELECT COUNT(*) FROM stock_movements"));
                Assert.Equal(1L, await CountAsync("SELECT COUNT(*) FROM cloud_sync_outbox WHERE event_type='goods.receipt.posted'"));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Partial_receipts_post_bonus_stock_and_weighted_cost_then_complete_order()
    {
        var root = CreateTemporaryRoot();

        try
        {
            await using var provider = BuildProvider(root);
            await InitializeAsync(provider);

            var purchasing = provider.GetRequiredService<IPurchasingService>();
            var inventory = provider.GetRequiredService<IInventoryService>();

            await inventory.EnsureDefaultsAsync();
            var location = (await inventory.GetReferenceDataAsync()).Locations.Single();

            var supplierId = await CreateSupplierAsync(provider, paymentTermsDays: 30);
            var medicineId = await CreateMedicineAsync(provider, "GRN-001", "Cefixime");

            var orderId = await purchasing.CreateOrderAsync(
                new CreatePurchaseOrderRequest(
                    supplierId,
                    new DateOnly(2026, 9, 30),
                    null,
                    "AFN",
                    null,
                    [
                        new CreatePurchaseOrderLineRequest(
                            medicineId,
                            10m,
                            20m,
                            DiscountAmount: 10m,
                            LandedCostAllocated: 20m)
                    ]));

            await purchasing.SubmitOrderAsync(orderId);
            await purchasing.ApproveOrderAsync(orderId);

            var orderLine = Assert.Single((await purchasing.GetOrderAsync(orderId))!.Lines);

            var firstReceiptId = await purchasing.CaptureGoodsReceiptAsync(
                orderId,
                new CaptureGoodsReceiptRequest(
                    DateTimeOffset.Parse("2026-09-30T12:00:00+04:30"),
                    "grn-test-1",
                    "First delivery",
                    [
                        new CaptureGoodsReceiptLineRequest(
                            orderLine.Id,
                            5m,
                            1m,
                            "LOT-100",
                            new DateOnly(2026, 9, 1),
                            new DateOnly(2027, 9, 1),
                            22m,
                            30m)
                    ]));

            await purchasing.PostGoodsReceiptAsync(firstReceiptId, location.Id);

            var afterFirst = await purchasing.GetOrderAsync(orderId);
            Assert.NotNull(afterFirst);
            Assert.Equal("partially_received", afterFirst!.Order.Status);
            Assert.Equal(5m, Assert.Single(afterFirst.Lines).ReceivedQuantity);

            var firstReceipt = Assert.Single(afterFirst.Receipts);
            Assert.Equal("posted", firstReceipt.Status);
            Assert.NotNull(firstReceipt.InventoryPostedAt);

            var firstBatch = Assert.Single(
                await inventory.SearchBatchesAsync(
                    new InventoryBatchFilter(Search: "LOT-100", Take: 20)));

            Assert.Equal(6m, firstBatch.ReceivedQuantity);
            Assert.Equal(6m, firstBatch.AvailableQuantity);
            Assert.Equal(19.1667m, firstBatch.PurchaseCost);
            Assert.Equal(30m, firstBatch.SalePrice);

            var firstDetail = await inventory.GetBatchAsync(firstBatch.Id);
            Assert.NotNull(firstDetail);
            var firstMovement = Assert.Single(firstDetail!.Movements);
            Assert.Equal("purchase_receipt", firstMovement.MovementType);
            Assert.Equal(6m, firstMovement.QuantityDelta);
            Assert.Equal(19.1667m, firstMovement.UnitCost);

            var refreshedLine = Assert.Single(afterFirst.Lines);
            var secondReceiptId = await purchasing.CaptureGoodsReceiptAsync(
                orderId,
                new CaptureGoodsReceiptRequest(
                    DateTimeOffset.Parse("2026-10-01T09:00:00+04:30"),
                    "grn-test-2",
                    "Final delivery",
                    [
                        new CaptureGoodsReceiptLineRequest(
                            refreshedLine.Id,
                            5m,
                            0m,
                            "LOT-100",
                            new DateOnly(2026, 9, 1),
                            new DateOnly(2027, 9, 1),
                            20m,
                            31m)
                    ]));

            await purchasing.PostGoodsReceiptAsync(secondReceiptId, location.Id);

            var completed = await purchasing.GetOrderAsync(orderId);
            Assert.NotNull(completed);
            Assert.Equal("received", completed!.Order.Status);
            Assert.Equal(10m, Assert.Single(completed.Lines).ReceivedQuantity);
            Assert.Equal(2, completed.Receipts.Count);

            var finalBatch = Assert.Single(
                await inventory.SearchBatchesAsync(
                    new InventoryBatchFilter(Search: "LOT-100", Take: 20)));

            Assert.Equal(11m, finalBatch.ReceivedQuantity);
            Assert.Equal(11m, finalBatch.AvailableQuantity);
            Assert.Equal(20m, finalBatch.PurchaseCost);
            Assert.Equal(31m, finalBatch.SalePrice);

            var finalDetail = await inventory.GetBatchAsync(finalBatch.Id);
            Assert.NotNull(finalDetail);
            Assert.Equal(2, finalDetail!.Movements.Count(x => x.MovementType == "purchase_receipt"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Pending_receipts_count_against_ordered_quantity_before_inventory_posting()
    {
        var root = CreateTemporaryRoot();

        try
        {
            await using var provider = BuildProvider(root);
            await InitializeAsync(provider);

            var purchasing = provider.GetRequiredService<IPurchasingService>();
            var supplierId = await CreateSupplierAsync(provider, paymentTermsDays: 0);
            var medicineId = await CreateMedicineAsync(provider, "PEND-001", "Pending Receipt Medicine");

            var orderId = await purchasing.CreateOrderAsync(
                new CreatePurchaseOrderRequest(
                    supplierId,
                    new DateOnly(2026, 9, 30),
                    null,
                    "AFN",
                    null,
                    [new CreatePurchaseOrderLineRequest(medicineId, 10m, 10m)]));

            await purchasing.SubmitOrderAsync(orderId);
            await purchasing.ApproveOrderAsync(orderId);

            var line = Assert.Single((await purchasing.GetOrderAsync(orderId))!.Lines);

            await purchasing.CaptureGoodsReceiptAsync(
                orderId,
                new CaptureGoodsReceiptRequest(
                    DateTimeOffset.UtcNow,
                    "pending-1",
                    null,
                    [
                        new CaptureGoodsReceiptLineRequest(
                            line.Id,
                            6m,
                            0m,
                            "PENDING-LOT",
                            null,
                            new DateOnly(2027, 1, 1),
                            10m,
                            15m)
                    ]));

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                purchasing.CaptureGoodsReceiptAsync(
                    orderId,
                    new CaptureGoodsReceiptRequest(
                        DateTimeOffset.UtcNow,
                        "pending-2",
                        null,
                        [
                            new CaptureGoodsReceiptLineRequest(
                                line.Id,
                                5m,
                                0m,
                                "PENDING-LOT-2",
                                null,
                                new DateOnly(2027, 2, 1),
                                10m,
                                15m)
                        ])));

            var order = await purchasing.GetOrderAsync(orderId);
            Assert.NotNull(order);
            var receipt = Assert.Single(order!.Receipts);
            Assert.Equal("pending_inventory", receipt.Status);
            Assert.Null(receipt.InventoryPostedAt);
            Assert.Equal(0m, Assert.Single(order.Lines).ReceivedQuantity);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Supplier_invoice_payments_are_idempotent_capped_and_update_balance()
    {
        var root = CreateTemporaryRoot();

        try
        {
            await using var provider = BuildProvider(root);
            await InitializeAsync(provider);

            var purchasing = provider.GetRequiredService<IPurchasingService>();
            var supplierId = await CreateSupplierAsync(provider, paymentTermsDays: 20);
            var medicineId = await CreateMedicineAsync(provider, "INV-PO-001", "Invoice Medicine");

            var orderId = await purchasing.CreateOrderAsync(
                new CreatePurchaseOrderRequest(
                    supplierId,
                    new DateOnly(2026, 9, 30),
                    null,
                    "AFN",
                    null,
                    [new CreatePurchaseOrderLineRequest(medicineId, 10m, 10m)]));

            await purchasing.SubmitOrderAsync(orderId);
            await purchasing.ApproveOrderAsync(orderId);

            var invoiceId = await purchasing.CreateInvoiceAsync(
                orderId,
                new CreatePurchaseInvoiceRequest(
                    "SUP-INV-7788",
                    null,
                    new DateOnly(2026, 9, 30),
                    null,
                    "Supplier invoice"));

            var initialInvoice = Assert.Single((await purchasing.GetOrderAsync(orderId))!.Invoices);
            Assert.Equal(invoiceId, initialInvoice.Id);
            Assert.Equal(new DateOnly(2026, 10, 20), initialInvoice.DueDate);
            Assert.Equal(100m, initialInvoice.GrandTotal);
            Assert.Equal(100m, initialInvoice.BalanceDue);
            Assert.Equal("open", initialInvoice.Status);

            var firstPaymentId = await purchasing.RecordSupplierPaymentAsync(
                invoiceId,
                new RecordSupplierPaymentRequest(
                    40m,
                    "afn",
                    "cash",
                    "CASH-001",
                    DateTimeOffset.Parse("2026-09-30T15:00:00+04:30"),
                    "payment-idem-1",
                    "First payment"));

            var replayPaymentId = await purchasing.RecordSupplierPaymentAsync(
                invoiceId,
                new RecordSupplierPaymentRequest(
                    40m,
                    "AFN",
                    "cash",
                    "CASH-001",
                    DateTimeOffset.Parse("2026-09-30T15:00:00+04:30"),
                    "payment-idem-1",
                    "Replay"));

            Assert.Equal(firstPaymentId, replayPaymentId);

            var partial = Assert.Single((await purchasing.GetOrderAsync(orderId))!.Invoices);
            Assert.Equal("partially_paid", partial.Status);
            Assert.Equal(40m, partial.PaidTotal);
            Assert.Equal(60m, partial.BalanceDue);
            Assert.Single(partial.Payments);

            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                purchasing.RecordSupplierPaymentAsync(
                    invoiceId,
                    new RecordSupplierPaymentRequest(
                        61m,
                        "AFN",
                        "bank",
                        null,
                        DateTimeOffset.UtcNow,
                        "payment-too-large",
                        null)));

            await purchasing.RecordSupplierPaymentAsync(
                invoiceId,
                new RecordSupplierPaymentRequest(
                    60m,
                    "AFN",
                    "hawala",
                    "HAWALA-001",
                    DateTimeOffset.Parse("2026-10-01T10:00:00+04:30"),
                    "payment-idem-2",
                    "Final payment"));

            var paid = Assert.Single((await purchasing.GetOrderAsync(orderId))!.Invoices);
            Assert.Equal("paid", paid.Status);
            Assert.Equal(100m, paid.PaidTotal);
            Assert.Equal(0m, paid.BalanceDue);
            Assert.Equal(2, paid.Payments.Count);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Standalone_return_posts_exact_debt_and_stock_once_without_mutating_receipt()
    {
        var root = CreateTemporaryRoot();
        try
        {
            await using var provider = BuildProvider(root, standalone: true);
            await InitializeAsync(provider);
            var purchasing = provider.GetRequiredService<IPurchasingService>();
            var inventory = provider.GetRequiredService<IInventoryService>();
            await inventory.EnsureDefaultsAsync();
            var supplier = await CreateSupplierAsync(provider, paymentTermsDays: 30);
            var medicine = await CreateMedicineAsync(provider, "RETURN-001", "Return Medicine");
            var orderId = await purchasing.CompletePurchaseAsync(new CompletePurchaseRequest(
                supplier, new DateOnly(2026, 10, 6), "AFN", null, 0m, "cash", null, null,
                [new CompletePurchaseLineRequest(medicine, 10m, 20m, DiscountAmount: 10m,
                    LandedCostAllocated: 5m, BatchNumber: "RETURN-LOT", ExpiresAt: new DateOnly(2035, 1, 1), SalePrice: 30m)]));
            var original = (await purchasing.GetOrderAsync(orderId))!;
            var receipt = Assert.Single(original.Receipts);
            var invoice = Assert.Single(original.Invoices);
            var batch = Assert.Single(await inventory.SearchBatchesAsync(new InventoryBatchFilter(Search: "RETURN-LOT", Take: 20)));
            var candidate = Assert.Single(await purchasing.GetReturnCandidatesAsync(orderId));
            Assert.Equal(invoice.Id, candidate.InvoiceId);
            Assert.Equal(Assert.Single(receipt.Lines).Id, candidate.ReceiptLineId);
            Assert.Equal(batch.Id, candidate.BatchId);
            Assert.Equal(10m, candidate.AvailableQuantity);
            Assert.True(candidate.HasLandedCost);
            Assert.Empty(await purchasing.GetReturnCandidatesAsync(Guid.NewGuid().ToString()));
            var request = new PurchaseReturnPreviewRequest(invoice.Id, candidate.ReceiptLineId, batch.Id, 2m, false);
            var preview = await purchasing.PreviewReturnAsync(request);
            var command = new PostPurchaseReturnRequest(request, preview, Guid.NewGuid().ToString(), "Supplier return");
            var id = await purchasing.PostReturnAsync(command);
            Assert.Equal(id, await purchasing.PostReturnAsync(command));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                purchasing.PostReturnAsync(command with { Reason = "Changed" }));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                purchasing.PostReturnAsync(command with { IdempotencyKey = Guid.NewGuid().ToString() }));
            var revised = (await purchasing.GetOrderAsync(orderId))!;
            Assert.Equal(157m, Assert.Single(revised.Invoices).GrandTotal);
            Assert.Equal(157m, Assert.Single(revised.Invoices).BalanceDue);
            Assert.Equal(10m, Assert.Single(Assert.Single(revised.Receipts).Lines).ReceivedQuantity);
            Assert.Equal(8m, Assert.Single(await inventory.SearchBatchesAsync(new InventoryBatchFilter(Search: "RETURN-LOT", Take: 20))).AvailableQuantity);
            Assert.Equal(8m, Assert.Single(await purchasing.GetReturnCandidatesAsync(orderId)).AvailableQuantity);
            var paths = provider.GetRequiredService<ApplicationPaths>();
            await using var db = new SqliteConnection($"Data Source={paths.DatabasePath};Mode=ReadOnly");
            await db.OpenAsync();
            await using var query = db.CreateCommand();
            query.CommandText = "SELECT COUNT(*) FROM stock_movements WHERE movement_type='supplier_return'";
            Assert.Equal(1L, Convert.ToInt64(await query.ExecuteScalarAsync()));
            query.CommandText = "SELECT COUNT(*) FROM journal_entries WHERE source_type='purchase_return'";
            Assert.Equal(1L, Convert.ToInt64(await query.ExecuteScalarAsync()));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteTemporaryRoot(root);
        }
    }

    [Theory]
    [InlineData("bank")]
    [InlineData("cash")]
    public async Task Standalone_paid_return_refunds_only_excess_and_reconciles_settlement(string method)
    {
        var root = CreateTemporaryRoot();
        try
        {
            await using var provider = BuildProvider(root, standalone: true);
            await InitializeAsync(provider);
            var purchasing = provider.GetRequiredService<IPurchasingService>();
            var inventory = provider.GetRequiredService<IInventoryService>();
            var closing = provider.GetRequiredService<IDailyClosingService>();
            await inventory.EnsureDefaultsAsync();
            var supplier = await CreateSupplierAsync(provider, paymentTermsDays: 30);
            var medicine = await CreateMedicineAsync(provider, "PAID-RETURN", "Paid Return Medicine");
            var orderId = await purchasing.CompletePurchaseAsync(new CompletePurchaseRequest(
                supplier, closing.BusinessDate(), "AFN", null, 60m, "bank", "BANK-1", null,
                [new CompletePurchaseLineRequest(medicine, 10m, 10m, BatchNumber: "PAID-LOT",
                    ExpiresAt: new DateOnly(2035, 1, 1), SalePrice: 20m)]));
            var original = (await purchasing.GetOrderAsync(orderId))!;
            var receipt = Assert.Single(original.Receipts);
            var invoice = Assert.Single(original.Invoices);
            var batch = Assert.Single(await inventory.SearchBatchesAsync(new InventoryBatchFilter(Search: "PAID-LOT", Take: 20)));
            await purchasing.RecordSupplierPaymentAsync(invoice.Id,
                new RecordSupplierPaymentRequest(20m, "AFN", "bank", "BANK-2", DateTimeOffset.UtcNow, "paid-return-payment", null));
            var request = new PurchaseReturnPreviewRequest(invoice.Id, Assert.Single(receipt.Lines).Id, batch.Id, 3m, true);
            var preview = await purchasing.PreviewReturnAsync(request);
            Assert.Equal(10m, preview.RefundRequired);
            Assert.Equal(70m, preview.RevisedPaid);
            Assert.Equal(0m, preview.RevisedDue);
            var command = new PostPurchaseReturnRequest(request, preview, Guid.NewGuid().ToString(), "Supplier return",
                method, 10m, "REF-1");
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                purchasing.PostReturnAsync(command with { ConfirmedRefund = 9m }));
            string? shift = null;
            if (method == "cash")
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => purchasing.PostReturnAsync(command));
                shift = (await closing.OpenShiftAsync(receipt.StockLocationId!, 100m)).Id;
            }
            var id = await purchasing.PostReturnAsync(command);
            Assert.Equal(id, await purchasing.PostReturnAsync(command));
            var revised = Assert.Single((await purchasing.GetOrderAsync(orderId))!.Invoices);
            Assert.Equal(70m, revised.GrandTotal);
            Assert.Equal(70m, revised.PaidTotal);
            Assert.Equal(0m, revised.BalanceDue);
            Assert.Equal(3, revised.Payments.Count);
            Assert.Equal(-10m, revised.Payments.Single(x => x.Amount < 0m).Amount);
            var remaining = request with { Quantity = 1m };
            var next = await purchasing.PreviewReturnAsync(remaining);
            Assert.Equal(10m, next.RefundRequired);
            await purchasing.PostReturnAsync(new PostPurchaseReturnRequest(remaining, next, Guid.NewGuid().ToString(),
                "Return fully paid stock", "bank", 10m, "REF-2"));
            if (shift is not null)
            {
                var closed = await closing.CloseShiftAsync(shift, 110m, null);
                Assert.Equal(110m, closed.ExpectedCash);
                Assert.Equal(0m, closed.Variance);
                var final = await closing.FinalizeAsync(receipt.StockLocationId!, 110m, null);
                Assert.Equal(110m, final.Snapshot.ExpectedCash);
                Assert.Equal(0m, final.Variance);
            }
            var paths = provider.GetRequiredService<ApplicationPaths>();
            await using var db = new SqliteConnection($"Data Source={paths.DatabasePath};Mode=ReadOnly");
            await db.OpenAsync();
            await using var query = db.CreateCommand();
            query.CommandText = "SELECT COUNT(*) FROM journal_entries WHERE source_type='supplier_payment'";
            Assert.Equal(2L, Convert.ToInt64(await query.ExecuteScalarAsync()));
            query.CommandText = "SELECT COUNT(*) FROM journal_entries WHERE source_type='supplier_refund'";
            Assert.Equal(2L, Convert.ToInt64(await query.ExecuteScalarAsync()));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteTemporaryRoot(root);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Posted_purchase_correction_reverses_stock_and_journal_and_optionally_creates_linked_draft(bool replacement)
    {
        var root = CreateTemporaryRoot();
        try
        {
            await using var provider = BuildProvider(root, standalone: true);
            await InitializeAsync(provider);
            var purchasing = provider.GetRequiredService<IPurchasingService>();
            var inventory = provider.GetRequiredService<IInventoryService>();
            await inventory.EnsureDefaultsAsync();
            var supplier = await CreateSupplierAsync(provider, paymentTermsDays: 30);
            var medicine = await CreateMedicineAsync(provider, "CORRECTION", "Correction Medicine");
            var second = await CreateMedicineAsync(provider, "CORRECTION-2", "Second Medicine");
            var orderId = await purchasing.CompletePurchaseAsync(new CompletePurchaseRequest(
                supplier, new DateOnly(2026, 10, 6), "AFN", null, 0m, "cash", null, null,
                [new CompletePurchaseLineRequest(medicine, 10m, 20m, BatchNumber: "CORRECTION-LOT",
                    ExpiresAt: new DateOnly(2035, 1, 1), SalePrice: 30m),
                 new CompletePurchaseLineRequest(second, 5m, 10m, BatchNumber: "CORRECTION-LOT2",
                    ExpiresAt: new DateOnly(2035, 1, 1), SalePrice: 20m)]));
            var command = new ReversePostedPurchaseRequest(orderId, Guid.NewGuid().ToString(), "Incorrect receipt", replacement);
            var result = await purchasing.ReversePostedPurchaseAsync(command);
            Assert.Equal(result, await purchasing.ReversePostedPurchaseAsync(command));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                purchasing.ReversePostedPurchaseAsync(command with { Reason = "Changed" }));
            var original = (await purchasing.GetOrderAsync(orderId))!;
            Assert.Equal("cancelled", original.Order.Status);
            Assert.Equal("cancelled", Assert.Single(original.Invoices).Status);
            Assert.Equal(250m, Assert.Single(original.Invoices).GrandTotal);
            Assert.Equal(0m, Assert.Single(original.Invoices).BalanceDue);
            Assert.Equal(2, Assert.Single(original.Receipts).Lines.Count);
            Assert.All(await inventory.SearchBatchesAsync(new InventoryBatchFilter(Search: "CORRECTION-LOT", Take: 20)),
                batch => Assert.Equal(0m, batch.AvailableQuantity));
            if (replacement)
            {
                var draft = (await purchasing.GetOrderAsync(result))!;
                Assert.Equal("draft", draft.Order.Status);
                Assert.Equal(250m, draft.Order.GrandTotal);
                Assert.All(draft.Lines, line => Assert.Equal(0m, line.ReceivedQuantity));
                Assert.Empty(draft.Receipts);
                Assert.Empty(draft.Invoices);
                Assert.Contains(orderId, draft.Notes!);
                var edit = new UpdatePurchaseDraftRequest(result, draft.Lines,
                    [new CreatePurchaseOrderLineRequest(medicine, 4m, 25m, 5m, 2m)]);
                await purchasing.UpdatePurchaseDraftAsync(edit);
                var edited = (await purchasing.GetOrderAsync(result))!;
                Assert.Equal("draft", edited.Order.Status);
                Assert.Equal(97m, edited.Order.GrandTotal);
                Assert.Equal(4m, Assert.Single(edited.Lines).OrderedQuantity);
                Assert.Contains(orderId, edited.Notes!);
                Assert.Empty(edited.Receipts);
                Assert.Empty(edited.Invoices);
                await Assert.ThrowsAsync<InvalidOperationException>(() => purchasing.UpdatePurchaseDraftAsync(edit));
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    purchasing.UpdatePurchaseDraftAsync(edit with { OrderId = orderId }));
                var post = new CompleteCorrectionDraftRequest(result, edited.Lines,
                    [new CompletePurchaseLineRequest(medicine, 4m, 25m, 5m, 2m, "CORRECTION-LOT", new DateOnly(2035, 1, 1), 30m)],
                    Guid.NewGuid().ToString());
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    purchasing.CompleteCorrectionDraftAsync(post with { ExpectedLines = draft.Lines }));
                Assert.Equal(result, await purchasing.CompleteCorrectionDraftAsync(post));
                Assert.Equal(result, await purchasing.CompleteCorrectionDraftAsync(post));
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    purchasing.CompleteCorrectionDraftAsync(post with { IdempotencyKey = Guid.NewGuid().ToString() }));
                var posted = (await purchasing.GetOrderAsync(result))!;
                Assert.Equal("received", posted.Order.Status);
                Assert.Equal(4m, Assert.Single(posted.Lines).ReceivedQuantity);
                Assert.Equal(97m, Assert.Single(posted.Invoices).BalanceDue);
                Assert.Equal(4m, Assert.Single(Assert.Single(posted.Receipts).Lines).ReceivedQuantity);
                Assert.Contains(orderId, posted.Notes!);
            }
            else Assert.Equal(command.IdempotencyKey, result);
            var paths = provider.GetRequiredService<ApplicationPaths>();
            await using var db = new SqliteConnection($"Data Source={paths.DatabasePath};Mode=ReadOnly");
            await db.OpenAsync();
            await using var query = db.CreateCommand();
            query.CommandText = "SELECT COUNT(*) FROM stock_movements WHERE source_type='purchase_correction'";
            Assert.Equal(2L, Convert.ToInt64(await query.ExecuteScalarAsync()));
            query.CommandText = "SELECT COUNT(*) FROM journal_entries WHERE source_type='purchase_invoice' AND source_event='reversal'";
            Assert.Equal(1L, Convert.ToInt64(await query.ExecuteScalarAsync()));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteTemporaryRoot(root);
        }
    }

    private static async Task InitializeAsync(ServiceProvider provider)
    {
        await provider.GetRequiredService<ILocalDatabaseInitializer>()
            .InitializeAsync("tenant-purchasing");
    }

    private static async Task<string> CreateSupplierAsync(
        ServiceProvider provider,
        int paymentTermsDays)
    {
        var suppliers = provider.GetRequiredService<ISupplierService>();
        return await suppliers.CreateAsync(
            new SaveSupplierRequest(
                "SUP-" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(),
                "Test Supplier",
                null,
                "0700000000",
                null,
                null,
                null,
                "Kabul",
                "Kabul",
                paymentTermsDays,
                0m,
                true,
                null));
    }

    private static async Task<string> CreateMedicineAsync(
        ServiceProvider provider,
        string code,
        string name)
    {
        var catalog = provider.GetRequiredService<IMedicineCatalogService>();
        return await catalog.CreateAsync(
            new SaveMedicineRequest(
                null,
                null,
                code,
                null,
                name,
                name,
                "500 mg",
                "Tablet",
                "box",
                "tablet",
                100m,
                10m,
                false,
                true,
                true,
                true,
                null));
    }

    private static ServiceProvider BuildProvider(string root, IPurchaseReceiptWriteGate? gate = null, bool standalone = false)
    {
        var services = new ServiceCollection();
        var paths = new ApplicationPaths(root);

        services.AddBusinessOSInfrastructure(paths);
        services.AddSingleton<IPermissionAuthorizer>(new AllowAllPermissionAuthorizer());
        services.AddSingleton<IUserSessionService>(new TestUserSessionService());
        if (gate is not null)
            services.AddSingleton(gate);
        if (standalone) services.AddSingleton<IStandaloneWriteGuard, TestStandaloneGuard>();
        services.AddBusinessOSPersistence(isolateCloud: standalone, enforceStandaloneWrites: standalone);

        return services.BuildServiceProvider(validateScopes: true);
    }

    private static string CreateTemporaryRoot() =>
        Path.Combine(
            Path.GetTempPath(),
            "darmaltoon-purchasing-tests",
            Guid.NewGuid().ToString("N"));

    private static void DeleteTemporaryRoot(string root)
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class TestStandaloneGuard : IStandaloneWriteGuard
    {
        public int BranchLimit => 1;
        public void DemandWrite() { }
        public void DemandRestore(string tenantId, Guid databaseId) { }
        public void Commit(Action commit, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            commit();
        }
    }

    private sealed class TestPurchaseReceiptWriteGate : IPurchaseReceiptWriteGate
    {
        public bool RefuseCommit { get; set; }
        public int Admissions { get; private set; }
        public int Commits { get; private set; }

        public void DemandAdmission() => Admissions++;

        public void Commit(Action commit, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Commits++;
            if (RefuseCommit)
                throw new OperationalWriteBlockedException(OperationalWriteBlock.Expired);
            commit();
        }
    }

    private sealed class AllowAllPermissionAuthorizer : IPermissionAuthorizer
    {
        public bool HasPermission(string permission) => true;

        public void Demand(string permission)
        {
        }
    }

    private sealed class TestUserSessionService : IUserSessionService
    {
        private static readonly UserSessionSnapshot Session = new(
            "user-purchasing",
            "tenant-purchasing",
            "activation-purchasing",
            "device-purchasing",
            "Purchasing Tester",
            "purchasing@test.local",
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "purchasing" },
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "medicines.manage",
                "inventory.manage",
                "inventory.adjust",
                "inventory.status",
                "purchases.manage",
                "purchases.approve",
                "purchases.pay",
                "pos.sell",
            },
            DateTimeOffset.UtcNow.AddMinutes(-1),
            DateTimeOffset.UtcNow.AddHours(8));

        public UserSessionSnapshot? Current => Session;

        public Task<UserSessionSnapshot> LoginAsync(
            string email,
            string password,
            bool allowOfflineSignIn,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Session);

        public Task<UserSessionSnapshot> RefreshAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Session);

        public Task LogoutAsync(CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}
