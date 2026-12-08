using System.Collections.ObjectModel;
using System.Globalization;
using BusinessOS.Pharmacy.Application.Abstractions.Purchasing;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BusinessOS.Pharmacy.Desktop.Purchasing;

public sealed partial class PurchasingViewModel
{
    [ObservableProperty] private PurchaseReturnCandidate? selectedReturnCandidate;
    [ObservableProperty] private string returnQuantityText = "1";
    [ObservableProperty] private string returnReason = "";
    [ObservableProperty] private ReturnOption? selectedLandedTreatment;
    [ObservableProperty] private ReturnOption? selectedRefundMethod;
    [ObservableProperty] private string returnRefundAmount = "0";
    [ObservableProperty] private string returnRefundReference = "";
    [ObservableProperty] private PurchaseReturnPreview? supplierReturnPreview;
    private PurchaseReturnPreviewRequest? _reviewedReturn;
    private string? _returnRequestKey;
    private string? _returnOrderId;
    private PostPurchaseReturnRequest? _pendingReturnCommand;

    public ObservableCollection<PurchaseReturnCandidate> ReturnCandidates { get; } = new();
    public IAsyncRelayCommand LoadReturnCandidatesCommand { get; }
    public IAsyncRelayCommand PreviewSupplierReturnCommand { get; }
    public IAsyncRelayCommand PostSupplierReturnCommand { get; }

    public string ReturnTitle => Translate("Supplier return", "برگشت به تأمین‌کننده", "عرضه کوونکي ته بېرته ورکول");
    public string ReturnLoadLabel => Translate("Find eligible receipt batches", "یافتن بچ‌های قابل برگشت", "د بېرته ورکولو وړ بچونه ومومئ");
    public string ReturnBatchLabel => Translate("Original invoice / receipt / batch", "فاکتور / رسید / بچ اصلی", "اصلي بل / رسید / بچ");
    public string ReturnQuantityLabel => Translate("Return quantity", "مقدار برگشت", "د بېرته ورکولو مقدار");
    public string ReturnReasonLabel => Translate("Return reason", "دلیل برگشت", "د بېرته ورکولو دلیل");
    public string ReturnLandedLabel => Translate("Landed cost treatment", "نحوه محاسبه هزینه جانبی", "د اضافي لګښت چلند");
    public string ReturnPreviewLabel => Translate("Calculate return", "محاسبه برگشت", "بېرته ورکړه محاسبه کړئ");
    public string ReturnConfirmLabel => Translate("Confirm and post return", "تأیید و ثبت برگشت", "بېرته ورکړه تایید او ثبت کړئ");
    public string ReturnRefundMethodLabel => Translate("Refund received by", "روش دریافت بازپرداخت", "د پیسو ترلاسه کولو لاره");
    public string ReturnRefundAmountLabel => Translate("Actual received refund (AFN)", "مبلغ بازپرداخت دریافت‌شده (افغانی)", "ترلاسه شوې بېرته ورکړه (افغانۍ)");
    public string ReturnRefundReferenceLabel => Translate("Refund reference", "مرجع بازپرداخت", "د بېرته ورکړې مرجع");
    public string ReturnHint => Translate(
        "Original receipts stay unchanged. Review the exact supplier credit before posting. Cash refunds require an open cashier shift.",
        "رسید اصلی بدون تغییر می‌ماند. مبلغ اعتبار تأمین‌کننده را بررسی کنید. بازپرداخت نقدی نیاز به شیفت باز دارد.",
        "اصلي رسید نه بدلېږي. د عرضه کوونکي اعتبار وګورئ. نغدي بېرته ورکړه پرانیستي نوبت ته اړتیا لري.");
    public IReadOnlyList<ReturnOption> LandedTreatments =>
        [new("retained", Translate("Non-refundable", "غیرقابل بازپرداخت", "نه بېرته ورکول کېږي")),
         new("refundable", Translate("Refundable", "قابل بازپرداخت", "بېرته ورکول کېږي"))];
    public IReadOnlyList<ReturnOption> RefundMethods =>
        [new("bank", Translate("Bank", "بانک", "بانک")),
         new("cash", Translate("Cash", "نقد", "نغدې"))];
    public bool HasSupplierReturnPreview => SupplierReturnPreview is not null;
    public bool RequiresReturnRefund => SupplierReturnPreview?.RefundRequired > 0m;
    public string ReturnPreviewSummary => SupplierReturnPreview is not { } p ? "" :
        string.Join(Environment.NewLine,
            $"{Translate("Stock value", "ارزش موجودی", "د زېرمتون ارزښت")}: {p.InventoryValue:N4} AFN",
            $"{Translate("Supplier credit", "اعتبار تأمین‌کننده", "د عرضه کوونکي اعتبار")}: {p.SupplierCredit:N4} AFN",
            $"{Translate("Retained landed cost", "هزینه جانبی غیرقابل برگشت", "پاتې اضافي لګښت")}: {p.RetainedLanded:N4} AFN",
            $"{Translate("Remaining payable", "بدهی باقی‌مانده", "پاتې پور")}: {p.RevisedDue:N4} AFN",
            $"{Translate("Required refund", "بازپرداخت لازم", "اړینه بېرته ورکړه")}: {p.RefundRequired:N4} AFN");

