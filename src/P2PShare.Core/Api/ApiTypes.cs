using System.Text.Json;
using System.Text.Json.Serialization;
using P2PShare.Core.Engine;

namespace P2PShare.Core.Api;

// What goes over the wire between a client and a headless service. Both sides use these same
// types and the same JSON options, so there is one definition of the contract.

public static class ApiJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        // Enums as numbers (the default) keep the wire format the same on both sides; this only
        // makes unknown properties from a newer service not an error.
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
    };
}

/// <summary>The crawler's counters, shown on the Network tab.</summary>
public sealed record CrawlerStats(
    bool IsRunning,
    int NodeCount,
    long QueriesObserved,
    long UniqueInfoHashesObserved,
    long SampleQueriesSent,
    long SampleReplies,
    long SampledInfoHashes);

/// <summary>Everything the status bar and the Network tab show about the running engine.</summary>
public sealed record ServiceStatus(
    CrawlerStats Crawler,
    string DhtState,
    int DhtNodeCount,
    long DownloadRateBps,
    long UploadRateBps,
    long LookupsAttempted,
    long LookupsResolved,
    int LookupsQueued,
    int IndexedTorrents,
    long IndexFileBytes,
    PruneSummary? LastPrune)
{
    public static ServiceStatus Empty { get; } = new(
        new CrawlerStats(false, 0, 0, 0, 0, 0, 0), "Not connected", 0, 0, 0, 0, 0, 0, 0, 0, null);
}

/// <summary>One poll: the status and the transfer list together, so a client asks once a second, not twice.</summary>
public sealed record Overview(ServiceStatus Status, IReadOnlyList<TransferSnapshot> Transfers);

/// <summary>Activity-log entries after a position the client has already seen, and where to ask from next time.</summary>
public sealed record ActivityPage(long Next, IReadOnlyList<ActivityEntry> Entries);

public sealed record DownloadRequest(string Input);

public sealed record ShareRequest(string Path);

public sealed record ShareReply(bool Ok);

public sealed record MagnetReply(string? Magnet);

public sealed record CompactReply(long Before, long After);

public sealed record ApiError(string Error);

/// <summary>Something the service refused or could not do. The message is meant for the user.</summary>
public sealed class ShareClientException : Exception
{
    public ShareClientException(string message) : base(message) { }

    public ShareClientException(string message, Exception inner) : base(message, inner) { }
}
