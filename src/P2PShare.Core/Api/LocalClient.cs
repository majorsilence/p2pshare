using P2PShare.Core.Engine;
using P2PShare.Core.Search;
using P2PShare.Core.Settings;

namespace P2PShare.Core.Api;

/// <summary>The engine running inside this process: every call goes straight to <see cref="P2PShareService"/>.</summary>
public sealed class LocalClient : IShareClient
{
    private readonly P2PShareService _service;
    private readonly bool _ownsService;

    /// <param name="ownsService">Dispose the service when this client is disposed.</param>
    public LocalClient(P2PShareService service, bool ownsService = false)
    {
        _service = service;
        _ownsService = ownsService;
    }

    public P2PShareService Service => _service;

    public bool IsRemote => false;

    public string Description => "this computer";

    public string? Problem => null;

    public AppSettings Settings => _service.Settings;

    public UiState Ui => _service.Settings.Ui;

    public void SaveUi() => _service.Settings.Save();

    public Task SaveSettingsAsync()
    {
        _service.Settings.Save();
        return Task.CompletedTask;
    }

    public ServiceStatus Status => _service.GetStatus();

    public IReadOnlyList<TransferSnapshot> Transfers => _service.Engine.GetSnapshots();

    public Task<MeshSnapshot> GetMeshAsync(CancellationToken token = default) => Task.Run(_service.Crawler.GetMesh, token);

    public void SubscribeToActivity(Action<ActivityEntry> handler) => _service.SubscribeToActivity(handler);

    public Task<IReadOnlyList<SearchResult>> SearchAsync(
        string query, int limit, ContentCategory? category, bool excludeAdult, SearchSort sort, bool descending,
        bool openOnly = false, CancellationToken token = default) =>
        Task.Run<IReadOnlyList<SearchResult>>(
            () => _service.Index.Search(query, limit, category, excludeAdult, sort, descending, openOnly), token);

    public Task<IReadOnlyList<IndexedFile>> GetFilesAsync(string infoHashHex, CancellationToken token = default) =>
        Task.Run(() => _service.Index.GetFiles(infoHashHex), token);

    public Task<TransferSnapshot> AddDownloadAsync(string input) => _service.AddDownloadAsync(input);

    public Task<TransferSnapshot> AddTorrentFileAsync(string path) => _service.AddDownloadAsync(path);

    public Task<TransferSnapshot> AddTorrentAsync(byte[] torrent) => _service.AddTorrentAsync(torrent);

    public Task<bool> ShareAsync(string path) => _service.AddSharedPathAsync(path);

    public Task PauseAsync(string infoHashHex) => _service.Engine.PauseAsync(infoHashHex);

    public Task ResumeAsync(string infoHashHex) => _service.Engine.ResumeAsync(infoHashHex);

    public Task RemoveTransferAsync(string infoHashHex) => _service.RemoveTransferAsync(infoHashHex);

    public Task<string?> GetMagnetLinkAsync(string infoHashHex) => Task.FromResult(_service.Engine.GetMagnetLink(infoHashHex));

    public Task<PruneSummary> PruneIndexAsync() => _service.PruneIndexAsync();

    public Task<(long Before, long After)> CompactIndexAsync() => _service.CompactIndexAsync();

    public ValueTask DisposeAsync() => _ownsService ? _service.DisposeAsync() : ValueTask.CompletedTask;
}
