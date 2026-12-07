namespace P2PShare.Core;

/// <summary>One line of the activity log shown on the Network tab.</summary>
public sealed record ActivityEntry(DateTime TimeLocal, string Message);

/// <summary>What one pruning pass of the search index did, for the Network tab.</summary>
public sealed record PruneSummary(DateTime TimeLocal, int RemovedByAge, int RemovedByLimit, int Remaining)
{
    public int Removed => RemovedByAge + RemovedByLimit;
}
