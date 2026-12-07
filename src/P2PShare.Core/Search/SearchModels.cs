namespace P2PShare.Core.Search;

/// <summary>What one pruning pass removed. <see cref="RemovedHashes"/> lets the caller forget them too.</summary>
public sealed record PruneResult(int RemovedByAge, int RemovedByLimit, int Remaining, IReadOnlyList<string> RemovedHashes)
{
    public int Removed => RemovedByAge + RemovedByLimit;

    public static PruneResult None(int remaining) => new(0, 0, remaining, Array.Empty<string>());
}