    private bool CanLoadReturnCandidates() => !IsBusy && SelectedOrder is not null &&
        _permissions.HasPermission("purchases.manage") && _permissions.HasPermission("inventory.adjust") &&
        _permissions.HasPermission("accounting.manage");
    private bool CanPreviewSupplierReturn() => CanLoadReturnCandidates() && SelectedReturnCandidate is not null &&
        _returnOrderId == SelectedOrder?.Id && (!SelectedReturnCandidate.HasLandedCost || SelectedLandedTreatment is not null) &&
        decimal.TryParse(ReturnQuantityText, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var quantity) &&
        quantity > 0m && quantity <= SelectedReturnCandidate.AvailableQuantity;
    private bool CanPostSupplierReturn() => CanPreviewSupplierReturn() && _reviewedReturn is not null &&
        SupplierReturnPreview is not null && !string.IsNullOrWhiteSpace(ReturnReason) &&
        (!RequiresReturnRefund || (_permissions.HasPermission("purchases.pay") && SelectedRefundMethod is not null &&
            !string.IsNullOrWhiteSpace(ReturnRefundReference) &&
            decimal.TryParse(ReturnRefundAmount, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var refund) &&
            refund == SupplierReturnPreview.RefundRequired));

    private void NotifyReturnCommands()
    {
        LoadReturnCandidatesCommand?.NotifyCanExecuteChanged();
        PreviewSupplierReturnCommand?.NotifyCanExecuteChanged();
        PostSupplierReturnCommand?.NotifyCanExecuteChanged();
    }
    private void InvalidateReturnPreview()
    {
        SupplierReturnPreview = null;
        _reviewedReturn = null;
        _returnRequestKey = null;
        _pendingReturnCommand = null;
        NotifyReturnCommands();
    }
    private void ResetReturnSelection()
    {
        InvalidateReturnPreview();
        _returnOrderId = null;
        ReturnCandidates.Clear();
        SelectedReturnCandidate = null;
        ReturnQuantityText = "1";
        ReturnReason = "";
        SelectedLandedTreatment = null;
        SelectedRefundMethod = null;
        ReturnRefundAmount = "0";
        ReturnRefundReference = "";
    }
    partial void OnSelectedReturnCandidateChanged(PurchaseReturnCandidate? value)
    {
        SelectedLandedTreatment = null;
        InvalidateReturnPreview();
    }
    partial void OnReturnQuantityTextChanged(string value) => InvalidateReturnPreview();
    partial void OnSelectedLandedTreatmentChanged(ReturnOption? value) => InvalidateReturnPreview();
    partial void OnReturnReasonChanged(string value) => NotifyReturnCommands();
    partial void OnSelectedRefundMethodChanged(ReturnOption? value) => NotifyReturnCommands();
    partial void OnReturnRefundAmountChanged(string value) => NotifyReturnCommands();
    partial void OnReturnRefundReferenceChanged(string value) => NotifyReturnCommands();
    partial void OnSupplierReturnPreviewChanged(PurchaseReturnPreview? value)
    {
        OnPropertyChanged(nameof(HasSupplierReturnPreview));
        OnPropertyChanged(nameof(RequiresReturnRefund));
        OnPropertyChanged(nameof(ReturnPreviewSummary));
        NotifyReturnCommands();
    }

