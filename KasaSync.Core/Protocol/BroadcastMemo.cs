namespace KasaSync.Core.Protocol;

public enum MemoPriority : byte
{
    Info = 1,
    Urgent = 2
}

public enum MemoTargetBranch : byte
{
    All = 0,
    Branch1 = 1,
    Branch2 = 2,
    Branch3 = 3
}

public sealed record BroadcastMemo(
    uint MemoId,
    DateTimeOffset TimestampUtc,
    MemoPriority Priority,
    string Sender,
    string Title,
    string Body,
    MemoTargetBranch TargetBranch = MemoTargetBranch.All)
{
    public string PriorityText => Priority == MemoPriority.Urgent ? "URGENT" : "INFO";
    public string TargetBranchText => TargetBranch switch
    {
        MemoTargetBranch.All => "ALL BRANCHES",
        MemoTargetBranch.Branch1 => "DIRECT · BRANCH 1",
        MemoTargetBranch.Branch2 => "DIRECT · BRANCH 2",
        MemoTargetBranch.Branch3 => "DIRECT · BRANCH 3",
        _ => "UNKNOWN TARGET"
    };
    public bool IsUrgent => Priority == MemoPriority.Urgent;
    public bool IsInfo => Priority == MemoPriority.Info;
    public string TimestampText => TimestampUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");

    public bool Targets(uint branchId) => TargetBranch switch
    {
        MemoTargetBranch.All => branchId is 1 or 2 or 3,
        MemoTargetBranch.Branch1 => branchId == 1,
        MemoTargetBranch.Branch2 => branchId == 2,
        MemoTargetBranch.Branch3 => branchId == 3,
        _ => false
    };
}
