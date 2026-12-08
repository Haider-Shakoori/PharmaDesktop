using System.Collections.ObjectModel;
using System.Globalization;
using BusinessOS.Pharmacy.Application.Abstractions.Purchasing;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BusinessOS.Pharmacy.Desktop.Purchasing;

public sealed partial class PurchasingViewModel
{
    [ObservableProperty] private string correctionReason = "";
    [ObservableProperty] private bool createCorrectionDraft = true;
    [ObservableProperty] private bool confirmCorrection;
    [ObservableProperty] private bool hasCorrectionDraft;
    [ObservableProperty] private PurchaseMedicineReferenceItem? correctionMedicine;
    private ReversePostedPurchaseRequest? _correctionRequest;
    private PurchaseOrderDetail? _editingCorrection;

    public ObservableCollection<CorrectionLine> CorrectionLines { get; } = new();
    public IAsyncRelayCommand ReversePostedPurchaseCommand { get; }
    public IAsyncRelayCommand LoadCorrectionDraftCommand { get; }
    public IAsyncRelayCommand SaveCorrectionDraftCommand { get; }
    public IRelayCommand AddCorrectionLineCommand { get; }
    public IRelayCommand<CorrectionLine> RemoveCorrectionLineCommand { get; }

    public string CorrectionTitle => Translate("Posted purchase correction", "اصلاح خرید ثبت‌شده", "د ثبت شوي پېرود سمون");
    public string CorrectionHint => Translate("Only untouched unpaid receipts can be reversed. Original stock and accounting history are preserved.", "فقط رسیدهای پرداخت‌نشده و دست‌نخورده قابل برگشت هستند. تاریخچه اصلی حفظ می‌شود.", "یوازې نه تادیه شوي او نه بدل شوي رسیدونه بېرته ګرځول کېږي. اصلي تاریخچه ساتل کېږي.");
    public string CorrectionReasonLabel => Translate("Correction reason", "دلیل اصلاح", "د سمون دلیل");
    public string CorrectionDraftLabel => Translate("Create linked replacement draft", "ایجاد پیش‌نویس جایگزین مرتبط", "تړلې بدیله مسوده جوړه کړئ");
    public string CorrectionConfirmLabel => Translate("I confirm reversal of original stock and liability", "برگشت موجودی و بدهی اصلی را تأیید می‌کنم", "د اصلي زېرمتون او پور بېرته ګرځول تاییدوم");
    public string CorrectionReverseLabel => Translate("Reverse posted purchase", "برگشت خرید ثبت‌شده", "ثبت شوی پېرود بېرته وګرځوئ");
    public string CorrectionEditLabel => Translate("Edit unreceived draft", "ویرایش پیش‌نویس دریافت‌نشده", "نه ترلاسه شوې مسوده سمه کړئ");
    public string CorrectionSaveLabel => Translate("Save draft changes", "ذخیره تغییرات پیش‌نویس", "د مسودې بدلونونه خوندي کړئ");
    public string CorrectionAddLabel => Translate("Add medicine", "افزودن دوا", "درمل ورزیات کړئ");
    public string CorrectionRemoveLabel => Translate("Remove", "حذف", "لرې کړئ");
    public string CorrectionMedicineLabel => Translate("Medicine", "دوا", "درمل");
    public string CorrectionQuantityLabel => Translate("Quantity", "مقدار", "مقدار");
    public string CorrectionCostLabel => Translate("Unit cost", "قیمت خرید", "د پېرود بیه");
    public string CorrectionDiscountLabel => Translate("Discount", "تخفیف", "تخفیف");
    public string CorrectionLandedLabel => Translate("Landed cost", "هزینه جانبی", "اضافي لګښت");

    private bool CanReversePostedPurchase() => !IsBusy && SelectedOrder?.Status == "received" &&
        !string.IsNullOrWhiteSpace(CorrectionReason) && ConfirmCorrection &&
        _permissions.HasPermission("purchases.manage") && _permissions.HasPermission("inventory.adjust") &&
        _permissions.HasPermission("accounting.manage");
    private bool CanLoadCorrectionDraft() => !IsBusy && SelectedOrder?.Status == "draft" &&
        _permissions.HasPermission("purchases.manage");
    private bool CanSaveCorrectionDraft() => CanLoadCorrectionDraft() && HasCorrectionDraft &&
        _editingCorrection?.Order.Id == SelectedOrder?.Id && CorrectionLines.Count > 0;
    partial void OnCorrectionReasonChanged(string value) => NotifyCorrectionCommands();
    partial void OnConfirmCorrectionChanged(bool value) => NotifyCorrectionCommands();
    partial void OnCreateCorrectionDraftChanged(bool value) => NotifyCorrectionCommands();
    partial void OnCorrectionMedicineChanged(PurchaseMedicineReferenceItem? value) => NotifyCorrectionCommands();
    partial void OnHasCorrectionDraftChanged(bool value) => NotifyCorrectionCommands();

    private void NotifyCorrectionCommands()
    {
        ReversePostedPurchaseCommand?.NotifyCanExecuteChanged();
        LoadCorrectionDraftCommand?.NotifyCanExecuteChanged();
        SaveCorrectionDraftCommand?.NotifyCanExecuteChanged();
        AddCorrectionLineCommand?.NotifyCanExecuteChanged();
        RemoveCorrectionLineCommand?.NotifyCanExecuteChanged();
    }

    private void ResetCorrectionSelection()
    {
        _editingCorrection = null;
        _correctionRequest = null;
        CorrectionLines.Clear();
        HasCorrectionDraft = false;
        CorrectionMedicine = null;
        CorrectionReason = "";
        ConfirmCorrection = false;
        CreateCorrectionDraft = true;
    }

