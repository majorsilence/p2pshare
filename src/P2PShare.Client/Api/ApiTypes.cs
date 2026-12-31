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

/// <summary>One DHT node in the mesh view.</summary>
/// <param name="Id">The first 8 hex digits of its node id. Its address is deliberately not part of this.</param>
/// <param name="Contacted">It wrote to the crawler itself; false when another node only mentioned it.</param>
/// <param name="SecondsAgo">Since it last wrote to us, or was last mentioned.</param>
/// <param name="ToldBy">Position in <see cref="MeshSnapshot.Nodes"/> of the node that mentioned it, or -1.</param>
public sealed record MeshNode(string Id, bool Contacted, double SecondsAgo, int ToldBy);

/// <summary>The crawler's neighbourhood right now: itself, nodes it talks to, and nodes those told it about.</summary>
public sealed record MeshSnapshot(string SelfId, IReadOnlyList<MeshNode> Nodes)
{
    public static MeshSnapshot Empty { get; } = new("", Array.Empty<MeshNode>());
}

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

/// <summary>What a browser sends to log in to a service's web interface (<c>POST /auth/login</c>).</summary>
public sealed record LoginRequest(string? Username, string? Password);

/// <summary>
/// A signed-in browser changing its own password (<c>POST /auth/password</c>). The current one is asked
/// for again, so a browser left signed in can't be used to take the account over.
/// </summary>
public sealed record PasswordChangeRequest(string? Current, string? New);

/// <summary>The headers of the web interface's API calls.</summary>
public static class WebHeaders
{
    /// <summary>Carries the session's secret on every change a browser asks for.</summary>
    public const string Csrf = "X-P2PShare-CSRF";
}

/// <summary>A browser's session has ended (or never was): it has to sign in again.</summary>
public sealed class SignedOutException : ShareClientException
{
    public SignedOutException() : base("Your session has ended. Sign in again.") { }
}

/// <summary>
/// Who is logged in, and the secret that must accompany every change that browser asks for (as the
/// <c>X-P2PShare-CSRF</c> header). Answer to <c>POST /auth/login</c> and <c>GET /auth/session</c>.
/// </summary>
public sealed record SessionInfo(string User, string Csrf);

/// <summary>Something the service refused or could not do. The message is meant for the user.</summary>
public class ShareClientException : Exception
{
    public ShareClientException(string message) : base(message) { }

    public ShareClientException(string message, Exception inner) : base(message, inner) { }
}
