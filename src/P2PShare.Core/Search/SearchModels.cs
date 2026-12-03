namespace P2PShare.Core.Search;

public sealed record IndexedFile(string Path, long Length);

/// <summary>
/// What a result list is ordered by. <see cref="Default"/> ranks by seeders when there is a query and
/// lists the most recently seen first when there isn't.
/// </summary>
public enum SearchSort
{
    Default,
    Name,
    Category,
    Size,
    Seeders,
    Leechers,
    Files,
    Seen,
    FirstSeen,
}

/// <summary>What one pruning pass removed. <see cref="RemovedHashes"/> lets the caller forget them too.</summary>
public sealed record PruneResult(int RemovedByAge, int RemovedByLimit, int Remaining, IReadOnlyList<string> RemovedHashes)
{
    public int Removed => RemovedByAge + RemovedByLimit;

    public static PruneResult None(int remaining) => new(0, 0, remaining, Array.Empty<string>());
}

public sealed record SearchResult(
    string InfoHashHex,
    string Name,
    long TotalSize,
    int FileCount,
    DateTime FirstSeenUtc,
    DateTime LastSeenUtc,
    int SeenCount,
    string Magnet,
    ContentCategory Category = ContentCategory.Other,
    // From tracker scrapes; null until a tracker has answered for this torrent. Zero means trackers
    // know no peers, which doesn't rule out finding some over the DHT.
    int? Seeders = null,
    int? Leechers = null);
