namespace KasaSync.Core.Protocol;

public enum BranchMessageCategory : byte
{
    RestockRequest = 1,
    MpesaTillIssue = 2,
    GeneralNote = 3
}

public sealed record BranchMessage(
    uint MessageId,
    uint BranchId,
    DateTimeOffset TimestampUtc,
    BranchMessageCategory Category,
    string Body)
{
    public string BranchName => $"Branch {BranchId}";
    public string BranchBadge => $"BRANCH {BranchId}";
    public string CategoryText => Category switch
    {
        BranchMessageCategory.RestockRequest => "Restock Request",
        BranchMessageCategory.MpesaTillIssue => "M-Pesa / Till Issue",
        BranchMessageCategory.GeneralNote => "General Note",
        _ => "Unknown"
    };
    public string TimestampText => TimestampUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
}

public sealed record BranchMessageStatus(BranchMessage Message, bool Delivered)
{
    public uint MessageId => Message.MessageId;
    public string BranchName => Message.BranchName;
    public string CategoryText => Message.CategoryText;
    public string TimestampText => Message.TimestampText;
    public string Body => Message.Body;
    public string StatusText => Delivered ? "DELIVERED" : "PENDING SYNC";
    public bool IsDelivered => Delivered;
    public bool IsPending => !Delivered;
}
