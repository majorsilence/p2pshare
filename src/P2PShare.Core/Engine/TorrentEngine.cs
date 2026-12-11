using System.Net;
using MonoTorrent;
using MonoTorrent.BEncoding;
using MonoTorrent.Client;
using MonoTorrent.Dht;
using P2PShare.Core.Net;
using P2PShare.Core.Search;

namespace P2PShare.Core.Engine;

public sealed record EngineOptions(
    string DownloadsDirectory,
    string CacheDirectory,
    int ListenPort,
    int DhtPort,
    int MaximumDownloadRateBytesPerSecond,
    int MaximumUploadRateBytesPerSecond,
    // Turn off DHT, UPnP/NAT-PMP and LAN peer discovery. Only meant for tests, which must not
    // reach out to the real network; leave true for the real app.
    bool EnableNetworkDiscovery = true,
    int MaximumHalfOpenConnections = 64,
    int MaximumConnections = 400);

public sealed record FetchedMetadata(string InfoHashHex, string Name, long TotalSize, IReadOnlyList<(string Path, long Length)> Files);

/// <summary>
/// Thin wrapper around MonoTorrent's <see cref="ClientEngine"/>: real BitTorrent download/seed/DHT
/// peer-discovery, plus a narrow metadata-only fetch path used by the search pipeline (given an
/// info-hash the DHT crawler observed, resolve its name/files without committing to a download).
/// </summary>
public sealed class TorrentEngine : IAsyncDisposable
{
    private readonly ClientEngine _engine;
    private readonly HashSet<string> _seedOnlyInfoHashes = new();

    public TorrentEngine(EngineOptions options) : this(options, factories: null, shutdownGrace: null)
    {
    }

    /// <summary>
    /// For tests: <paramref name="factories"/> replaces MonoTorrent's parts (a disk that never
    /// answers, say), <paramref name="shutdownGrace"/> is how long <see cref="DisposeAsync"/>
    /// waits on each of its two steps, and <paramref name="dhtEndPoint"/> turns MonoTorrent's DHT on
    /// with network discovery off (with a DHT from <paramref name="factories"/> that sends nothing).
    /// </summary>
    internal TorrentEngine(EngineOptions options, Factories? factories, TimeSpan? shutdownGrace, IPEndPoint? dhtEndPoint = null)
    {
        _shutdownGrace = shutdownGrace ?? DefaultShutdownGrace;
        Directory.CreateDirectory(options.DownloadsDirectory);
        Directory.CreateDirectory(options.CacheDirectory);
        DhtNodeCachePath = Path.Combine(options.CacheDirectory, DhtNodeCache.FileName);
        dhtEndPoint ??= options.EnableNetworkDiscovery ? new IPEndPoint(IPAddress.Any, options.DhtPort) : null;

        var settings = new EngineSettingsBuilder
        {
            CacheDirectory = options.CacheDirectory,
            ListenEndPoints = new Dictionary<string, IPEndPoint>
            {
                ["ipv4"] = new IPEndPoint(IPAddress.Any, options.ListenPort),
            },
            DhtEndPoint = dhtEndPoint,
            AllowPortForwarding = options.EnableNetworkDiscovery,
            AllowLocalPeerDiscovery = options.EnableNetworkDiscovery,
            // Saved and loaded here instead (see DhtNodeCache for why MonoTorrent's own never worked).
            AutoSaveLoadDhtCache = false,
            AutoSaveLoadFastResume = true,
            AutoSaveLoadMagnetLinkMetadata = true,
            // Search lookups run many torrents at once, each trying to reach peers; the defaults (8
            // half-open, 150 total) make them queue behind each other and mostly time out.
            MaximumHalfOpenConnections = options.MaximumHalfOpenConnections,
            MaximumConnections = options.MaximumConnections,
            MaximumDownloadRate = options.MaximumDownloadRateBytesPerSecond,
            MaximumUploadRate = options.MaximumUploadRateBytesPerSecond,
        }.ToSettings();

        // The engine's DHT, kept hold of: MonoTorrent's public IDht can't save its nodes.
        var given = factories ?? Factories.Default;
        _factories = given;
        _engine = new ClientEngine(settings, given.WithDhtCreator(() => _dht = given.CreateDht()));
        DownloadsDirectory = options.DownloadsDirectory;

        if (dhtEndPoint is not null && _dht is not null)
        {
            // Nodes known last time, used when the DHT starts (with the first torrent or lookup) in place
            // of the public routers; the routers are still asked if too few of them answer.
            if (DhtNodeCache.Read(DhtNodeCachePath) is { } known)
            {
                _dht.Add(new[] { (ReadOnlyMemory<byte>)known });
                LoadedDhtNodes = known.Length / DhtNodeCache.CompactNodeLength;
            }
            _ = SaveDhtNodesPeriodicallyAsync();
        }
    }

