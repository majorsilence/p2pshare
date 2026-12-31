using P2PShare.Core.Engine;
using P2PShare.Core.Search;
using P2PShare.Core.Settings;

namespace P2PShare.Core.Api;

/// <summary>
/// Everything the window needs from the engine, whether the engine runs inside the same process
/// (<see cref="LocalClient"/>) or in a headless service somewhere else (<see cref="RemoteClient"/>).
/// What the window polls once a second (status, transfers) is a property, so a remote client can
/// answer from the last poll instead of waiting on the network; anything that may take a while is
/// a task.
/// </summary>
public interface IShareClient : IAsyncDisposable
{
    /// <summary>True when the engine is on another machine or in another process. Folders, paths and file pickers then refer to the service's side, not this one.</summary>
    bool IsRemote { get; }

    /// <summary>Where the engine runs, for the status bar: "this computer" or the service's address.</summary>
    string Description { get; }

    /// <summary>Why the service can't be reached right now, or null when it can.</summary>
    string? Problem { get; }

    /// <summary>
    /// The service's settings. Local: the live object. Remote: a copy fetched from the service; edit
    /// it and call <see cref="SaveSettingsAsync"/> to send the changes back.
    /// </summary>
    AppSettings Settings { get; }

    /// <summary>The window size, tab and search view. Belongs to this window, so it is never sent to a service.</summary>
    UiState Ui { get; }

    void SaveUi();

    Task SaveSettingsAsync();

    ServiceStatus Status { get; }

    IReadOnlyList<TransferSnapshot> Transfers { get; }

    /// <summary>The DHT nodes around the crawler. Asked for only while the mesh view is showing, so it is not part of the poll.</summary>
    Task<MeshSnapshot> GetMeshAsync(CancellationToken token = default);

    /// <summary>Delivers every activity-log line to <paramref name="handler"/>, recent history first. Handlers run on background threads.</summary>
    void SubscribeToActivity(Action<ActivityEntry> handler);

    Task<IReadOnlyList<SearchResult>> SearchAsync(
        string query, int limit, ContentCategory? category, bool excludeAdult, SearchSort sort, bool descending,
        bool openOnly = false, CancellationToken token = default);

    Task<IReadOnlyList<IndexedFile>> GetFilesAsync(string infoHashHex, CancellationToken token = default);

    /// <summary>Starts a download from a magnet link or an info-hash.</summary>
    Task<TransferSnapshot> AddDownloadAsync(string input);

    /// <summary>Starts a download from a .torrent file on this machine (it is sent to a remote service).</summary>
    Task<TransferSnapshot> AddTorrentFileAsync(string path);

    /// <summary>Starts a download from a .torrent file's contents, as a browser hands them over.</summary>
    Task<TransferSnapshot> AddTorrentAsync(byte[] torrent);

    /// <summary>Shares a file or folder. <paramref name="path"/> is on the machine the engine runs on.</summary>
    Task<bool> ShareAsync(string path);

    Task PauseAsync(string infoHashHex);

    Task ResumeAsync(string infoHashHex);

    Task RemoveTransferAsync(string infoHashHex);

    Task<string?> GetMagnetLinkAsync(string infoHashHex);

    Task<PruneSummary> PruneIndexAsync();

    Task<(long Before, long After)> CompactIndexAsync();
}