    private async Task ReversePostedPurchaseAsync()
    {
        if (!CanReversePostedPurchase()) return;
        var id = SelectedOrder!.Id;
        var command = new ReversePostedPurchaseRequest(id, _correctionRequest?.IdempotencyKey ?? Guid.NewGuid().ToString(),
            CorrectionReason.Trim(), CreateCorrectionDraft);
        if (_correctionRequest is not null && _correctionRequest != command)
        {
            StatusMessage = Translate("Retry the original correction request or reload the purchase.", "درخواست اصلی اصلاح را دوباره امتحان یا خرید را بارگیری کنید.", "اصلي سمون بیا هڅه کړئ یا پېرود بیا پرانیزئ.");
            return;
        }
        _correctionRequest = command;
        await ExecuteBusyAsync(async () =>
        {
            var result = await _purchasing.ReversePostedPurchaseAsync(command);
            ResetCorrectionSelection();
            await RefreshSelectedOrderAsync(command.CreateReplacementDraft ? result : id);
            await LoadSupplierSummaryAsync();
            if (command.CreateReplacementDraft && SelectedOrder?.Id == result)
            {
                var draft = await _purchasing.GetOrderAsync(result);
                if (draft is not null && draft.Order.Status == "draft") PopulateCorrectionDraft(draft);
            }
            StatusMessage = Translate("Posted purchase reversed.", "خرید ثبت‌شده برگشت داده شد.", "ثبت شوی پېرود بېرته وګرځول شو.");
        });
    }

    private async Task LoadCorrectionDraftAsync()
    {
        if (!CanLoadCorrectionDraft()) return;
        var id = SelectedOrder!.Id;
        await ExecuteBusyAsync(async () =>
        {
            var draft = await _purchasing.GetOrderAsync(id);
            if (SelectedOrder?.Id == id && draft is not null && draft.Order.Status == "draft")
                PopulateCorrectionDraft(draft);
        });
    }

    private void PopulateCorrectionDraft(PurchaseOrderDetail draft)
    {
        _editingCorrection = draft;
        CorrectionLines.Clear();
        foreach (var line in draft.Lines)
            CorrectionLines.Add(new CorrectionLine(line.MedicineId, line.Description, line.OrderedQuantity,
                line.UnitCost, line.DiscountAmount, line.LandedCostAllocated));
        HasCorrectionDraft = true;
        NotifyCorrectionCommands();
    }

    private void AddCorrectionLine()
    {
        if (CorrectionMedicine is not { } medicine || !HasCorrectionDraft) return;
        CorrectionLines.Add(new CorrectionLine(medicine.Id, medicine.BrandName, 1m, 0m, 0m, 0m));
        NotifyCorrectionCommands();
    }
    private void RemoveCorrectionLine(CorrectionLine? line)
    {
        if (line is not null) CorrectionLines.Remove(line);
        NotifyCorrectionCommands();
    }

    private async Task SaveCorrectionDraftAsync()
    {
        if (!CanSaveCorrectionDraft()) return;
        var draft = _editingCorrection!;
        await ExecuteBusyAsync(async () =>
        {
            var lines = CorrectionLines.Select(x => x.ToRequest()).ToArray();
            await _purchasing.UpdatePurchaseDraftAsync(new UpdatePurchaseDraftRequest(draft.Order.Id, draft.Lines, lines));
            await RefreshSelectedOrderAsync(draft.Order.Id);
            var revised = await _purchasing.GetOrderAsync(draft.Order.Id);
            if (SelectedOrder?.Id == draft.Order.Id && revised is not null) PopulateCorrectionDraft(revised);
            StatusMessage = Translate("Purchase draft saved.", "پیش‌نویس خرید ذخیره شد.", "د پېرود مسوده خوندي شوه.");
        });
    }
    private void NotifyCorrectionLanguage()
    {
        foreach (var property in new[] { nameof(CorrectionTitle), nameof(CorrectionHint), nameof(CorrectionReasonLabel),
            nameof(CorrectionDraftLabel), nameof(CorrectionConfirmLabel), nameof(CorrectionReverseLabel),
            nameof(CorrectionEditLabel), nameof(CorrectionSaveLabel), nameof(CorrectionAddLabel), nameof(CorrectionRemoveLabel),
            nameof(CorrectionMedicineLabel), nameof(CorrectionQuantityLabel), nameof(CorrectionCostLabel),
            nameof(CorrectionDiscountLabel), nameof(CorrectionLandedLabel) }) OnPropertyChanged(property);
    }

    public sealed class CorrectionLine(string medicineId, string medicine, decimal quantity, decimal cost, decimal discount, decimal landed)
    {
        public string MedicineId { get; } = medicineId;
        public string Medicine { get; } = medicine;
        public string Quantity { get; set; } = quantity.ToString("0.####", CultureInfo.InvariantCulture);
        public string Cost { get; set; } = cost.ToString("0.####", CultureInfo.InvariantCulture);
        public string Discount { get; set; } = discount.ToString("0.####", CultureInfo.InvariantCulture);
        public string Landed { get; set; } = landed.ToString("0.####", CultureInfo.InvariantCulture);
        public CreatePurchaseOrderLineRequest ToRequest() => new(MedicineId, Parse(Quantity), Parse(Cost), Parse(Discount), Parse(Landed));
        private static decimal Parse(string text) =>
            decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var result)
                ? result : throw new ArgumentException("Enter a valid non-negative decimal using a decimal point.");
    }
}
