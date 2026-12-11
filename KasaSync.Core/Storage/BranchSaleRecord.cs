namespace KasaSync.Core.Storage;

public enum BranchSaleSyncStatus : byte
{
    PendingSync = 1,
    Synced = 2
}

public sealed record BranchSaleRecord(
    uint SequenceNumber,
    DateTimeOffset TimestampUtc,
    uint SkuId,
    string ProductName,
    int Quantity,
    long TotalCents,
    PaymentMode PaymentMode,
    TransactionStatus Status,
    string PaymentReference,
    BranchSaleSyncStatus SyncStatus)
{
    public string SequenceText => $"#{SequenceNumber}";
    public string TimestampText => TimestampUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    public string ItemAndQuantityText => $"{ProductName} × {Quantity}";
    public string PaymentMethodText => PaymentMode == PaymentMode.Cash ? "Cash" : "M-Pesa";
    public string TotalText => $"KES {TotalCents / 100m:N2}";
    public string SyncStatusText => SyncStatus == BranchSaleSyncStatus.Synced ? "SYNCED" : "PENDING SYNC";
    public bool IsPendingSync => SyncStatus == BranchSaleSyncStatus.PendingSync;
    public bool IsSynced => SyncStatus == BranchSaleSyncStatus.Synced;
}