    private async Task LoadReturnCandidatesAsync()
    {
        if (!CanLoadReturnCandidates()) return;
        var order = SelectedOrder!.Id;
        ResetReturnSelection();
        await ExecuteBusyAsync(async () =>
        {
            var candidates = await _purchasing.GetReturnCandidatesAsync(order);
            if (SelectedOrder?.Id != order) return;
            _returnOrderId = order;
            foreach (var item in candidates) ReturnCandidates.Add(item);
            SelectedReturnCandidate = ReturnCandidates.FirstOrDefault();
            if (ReturnCandidates.Count == 0)
                StatusMessage = Translate("No reconciled standalone receipt batches are eligible.", "هیچ بچ رسید مستقل تسویه‌شده قابل برگشت نیست.", "د خپلواک رسید د بېرته ورکولو وړ بچ نشته.");
        });
    }

    private async Task PreviewSupplierReturnAsync()
    {
        if (!CanPreviewSupplierReturn()) return;
        var candidate = SelectedReturnCandidate!;
        var order = _returnOrderId;
        var request = new PurchaseReturnPreviewRequest(candidate.InvoiceId, candidate.ReceiptLineId, candidate.BatchId,
            decimal.Parse(ReturnQuantityText, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture),
            SelectedLandedTreatment?.Key == "refundable");
        InvalidateReturnPreview();
        await ExecuteBusyAsync(async () =>
        {
            var result = await _purchasing.PreviewReturnAsync(request);
            if (_returnOrderId != order || SelectedOrder?.Id != order || SelectedReturnCandidate != candidate ||
                !decimal.TryParse(ReturnQuantityText, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var currentQuantity) ||
                currentQuantity != request.Quantity || (SelectedLandedTreatment?.Key == "refundable") != request.RefundableLanded ||
                (candidate.HasLandedCost && SelectedLandedTreatment is null)) return;
            _reviewedReturn = request;
            _returnRequestKey = Guid.NewGuid().ToString();
            SelectedRefundMethod = null;
            ReturnRefundAmount = "0";
            ReturnRefundReference = "";
            SupplierReturnPreview = result;
        });
    }

    private async Task PostSupplierReturnAsync()
    {
        if (!CanPostSupplierReturn()) return;
        var order = _returnOrderId!;
        var preview = SupplierReturnPreview!;
        var command = new PostPurchaseReturnRequest(_reviewedReturn!, preview, _returnRequestKey!, ReturnReason.Trim(),
            RequiresReturnRefund ? SelectedRefundMethod!.Key : null,
            RequiresReturnRefund ? decimal.Parse(ReturnRefundAmount, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture) : 0m,
            RequiresReturnRefund ? ReturnRefundReference.Trim() : null);
        // Keep the same idempotency key if an acknowledgement was lost. Never
        // silently change the settlement details of an attempted return.
        if (_pendingReturnCommand is not null && _pendingReturnCommand != command)
        {
            StatusMessage = Translate("Retry the original confirmation or calculate a fresh return.", "تأیید قبلی را تکرار یا برگشت را دوباره محاسبه کنید.", "پخوانی تایید بیا هڅه کړئ یا نوی حساب وکړئ.");
            return;
        }
        _pendingReturnCommand = command;
        await ExecuteBusyAsync(async () =>
        {
            await _purchasing.PostReturnAsync(command);
            ResetReturnSelection();
            if (SelectedOrder?.Id == order) await RefreshSelectedOrderAsync(order);
            await LoadSupplierSummaryAsync();
            StatusMessage = Translate("Supplier return posted.", "برگشت به تأمین‌کننده ثبت شد.", "عرضه کوونکي ته بېرته ورکړه ثبت شوه.");
        });
    }

    private void NotifyReturnLanguage()
    {
        foreach (var property in new[] { nameof(ReturnTitle), nameof(ReturnLoadLabel), nameof(ReturnBatchLabel),
            nameof(ReturnQuantityLabel), nameof(ReturnReasonLabel), nameof(ReturnLandedLabel), nameof(ReturnPreviewLabel),
            nameof(ReturnConfirmLabel), nameof(ReturnRefundMethodLabel), nameof(ReturnRefundAmountLabel),
            nameof(ReturnRefundReferenceLabel), nameof(ReturnHint), nameof(LandedTreatments), nameof(RefundMethods),
            nameof(ReturnPreviewSummary) }) OnPropertyChanged(property);
    }

    public sealed record ReturnOption(string Key, string Label);
}