    /// <summary>Where the DHT's nodes are kept between runs.</summary>
    internal string DhtNodeCachePath { get; }

    /// <summary>How many nodes from the last run were handed to the DHT at start.</summary>
    internal int LoadedDhtNodes { get; }

    /// <summary>How often the DHT's nodes are saved while running, so a crash or a kill loses little.</summary>
    internal static readonly TimeSpan DhtSaveInterval = TimeSpan.FromMinutes(15);

    private IDhtEngine? _dht;
    private readonly Factories _factories;

    private async Task SaveDhtNodesPeriodicallyAsync()
    {
        try
        {
            while (true)
            {
                await Task.Delay(DhtSaveInterval, _lifetime.Token).ConfigureAwait(false);
                await SaveDhtNodesAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// Writes the nodes the DHT knows now to <see cref="DhtNodeCachePath"/>. Nothing is written when it
    /// knows none (offline, or not started yet), so the last good list is kept.
    /// </summary>
    /// <returns>The number of nodes saved.</returns>
    internal async Task<int> SaveDhtNodesAsync()
    {
        var dht = _dht;
        if (dht is null || dht.Disposed) return 0;
        try
        {
            // Bounded: it runs on the DHT's own thread, which can be busy (see the DHT spin in CLAUDE.md).
            var saved = await dht.SaveNodesAsync().WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            var nodes = DhtNodeCache.FromSaved(saved.Span);
            if (nodes.Length == 0) return 0;
            DhtNodeCache.Write(DhtNodeCachePath, nodes);
            return nodes.Length / DhtNodeCache.CompactNodeLength;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            return 0;
        }
    }

    public string DownloadsDirectory { get; }

    public IDht Dht => _engine.Dht;

    public long TotalDownloadRateBps => _engine.TotalDownloadRate;

    public long TotalUploadRateBps => _engine.TotalUploadRate;

    /// <summary>
    /// Resolves name/size/file-list for an info-hash via the BitTorrent extension protocol
    /// (BEP 9), using whatever peers MonoTorrent's own DHT and peer exchange can find for it.
    /// Many info-hashes seen circulating on the DHT will have few or no reachable peers by the
    /// time we look - that failure is expected and simply means nothing useful to index.
    /// </summary>
    /// <param name="trackers">Public trackers to ask for peers. MonoTorrent puts a magnet link's
    /// trackers in one tier, so a lookup announces to one of them (chosen at random), and to the
    /// next only if that one fails.</param>
    /// <param name="peerHints">Peers already known to have the torrent. They reach MonoTorrent
    /// through <see cref="HintTracker"/>, which then is the lookup's only tracker: in a shared tier
    /// it would be picked only now and then. MonoTorrent's DHT still searches as usual.</param>
    public async Task<FetchedMetadata?> TryFetchMetadataAsync(
        string infoHashHex, TimeSpan timeout, CancellationToken token, IReadOnlyList<string>? trackers = null,
        IReadOnlyList<IPEndPoint>? peerHints = null)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(timeout);
        var hintTracker = peerHints is { Count: > 0 } ? GetHintTracker() : null;
        using var offer = hintTracker?.Offer(infoHashHex, peerHints!);
        try
        {
            // Trackers, where given, are one more place to find peers for a hash the DHT alone
            // often can't.
            IList<string>? announce = hintTracker is not null ? new List<string> { hintTracker.Url }
                : trackers is { Count: > 0 } ? trackers.ToList() : null;
            var magnet = new MagnetLink(InfoHash.FromHex(infoHashHex), null, announce, null, null);
            // MonoTorrent does not always return promptly when this token is cancelled (a lookup that
            // has found peers can take a very long time to wind down, or never do so). Waiting on it
            // directly would pin a worker - and block shutdown - so stop waiting at the deadline and
            // let the engine finish its own cleanup in the background.
            var fetch = _engine.DownloadMetadataAsync(magnet, cts.Token);
            ReadOnlyMemory<byte> metadata;
            try
            {
                metadata = await fetch.WaitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                AbandonLookup(fetch);
                return null;
            }

            var torrent = Torrent.Load(metadata.Span);
            var files = torrent.Files.Select(f => (f.Path, f.Length)).ToList();
            return new FetchedMetadata(infoHashHex, torrent.Name, torrent.Size, files);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch
        {
            return null;
        }
    }

    private static readonly TimeSpan DefaultShutdownGrace = TimeSpan.FromSeconds(8);
    private readonly TimeSpan _shutdownGrace;

    // Opened on the first lookup that has hints, so an engine that never gets any opens no socket.
    private HintTracker? _hintTracker;
    private readonly object _hintTrackerLock = new();
    private bool _disposed;

    private HintTracker? GetHintTracker()
    {
        lock (_hintTrackerLock)
        {
            if (_disposed) return null;
            try { return _hintTracker ??= new HintTracker(); }
            catch (Exception) { return null; } // no loopback socket: look up without the hints
        }
    }

    /// <summary>Times a lookup announced to <see cref="HintTracker"/> and was given at least one peer.</summary>
    public long HintedAnnounces => _hintTracker?.AnnouncesAnswered ?? 0;

    private int _abandonedLookups;

    /// <summary>
    /// Metadata lookups that timed out or were cancelled but whose MonoTorrent-side cleanup has not
    /// finished yet. Normally a handful; a large number means the engine is not cleaning up.
    /// </summary>
    public int AbandonedLookups => Volatile.Read(ref _abandonedLookups);

    private void AbandonLookup(Task fetch)
    {
        if (fetch.IsCompleted)
        {
            _ = fetch.Exception; // observed, so it can't surface later as an unobserved task exception
            return;
        }

        Interlocked.Increment(ref _abandonedLookups);
        fetch.ContinueWith(static (t, state) =>
        {
            Interlocked.Decrement(ref ((TorrentEngine)state!)._abandonedLookups);
            _ = t.Exception;
        }, this, TaskScheduler.Default);
    }

    /// <summary>
    /// Starts downloading a magnet link. Adding something already in the engine is not an error;
    /// the existing transfer is returned.
    /// </summary>
    /// <exception cref="FormatException">The text is not a valid magnet URI.</exception>
    public async Task<TransferSnapshot> AddMagnetAsync(
        string magnetUri, string? saveDirectory = null, IReadOnlyList<string>? trackers = null)
    {
        var magnet = WithTrackers(MagnetLink.Parse(magnetUri), trackers);
        var existing = Find(magnet.InfoHashes.V1OrV2.ToHex());
        if (existing is not null) return ToSnapshot(existing);

        var manager = await _engine.AddAsync(magnet, saveDirectory ?? DownloadsDirectory).ConfigureAwait(false);
        await StartManagerAsync(manager).ConfigureAwait(false);
        return ToSnapshot(manager);
    }

    /// <summary>Starts downloading from a .torrent file on disk. Already-added torrents return the existing transfer.</summary>
    public async Task<TransferSnapshot> AddTorrentFileAsync(
        string torrentPath, string? saveDirectory = null, IReadOnlyList<string>? trackers = null)
    {
        var torrent = await Torrent.LoadAsync(torrentPath).ConfigureAwait(false);
        var existing = Find(torrent.InfoHashes.V1OrV2.ToHex());
        if (existing is not null) return ToSnapshot(existing);

        var manager = await _engine.AddAsync(torrent, saveDirectory ?? DownloadsDirectory).ConfigureAwait(false);

        // A private torrent's own tracker is the only one its swarm wants; leave those alone.
        if (!torrent.IsPrivate) await AddExtraTrackersAsync(manager, torrent, trackers).ConfigureAwait(false);
        await StartManagerAsync(manager).ConfigureAwait(false);
        return ToSnapshot(manager);
    }

    /// <summary>Creates a .torrent from an existing local file or folder and starts seeding it.</summary>
    /// <param name="shareCacheDirectory">
    /// Where each share's .torrent is kept between runs (<see cref="ShareCache"/>), so a share whose files
    /// haven't changed is seeded again without reading them; null builds the torrent every time.
    /// </param>
    public async Task<TransferSnapshot> ShareAsync(
        string sourcePath, string torrentOutputDirectory, IReadOnlyList<string>? trackers = null, string? shareCacheDirectory = null) =>
        (await ShareWithCacheAsync(sourcePath, torrentOutputDirectory, trackers, shareCacheDirectory).ConfigureAwait(false)).Snapshot;

    /// <summary>Times a share's torrent was built by reading its files, for tests and the log.</summary>
    internal int SharesBuilt => Volatile.Read(ref _sharesBuilt);

    private int _sharesBuilt;

    /// <summary>As <see cref="ShareAsync"/>, and whether the torrent kept from last time was used.</summary>
    internal async Task<(TransferSnapshot Snapshot, bool Reused)> ShareWithCacheAsync(
        string sourcePath, string torrentOutputDirectory, IReadOnlyList<string>? trackers, string? shareCacheDirectory)
    {
        var fileSource = new TorrentFileSource(sourcePath);
        var files = fileSource.Files.ToList();
        var cache = shareCacheDirectory is null ? null : new ShareCache(shareCacheDirectory);
        var stamps = ShareCache.Stamp(files);

        var dictionary = cache?.TryGet(sourcePath, fileSource.TorrentName, stamps);
        var reused = dictionary is not null;
        if (dictionary is null)
        {
            var creator = new TorrentCreator(TorrentType.V1Only, _factories) { StoreMD5 = false, StoreSHA1 = true };
            dictionary = await creator.CreateAsync(fileSource).ConfigureAwait(false);
            Interlocked.Increment(ref _sharesBuilt);

            // Kept only if nothing changed while the files were being read; otherwise the next start
            // builds it again.
            if (cache is not null && ShareCache.Stamp(files).SequenceEqual(stamps))
            {
                var built = Torrent.Load(dictionary).InfoHashes.V1OrV2.ToHex();
                if (cache.Save(sourcePath, built, stamps, dictionary) is { } replaced) await ForgetResumeDataAsync(replaced).ConfigureAwait(false);
            }
        }

        // Embedded in the .torrent so that anyone who gets the file can find us through the
        // trackers as well as the DHT. The info-hash does not depend on them, so a kept torrent is
        // given the list as it is now.
        dictionary.Remove("announce");
        dictionary.Remove("announce-list");
        ApplyTrackers(dictionary, trackers);
        var torrent = Torrent.Load(dictionary);

        // Sharing the same thing twice would make the engine throw a duplicate-torrent error.
        var existing = Find(torrent.InfoHashes.V1OrV2.ToHex());
        if (existing is not null) return (ToSnapshot(existing), reused);

        Directory.CreateDirectory(torrentOutputDirectory);
        var torrentPath = Path.Combine(torrentOutputDirectory, $"{torrent.Name}.torrent");
        await File.WriteAllBytesAsync(torrentPath, dictionary.Encode()).ConfigureAwait(false);

        var containingDirectory = Directory.Exists(sourcePath) ? Path.GetDirectoryName(sourcePath.TrimEnd(Path.DirectorySeparatorChar))! : Path.GetDirectoryName(sourcePath)!;
        var manager = await _engine.AddAsync(torrent, containingDirectory).ConfigureAwait(false);
        lock (_seedOnlyInfoHashes) _seedOnlyInfoHashes.Add(manager.InfoHashes.V1OrV2.ToHex());
        await StartManagerAsync(manager).ConfigureAwait(false);
        return (ToSnapshot(manager), reused);
    }

    /// <summary>Deletes the resume data of a share whose files changed: its old torrent won't be seeded again.</summary>
    internal async Task ForgetResumeDataAsync(string infoHashHex)
    {
        if (Find(infoHashHex) is not null) return;
        try
        {
            var hashes = InfoHashes.FromV1(InfoHash.FromHex(infoHashHex));
            await DeleteCacheFileAsync(_engine.Settings.GetFastResumePath(hashes)).ConfigureAwait(false);
        }
        catch (ArgumentException)
        {
        }
    }

    /// <summary>The announce URLs a transfer will use, for tests and diagnostics.</summary>
    internal IReadOnlyList<string> GetTrackerUrls(string infoHashHex) =>
        Find(infoHashHex)?.TrackerManager.Tiers.SelectMany(tier => tier.Trackers).Select(t => t.Uri.ToString()).ToList()
        ?? new List<string>();

    private static MagnetLink WithTrackers(MagnetLink magnet, IReadOnlyList<string>? trackers)
    {
        if (trackers is null || trackers.Count == 0) return magnet;

        var merged = TrackerList.Merge(magnet.AnnounceUrls, trackers); // the link's own trackers keep priority
        if (merged.Count == magnet.AnnounceUrls.Count) return magnet;
        return new MagnetLink(magnet.InfoHashes, magnet.Name, merged, magnet.Webseeds, magnet.Size);
    }

    private static async Task AddExtraTrackersAsync(TorrentManager manager, Torrent torrent, IReadOnlyList<string>? trackers)
    {
        if (trackers is null || trackers.Count == 0) return;

        var known = new HashSet<string>(torrent.AnnounceUrls.SelectMany(tier => tier), StringComparer.OrdinalIgnoreCase);
        foreach (var url in trackers)
        {
            if (known.Contains(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri)) continue;
            try { await manager.TrackerManager.AddTrackerAsync(uri).ConfigureAwait(false); }
            catch (Exception) { /* a tracker MonoTorrent can't use isn't worth failing the download for */ }
        }
    }

    private static void ApplyTrackers(BEncodedDictionary dictionary, IReadOnlyList<string>? trackers)
    {
        if (trackers is null || trackers.Count == 0) return;

        // One tier per tracker, so a client announces to all of them rather than only the first that answers.
        var tiers = new BEncodedList();
        foreach (var url in trackers) tiers.Add(new BEncodedList { new BEncodedString(url) });
        dictionary["announce"] = new BEncodedString(trackers[0]);
        dictionary["announce-list"] = tiers;
    }

    public IReadOnlyList<TransferSnapshot> GetSnapshots() => _engine.Torrents.Select(ToSnapshot).ToList();

    public async Task PauseAsync(string infoHashHex) => await WithManager(infoHashHex, m => m.PauseAsync());

    public async Task ResumeAsync(string infoHashHex) => await WithManager(infoHashHex, StartManagerAsync);

    public async Task StopAsync(string infoHashHex) => await WithManager(infoHashHex, StopManagerAsync);

    public async Task RemoveAsync(string infoHashHex)
    {
        var manager = Find(infoHashHex);
        if (manager is null) return;

        var hashHex = manager.InfoHashes.V1OrV2.ToHex();

        // MonoTorrent refuses to unregister a manager that is still running.
        if (manager.State != TorrentState.Stopped)
            await StopManagerAsync(manager).ConfigureAwait(false);

        // KeepAllData: MonoTorrent would delete its cache files itself, but unguarded and after it has
        // unregistered the torrent, so a busy file would leave the removal half done.
        await _engine.RemoveAsync(manager, RemoveMode.KeepAllData).ConfigureAwait(false);
        await DeleteCacheFileAsync(_engine.Settings.GetFastResumePath(manager.InfoHashes)).ConfigureAwait(false);
        await DeleteCacheFileAsync(manager.MetadataPath).ConfigureAwait(false); // its copy in the cache
        lock (_seedOnlyInfoHashes) _seedOnlyInfoHashes.Remove(hashHex);
    }

    /// <summary>How long a torrent may stay in Starting before <see cref="StartManagerAsync"/> takes it to be stuck.</summary>
    internal TimeSpan StartingGrace { get; set; } = TimeSpan.FromSeconds(5);

    // With the 5 second grace and as long again between tries, about two minutes.
    private const int MaxStartRetries = 12;

    private readonly CancellationTokenSource _lifetime = new();

    /// <summary>
    /// Starts a torrent and watches that it gets going. MonoTorrent saves the resume data of a complete
    /// torrent before it leaves Starting (or Hashing, if it had to be checked), in a task nobody awaits, so if
    /// that file is busy (see <see cref="StopManagerAsync"/>) the write throws unseen and the torrent stays
    /// there for good. A torrent that sticks is stopped and started again, until the file is free or the tries
    /// run out.
    /// </summary>
    private async Task StartManagerAsync(TorrentManager manager)
    {
        await manager.StartAsync().ConfigureAwait(false);
        _ = RestartWhileStuckAsync(manager);
    }

    private async Task RestartWhileStuckAsync(TorrentManager manager)
    {
        try
        {
            for (var retry = 0; await StaysStartingAsync(manager).ConfigureAwait(false); retry++)
            {
                await StopManagerAsync(manager).ConfigureAwait(false);
                if (retry == MaxStartRetries) return; // left Stopped: the user can see that, and start it again

                await Task.Delay(StartingGrace, _lifetime.Token).ConfigureAwait(false);
                if (manager.State != TorrentState.Stopped) return; // the user has done something meanwhile
                await manager.StartAsync().ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // Shutting down, or removed, or stopped by the user at the same moment.
        }
    }

    /// <summary>
    /// True if the torrent stays in Starting for <see cref="StartingGrace"/>; it is normally there for a
    /// moment. A torrent that has to be hashed on the way (no resume file, or an unusable one) is Hashing
    /// until MonoTorrent has saved the new file, so Hashing counts once the hashing is done. False as soon as
    /// the torrent is in any other state.
    /// </summary>
    private async Task<bool> StaysStartingAsync(TorrentManager manager)
    {
        long? since = null;
        while (manager.State is TorrentState.Starting or TorrentState.Hashing)
        {
            if (manager.State == TorrentState.Starting || manager.HashChecked)
            {
                since ??= Environment.TickCount64;
                if (Environment.TickCount64 - since >= (long)StartingGrace.TotalMilliseconds) return true;
            }
            else
            {
                since = null; // still checking the files, which can take a long time
            }
            await Task.Delay(100, _lifetime.Token).ConfigureAwait(false);
        }
        return false;
    }

    /// <summary>
    /// Stops a torrent. MonoTorrent saves its resume data as the last step of stopping and lets a failure
    /// to write that file escape, although the torrent has stopped by then. The file can be busy: it is
    /// saved from several places without a lock, and virus scanners open new files. A lost save only means
    /// more checking or downloading at the next start.
    /// </summary>
    private static async Task StopManagerAsync(TorrentManager manager)
    {
        try
        {
            await manager.StopAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && manager.State == TorrentState.Stopped)
        {
        }
    }

    /// <summary>
    /// Deletes a removed torrent's cache file, waiting up to a second for whatever has it open: left
    /// behind, it would be trusted if the same torrent were added again.
    /// </summary>
    private static async Task DeleteCacheFileAsync(string path)
    {
        for (var attempt = 1; File.Exists(path); attempt++)
        {
            try
            {
                File.Delete(path);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == 10) return;
                await Task.Delay(100).ConfigureAwait(false);
            }
        }
    }

    public void SubscribeToStateChanges(Action callback)
    {
        _engine.StatsUpdate += (_, _) => callback();
    }

    private async Task WithManager(string infoHashHex, Func<TorrentManager, Task> action)
    {
        var manager = Find(infoHashHex);
        if (manager is not null) await action(manager).ConfigureAwait(false);
    }

    private TorrentManager? Find(string infoHashHex) =>
        _engine.Torrents.FirstOrDefault(m => string.Equals(m.InfoHashes.V1OrV2.ToHex(), infoHashHex, StringComparison.OrdinalIgnoreCase));

    private TransferSnapshot ToSnapshot(TorrentManager manager)
    {
        var hashHex = manager.InfoHashes.V1OrV2.ToHex();
        bool seedOnly;
        lock (_seedOnlyInfoHashes) seedOnly = _seedOnlyInfoHashes.Contains(hashHex);
        return new TransferSnapshot(
            hashHex,
            manager.Name,
            manager.Torrent?.Size ?? 0,
            Math.Round(manager.Progress, 1),
            manager.Monitor.DownloadRate,
            manager.Monitor.UploadRate,
            manager.Peers.Available,
            manager.State,
            manager.SavePath,
            seedOnly,
            manager.ContainingDirectory ?? "");
    }

    /// <summary>
    /// A magnet link for a transfer, or null if there is no such transfer. Trackers are included only
    /// for torrents this app is sharing: a downloaded torrent's own tracker URLs can carry a private
    /// passkey, which must not end up on the clipboard.
    /// </summary>
    public string? GetMagnetLink(string infoHashHex)
    {
        var manager = Find(infoHashHex);
        if (manager is null) return null;

        var hashHex = manager.InfoHashes.V1OrV2.ToHex();
        var magnet = SearchIndex.BuildMagnet(hashHex.ToLowerInvariant(), manager.Name);

        bool seedOnly;
        lock (_seedOnlyInfoHashes) seedOnly = _seedOnlyInfoHashes.Contains(hashHex);
        if (!seedOnly) return magnet;

        return magnet + string.Concat(GetTrackerUrls(hashHex).Select(url => $"&tr={Uri.EscapeDataString(url)}"));
    }

    public async ValueTask DisposeAsync()
    {
        _lifetime.Cancel(); // no more restarts of torrents that were stuck while starting, nor periodic saves

        // While the DHT is still running and knows the most: stopping and disposing the engine below can
        // run out of time.
        await SaveDhtNodesAsync().ConfigureAwait(false);

        // MonoTorrent can throw from StopAllAsync (e.g. ObjectDisposedException) when a torrent is
        // still starting or hashing - such as a share resumed at launch when the user closes the
        // window straight away. We're shutting down regardless, so never let that escape.
        // Both calls are bounded: a measurement run with 128 lookups at once never finished
        // shutting down (one thread spun at 100% for a day), and the app's exit waits for this.
        try { await _engine.StopAllAsync(TimeSpan.FromSeconds(5)).WaitAsync(_shutdownGrace).ConfigureAwait(false); }
        catch (Exception) { }

        try { await Task.Run(_engine.Dispose).WaitAsync(_shutdownGrace).ConfigureAwait(false); }
        catch (Exception) { }

        HintTracker? hintTracker;
        lock (_hintTrackerLock)
        {
            _disposed = true;
            hintTracker = _hintTracker;
        }
        if (hintTracker is not null) await hintTracker.DisposeAsync().ConfigureAwait(false);
    }
}
