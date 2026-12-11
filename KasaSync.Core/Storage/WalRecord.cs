namespace KasaSync.Core.Storage;

public enum WalEvent : byte
{
    Sale = 1,
    Confirm = 2,
    Acknowledge = 3,
    Replenish = 4,
    ReservedSale = 5,
    StockSnapshot = 6,
    RestockReserve = 7
}

public enum PaymentMode : byte
{
    Cash = 0x01,
    MpesaSimulated = 0x02
}

public enum TransactionStatus : byte
{
    Confirmed = 1,
    PendingPayment = 2
}

public sealed record WalRecord(
    WalEvent Event,
    uint BranchId,
    uint SequenceNumber,
    long TimestampUnixMilliseconds,
    uint SkuId,
    int Quantity,
    long UnitPriceCents,
    PaymentMode PaymentMode,
    TransactionStatus Status,
    string PaymentReference);

public sealed record WalRecovery(
    IReadOnlyList<WalRecord> Records,
    uint HighestSequenceNumber,
    uint HighestAcknowledgedSequence,
    long AckedOffset,
    long ValidLength);
