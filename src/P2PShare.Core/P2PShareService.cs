using System.Collections.Concurrent;
using System.Net;
using System.Threading.Channels;
using P2PShare.Core.Api;
using P2PShare.Core.Dht;
using P2PShare.Core.Engine;
using P2PShare.Core.Net;
using P2PShare.Core.Search;
using P2PShare.Core.Settings;
using P2PShare.Core.Util;

namespace P2PShare.Core;

/// <summary>
/// Wires the pieces together: the DHT crawler observes info-hashes circulating on the public
/// network, a small pool of workers tries to resolve each one's real metadata through the
/// torrent engine, and anything resolved lands in the local search index. This is the only class
/// the UI talks to.
/// </summary>
public sealed class P2PShareService : IAsyncDisposable
{
    private const int AttemptedCapacity = 200_000;
    internal const int ResolutionQueueCapacity = 1000;
    private static readonly TimeSpan WorkerShutdownGrace = TimeSpan.FromSeconds(5);

    // Seeder counts: one batch per round, per tracker. Deliberately unhurried - these are free
    // public services.
    private const int MaxTrackersPerScrape = 8;
    private static readonly TimeSpan ScrapeInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ScrapeMaxAge = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan ScrapeBackoff = TimeSpan.FromMinutes(5);
    private readonly TrackerScraper _scraper = new();

    // Keeping the search index to its limits: checked now and then, and on demand from the Network
    // tab. The first check waits so it doesn't compete with start-up.
    private static readonly TimeSpan PruneFirstDelay = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan PruneInterval = TimeSpan.FromMinutes(10);

    // A removed torrent is still going to be heard of on the network; without a memory of it the
    // next sighting would queue a lookup and put it straight back, undoing the pruning.
    private static readonly TimeSpan PrunedMemory = TimeSpan.FromDays(7);
    private readonly ExpiringSet _pruned = new(AttemptedCapacity, PrunedMemory);
    private readonly SemaphoreSlim _pruneGate = new(1, 1);

    // A hash that timed out may simply have had no reachable peers at that moment; try it again
    // after a while instead of writing it off for the whole session.
    private static readonly TimeSpan RetryAfter = TimeSpan.FromHours(6);
    private static readonly TimeSpan SightingFlushInterval = TimeSpan.FromSeconds(5);

    // The crawler finds hashes faster than lookups can run, so the queue is usually full and sheds
    // its oldest entries. A shed hash was never tried, so it is forgotten again (not left marked
    // as tried for the next six hours) and can be queued the next time it is seen.
    private readonly Channel<string> _resolutionQueue;
    private readonly ExpiringSet _attempted = new(AttemptedCapacity, RetryAfter);
    private readonly int _lookupWorkers;
    private readonly TimeSpan _lookupTimeout;

    // Hashes already in the search index, so re-observing one only bumps its popularity counter
    // (batched below) instead of costing another metadata fetch.
    private readonly HashSet<string> _indexed = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _indexedLock = new();
    private readonly ConcurrentDictionary<string, int> _pendingSightings = new(StringComparer.OrdinalIgnoreCase);

    // Peers that announced a torrent to the crawler, handed to its lookup so it need not find one.
    private readonly PeerHints _peerHints = new();
    private long _lookupsWithHints;
    private long _hintedLookupsResolved;

    private readonly List<Task> _workers = new();
    private readonly bool _enableNetwork;
    private PortMapper? _portMapper;
    private CancellationTokenSource? _cts;
    private long _lookupsAttempted;
    private long _lookupsResolved;

    public AppSettings Settings { get; }
    public DhtCrawler Crawler { get; }
    public TorrentEngine Engine { get; }
    public SearchIndex Index { get; }

    /// <summary>Null until the crawler has started, and always null in offline (test) mode.</summary>
    internal PortMapper? PortMapper => _portMapper;

    /// <summary>Metadata lookups started, resolved, and currently waiting - shown on the Network tab.</summary>
    /// <summary>The last pruning pass that removed anything; null until one has.</summary>
    public PruneSummary? LastPrune => Volatile.Read(ref _lastPrune);
    private PruneSummary? _lastPrune;

    /// <summary>Everything the status bar and the Network tab show, gathered in one go.</summary>
    public ServiceStatus GetStatus() => new(
        new CrawlerStats(
            Crawler.IsRunning, Crawler.NodeCount, Crawler.QueriesObserved, Crawler.UniqueInfoHashesObserved,
            Crawler.SampleQueriesSent, Crawler.SampleReplies, Crawler.SampledInfoHashes),
        Engine.Dht.State.ToString(),
        Engine.Dht.NodeCount,
        Engine.TotalDownloadRateBps,
        Engine.TotalUploadRateBps,
        LookupsAttempted,
        LookupsResolved,
        LookupsQueued,
        Index.TotalIndexed(),
        Index.FileSizeBytes(),
        LastPrune);

    public long LookupsAttempted => Interlocked.Read(ref _lookupsAttempted);
    public long LookupsResolved => Interlocked.Read(ref _lookupsResolved);
    public int LookupsQueued => _resolutionQueue.Reader.Count;

    /// <summary>Lookups that started with peers from an <c>announce_peer</c>, and how many of those found the metadata.</summary>
    public long LookupsWithHints => Interlocked.Read(ref _lookupsWithHints);
    public long HintedLookupsResolved => Interlocked.Read(ref _hintedLookupsResolved);

    internal PeerHints PeerHints => _peerHints;

    /// <summary>The hashes waiting for a lookup; tests drain it, since no worker runs before <see cref="StartAsync"/>.</summary>
    internal ChannelReader<string> ResolutionQueue => _resolutionQueue.Reader;

    /// <summary>
    /// Raised when a lookup ends, with how long it took and whether it found the metadata. For
    /// measuring and for tests; runs on the worker thread, so it must be quick.
    /// </summary>
    internal event Action<TimeSpan, bool>? LookupFinished;

    /// <summary>Raised from background threads; UI code must marshal to its own thread.</summary>
    public event Action<SearchResult>? TorrentIndexed;

    private const int MaxActivityHistory = 300;
    private readonly object _activityLock = new();
    private readonly Queue<ActivityEntry> _activityHistory = new();
    private readonly List<Action<ActivityEntry>> _activitySubscribers = new();

    /// <summary>
    /// Delivers every activity-log entry to <paramref name="handler"/>, starting with the recent
    /// history. Replaying matters because the pipeline starts logging (e.g. "crawler could not
    /// start") before the UI has built the tab that shows it. Handlers run on whatever thread
    /// logged, while an internal lock is held, so they must be quick and must marshal to the UI
    /// thread (post, don't wait) rather than do work themselves.
    /// </summary>
    public void SubscribeToActivity(Action<ActivityEntry> handler)
    {
        lock (_activityLock)
        {
            foreach (var entry in _activityHistory) SafeInvoke(handler, entry);
            _activitySubscribers.Add(handler);
        }
    }

    private void Log(string message)
    {
        var entry = new ActivityEntry(DateTime.Now, message);
        lock (_activityLock)
        {
            _activityHistory.Enqueue(entry);
            while (_activityHistory.Count > MaxActivityHistory) _activityHistory.Dequeue();
            foreach (var subscriber in _activitySubscribers) SafeInvoke(subscriber, entry);
        }
    }

    // A faulty subscriber (say, UI code reached before its window exists) must not break the pipeline.
    private static void SafeInvoke(Action<ActivityEntry> handler, ActivityEntry entry)
    {
        try { handler(entry); }
        catch { /* deliberately ignored */ }
    }

    /// <param name="enableNetwork">
    /// False keeps everything on this machine: no public DHT bootstrap, UPnP or LAN discovery.
    /// Only meant for tests; the app always passes true.
    /// </param>
    public P2PShareService(AppSettings settings, bool enableNetwork = true)
    {
        Settings = settings;
        _enableNetwork = enableNetwork;
        Directory.CreateDirectory(settings.AppDataDirectory);

        _resolutionQueue = Channel.CreateBounded<string>(
            new BoundedChannelOptions(ResolutionQueueCapacity) { FullMode = BoundedChannelFullMode.DropOldest },
            _attempted.Remove);

        // A hand-edited settings.json can hold anything; keep it to values the app can live with.
        _lookupWorkers = Math.Clamp(settings.LookupWorkers, 1, AppSettings.MaxLookupWorkers);
        _lookupTimeout = TimeSpan.FromSeconds(Math.Clamp(settings.LookupTimeoutSeconds, 5, 120));
        var maxConnections = Math.Clamp(settings.MaxConnections, 50, 5000);
        var maxHalfOpen = Math.Clamp(settings.MaxHalfOpenConnections, 8, maxConnections);

        Engine = new TorrentEngine(new EngineOptions(
            settings.DownloadsDirectory,
            Path.Combine(settings.AppDataDirectory, "cache"),
            settings.ListenPort,
            settings.DhtPort,
            settings.MaxDownloadKBps * 1024,
            settings.MaxUploadKBps * 1024,
            EnableNetworkDiscovery: enableNetwork,
            MaximumHalfOpenConnections: maxHalfOpen,
            MaximumConnections: maxConnections));

        Index = new SearchIndex(Path.Combine(settings.AppDataDirectory, "search.db"));
        foreach (var hash in Index.AllInfoHashes()) _indexed.Add(hash);

        Crawler = new DhtCrawler(enableNetwork ? null : Array.Empty<(string, int)>());
        Crawler.InfoHashObserved += OnInfoHashObserved;
        Crawler.Log += Log;
    }

    /// <summary>The tracker list as it is right now, so edits in Settings apply to the next download without a restart.</summary>
    private string[] TrackersSnapshot()
    {
        lock (Settings.SyncRoot) return Settings.Trackers.ToArray();
    }

    private IReadOnlyList<string> LookupTrackers()
    {
        lock (Settings.SyncRoot)
            return Settings.UseTrackersForLookups ? TrackerList.PickForLookup(Settings.Trackers.ToArray()) : Array.Empty<string>();
    }

    private string TorrentsDirectory => Path.Combine(Settings.AppDataDirectory, "torrents");
    private string DownloadedTorrentsDirectory => Path.Combine(TorrentsDirectory, "downloads");

    /// <summary>Each share's .torrent and what it was built from, so a restart doesn't read every shared file again.</summary>
    internal string ShareCacheDirectory => Path.Combine(TorrentsDirectory, "shares");

    /// <summary>
    /// Starts the background pipeline and restores previous sessions' downloads and shares. Never
    /// throws: a failure in one part (say, the crawler's UDP port being taken) is logged and the
    /// rest keeps working, because the UI starts this without awaiting it.
    /// </summary>
    public async Task StartAsync()
    {
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        for (int i = 0; i < _lookupWorkers; i++)
            _workers.Add(Task.Run(() => ResolveWorkerAsync(token)));
        _workers.Add(Task.Run(() => FlushSightingsLoopAsync(token)));
        _workers.Add(Task.Run(() => PruneLoopAsync(token)));
        if (_enableNetwork) _workers.Add(Task.Run(() => ScrapeLoopAsync(token)));

        try
        {
            await Crawler.StartAsync(Settings.CrawlerPort, token).ConfigureAwait(false);
            Log($"DHT crawler listening on UDP {Crawler.LocalPort}");

            // Without a forwarded port, a home router drops most of the queries other nodes send
            // the crawler, and those queries are the search index's only source. Never in offline
            // (test) mode, which must not touch the real router.
            if (_enableNetwork)
            {
                _portMapper = new PortMapper(Crawler.LocalPort, Log);
                _portMapper.Start();
            }
        }
        catch (Exception ex)
        {
            Log(
                $"DHT crawler could not start on UDP {Settings.CrawlerPort} ({ex.Message}). " +
                "The search index will not grow this session; change the crawler port in Settings. Downloads and sharing still work.");
        }

        await RestoreSharesAsync().ConfigureAwait(false);
        await RestoreDownloadsAsync().ConfigureAwait(false);
    }

    private async Task RestoreSharesAsync()
    {
        string[] paths;
        lock (Settings.SyncRoot) paths = Settings.SharedPaths.ToArray();

        foreach (var path in paths)
        {
            try
            {
                var (_, reused) = await Engine.ShareWithCacheAsync(path, TorrentsDirectory, TrackersSnapshot(), ShareCacheDirectory)
                    .ConfigureAwait(false);
                Log(reused ? $"Resumed seeding: {path}" : $"Resumed seeding: {path} (its files changed or were new to this version, so they were read again)");
            }
            catch (Exception ex)
            {
                Log($"Could not resume seeding {path}: {ex.Message}");
            }
        }
    }

    private async Task RestoreDownloadsAsync()
    {
        SavedDownload[] saved;
        lock (Settings.SyncRoot) saved = Settings.Downloads.ToArray();

        foreach (var download in saved)
        {
            try
            {
                var snapshot = await AddToEngineAsync(DownloadSource.Parse(download.Source)).ConfigureAwait(false);
                Log($"Resumed download: {snapshot.Name}");
            }
            catch (Exception ex)
            {
                Log($"Could not resume download {download.InfoHashHex}: {ex.Message}");
            }
        }
    }

    public async Task<bool> AddSharedPathAsync(string path)
    {
        try
        {
            await Engine.ShareAsync(path, TorrentsDirectory, TrackersSnapshot(), ShareCacheDirectory).ConfigureAwait(false);
            lock (Settings.SyncRoot)
            {
                if (!Settings.SharedPaths.Contains(path, StringComparer.OrdinalIgnoreCase))
                {
                    Settings.SharedPaths.Add(path);
                    Settings.Save();
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            Log($"Could not share {path}: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Adds a download from a .torrent file's contents (an upload from a client). The file is written
    /// where only this engine reads it, under a name it picks, and then the usual path takes over (which
    /// keeps its own copy named by the info-hash).
    /// </summary>
    /// <exception cref="ArgumentException">The contents aren't a .torrent file.</exception>
    public async Task<TransferSnapshot> AddTorrentAsync(byte[] torrent)
    {
        var folder = Path.Combine(Settings.AppDataDirectory, "torrents", "uploads");
        Directory.CreateDirectory(folder);
        var temp = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".torrent");
        try
        {
            await File.WriteAllBytesAsync(temp, torrent).ConfigureAwait(false);
            return await AddDownloadAsync(temp).ConfigureAwait(false);
        }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Adds a download from a magnet link, a bare info-hash or a .torrent file path, and remembers
    /// it so it resumes after a restart.
    /// </summary>
    /// <exception cref="ArgumentException">The input isn't something that can be downloaded.</exception>
    public async Task<TransferSnapshot> AddDownloadAsync(string input)
    {
        var source = DownloadSource.Parse(input);
        var snapshot = await AddToEngineAsync(source).ConfigureAwait(false);

        // Keep our own copy of a .torrent so the download still resumes if the original is moved.
        var persistedSource = source.Value;
        if (source.Kind == DownloadSourceKind.TorrentFile)
        {
            Directory.CreateDirectory(DownloadedTorrentsDirectory);
            persistedSource = Path.Combine(DownloadedTorrentsDirectory, snapshot.InfoHashHex.ToLowerInvariant() + ".torrent");
            if (!string.Equals(Path.GetFullPath(source.Value), Path.GetFullPath(persistedSource), StringComparison.OrdinalIgnoreCase))
                File.Copy(source.Value, persistedSource, overwrite: true);
        }

        lock (Settings.SyncRoot)
        {
            if (!Settings.Downloads.Any(d => d.InfoHashHex.Equals(snapshot.InfoHashHex, StringComparison.OrdinalIgnoreCase)))
            {
                Settings.Downloads.Add(new SavedDownload { InfoHashHex = snapshot.InfoHashHex, Source = persistedSource });
                Settings.Save();
            }
        }
        return snapshot;
    }

    private Task<TransferSnapshot> AddToEngineAsync(DownloadSource source) => source.Kind switch
    {
        DownloadSourceKind.TorrentFile => Engine.AddTorrentFileAsync(source.Value, null, TrackersSnapshot()),
        _ => Engine.AddMagnetAsync(source.Value, null, TrackersSnapshot()),
    };

    /// <summary>
    /// Removes a transfer from the engine and forgets it: a download won't resume at the next
    /// start, and a shared item stops being re-shared. Downloaded/shared files on disk are untouched.
    /// </summary>
    public async Task RemoveTransferAsync(string infoHashHex)
    {
        var snapshot = Engine.GetSnapshots()
            .FirstOrDefault(s => s.InfoHashHex.Equals(infoHashHex, StringComparison.OrdinalIgnoreCase));
        await Engine.RemoveAsync(infoHashHex).ConfigureAwait(false);

        lock (Settings.SyncRoot)
        {
            var changed = Settings.Downloads.RemoveAll(d => d.InfoHashHex.Equals(infoHashHex, StringComparison.OrdinalIgnoreCase)) > 0;
            if (snapshot is { IsSeedOnly: true })
            {
                var sharedPath = NormalizePath(Path.Combine(snapshot.SavePath, snapshot.Name));
                changed |= Settings.SharedPaths.RemoveAll(p => NormalizePath(p).Equals(sharedPath, StringComparison.OrdinalIgnoreCase)) > 0;
            }
            if (changed) Settings.Save();
        }

        // A share that stops is forgotten, so sharing it again later reads its files afresh.
        if (snapshot is { IsSeedOnly: true })
            new ShareCache(ShareCacheDirectory).Remove(Path.Combine(snapshot.SavePath, snapshot.Name));
    }

    private static string NormalizePath(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    internal void OnInfoHashObserved(InfoHashObservation observation)
    {
        var hex = observation.InfoHash.ToHex().ToLowerInvariant();

        bool known;
        lock (_indexedLock) known = _indexed.Contains(hex);

        if (known)
        {
            // Already searchable; just count the sighting so popular torrents rank higher. A sample
            // handed to us only proves the torrent exists, so it must not inflate that count.
            if (observation.Kind != ObservationKind.Sample)
                _pendingSightings.AddOrUpdate(hex, 1, static (_, n) => n + 1);
            return;
        }

        // Removed on purpose a little while ago: don't spend a lookup on putting it back.
        if (_pruned.Contains(hex)) return;

        // Someone announcing the torrent has it, so the lookup can go straight to them. Only when
        // the announce carried our token: otherwise the source address may be forged, and the
        // lookup would be sent to connect to whoever the forger named.
        if (observation is { Kind: ObservationKind.AnnouncePeer, TokenValid: true, Port: > 0 and <= 65535 })
            _peerHints.Add(hex, new IPEndPoint(observation.From.Address, observation.Port.Value));

        if (_attempted.TryAdd(hex))
            _resolutionQueue.Writer.TryWrite(hex);
    }

    private async Task PruneLoopAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(PruneFirstDelay, token).ConfigureAwait(false);
            while (true)
            {
                try { await PruneIndexAsync(token).ConfigureAwait(false); }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    Log($"Could not prune the search index: {ex.Message}");
                }

                await Task.Delay(PruneInterval, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// Applies the index's limits from the settings now: removes torrents not seen for too long and,
    /// if the index is over its size limit, the least useful ones. Anything being downloaded or
    /// shared is kept. Also runs by itself every few minutes; one pass at a time.
    /// </summary>
    public async Task<PruneSummary> PruneIndexAsync(CancellationToken token = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _cts?.Token ?? CancellationToken.None);
        await _pruneGate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            int days;
            int configuredMax;
            lock (Settings.SyncRoot) (configuredMax, days) = (Settings.IndexMaxTorrents, Settings.IndexMaxAgeDays);
            var maxTorrents = configuredMax <= 0 ? 0 : Math.Max(configuredMax, AppSettings.MinIndexMaxTorrents);
            TimeSpan? maxAge = days <= 0 ? null : TimeSpan.FromDays(Math.Min(days, AppSettings.MaxIndexMaxAgeDays));

            var keep = Engine.GetSnapshots().Select(s => s.InfoHashHex).ToList();
            lock (Settings.SyncRoot) keep.AddRange(Settings.Downloads.Select(d => d.InfoHashHex));

            var result = await Task.Run(() => Index.Prune(maxTorrents, maxAge, keep, linked.Token)).ConfigureAwait(false);

            // The index no longer has these, so the service must stop treating them as known.
            lock (_indexedLock)
                foreach (var hash in result.RemovedHashes) _indexed.Remove(hash);
            foreach (var hash in result.RemovedHashes) _pruned.TryAdd(hash);

            var summary = new PruneSummary(DateTime.Now, result.RemovedByAge, result.RemovedByLimit, result.Remaining);
            if (result.Removed > 0)
            {
                Volatile.Write(ref _lastPrune, summary);
                var reasons = new List<string>();
                if (result.RemovedByAge > 0) reasons.Add($"{result.RemovedByAge:N0} not seen for {days} day(s)");
                if (result.RemovedByLimit > 0) reasons.Add($"{result.RemovedByLimit:N0} over the limit of {maxTorrents:N0}");
                Log($"Pruned the search index: removed {string.Join(" and ", reasons)}; {result.Remaining:N0} left.");
            }
            return summary;
        }
        finally
        {
            _pruneGate.Release();
        }
    }

    /// <summary>
    /// Rewrites the search database so removed torrents' space is given back to the disk. Returns
    /// the file's size before and after. Searching and new entries wait while it runs.
    /// </summary>
    public async Task<(long Before, long After)> CompactIndexAsync(CancellationToken token = default)
    {
        await _pruneGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var before = Index.FileSizeBytes();
            await Task.Run(Index.Compact, token).ConfigureAwait(false);
            var after = Index.FileSizeBytes();
            Log($"Compacted the search database: {FormatSize(before)} to {FormatSize(after)}.");
            return (before, after);
        }
        finally
        {
            _pruneGate.Release();
        }
    }

    private async Task FlushSightingsLoopAsync(CancellationToken token)
    {
        try
        {
            using var timer = new PeriodicTimer(SightingFlushInterval);
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
                FlushSightings();
        }
        catch (OperationCanceledException) { }
        finally
        {
            FlushSightings();
        }
    }

    private void FlushSightings()
    {
        if (_pendingSightings.IsEmpty) return;

        var batch = new Dictionary<string, int>();
        foreach (var key in _pendingSightings.Keys)
            if (_pendingSightings.TryRemove(key, out var count))
                batch[key] = count;

        try { Index.RecordSightings(batch); }
        catch (Exception ex) { Log($"Could not record popularity counts: {ex.Message}"); }
    }

    /// <summary>
    /// Keeps seeder counts for indexed torrents up to date. It works through the index on its own
    /// schedule and is never triggered by a search, so what you search for stays on this machine.
    /// </summary>
    private async Task ScrapeLoopAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
            while (true)
            {
                var wait = ScrapeInterval;
                try
                {
                    if (await ScrapeOnceAsync(token).ConfigureAwait(false) is null)
                    {
                        Log("No tracker answered a request for seeder counts; trying again in a few minutes.");
                        wait = ScrapeBackoff;
                    }
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    Log($"Could not update seeder counts: {ex.Message}");
                    wait = ScrapeBackoff;
                }

                await Task.Delay(wait, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// One round: asks the trackers about the torrents whose counts are most out of date. Returns
    /// how many were updated (0 if there was nothing to do), or null if no tracker answered.
    /// </summary>
    internal async Task<int?> ScrapeOnceAsync(CancellationToken token)
    {
        string[] trackers;
        lock (Settings.SyncRoot)
        {
            if (!Settings.ScrapeSeederCounts) return 0;
            trackers = Settings.Trackers.ToArray();
        }
        if (trackers.Length == 0) return 0;

        var batch = Index.HashesNeedingScrape(TrackerScraper.MaxHashesPerUdpRequest, ScrapeMaxAge);
        if (batch.Count == 0) return 0;

        if (trackers.Length > MaxTrackersPerScrape)
            trackers = trackers.OrderBy(_ => Random.Shared.Next()).Take(MaxTrackersPerScrape).ToArray();

        var counts = await _scraper.ScrapeAsync(trackers, batch, token).ConfigureAwait(false);
        if (counts.Count == 0) return null;

        Index.RecordScrape(counts);
        return counts.Count;
    }

    private async Task ResolveWorkerAsync(CancellationToken token)
    {
        try
        {
            await foreach (var hex in _resolutionQueue.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                try
                {
                    await ResolveOneAsync(hex, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // One bad torrent (or a transient database error) must not kill the worker.
                    Log($"Could not index {hex[..Math.Min(8, hex.Length)]}...: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task ResolveOneAsync(string hex, CancellationToken token)
    {
        Interlocked.Increment(ref _lookupsAttempted);
        var started = System.Diagnostics.Stopwatch.StartNew();
        var hints = _peerHints.Get(hex);
        if (hints.Count > 0) Interlocked.Increment(ref _lookupsWithHints);
        var metadata = await Engine.TryFetchMetadataAsync(hex, _lookupTimeout, token, LookupTrackers(), hints).ConfigureAwait(false);
        // A lookup cut short by shutdown says nothing about how long lookups take.
        if (!token.IsCancellationRequested) LookupFinished?.Invoke(started.Elapsed, metadata is not null);
        if (metadata is null) return;

        var result = Index.UpsertResolved(metadata);
        lock (_indexedLock) _indexed.Add(hex);
        Interlocked.Increment(ref _lookupsResolved);
        _peerHints.Remove(hex);
        if (hints.Count > 0) Interlocked.Increment(ref _hintedLookupsResolved);

        Log($"Indexed \"{result.Name}\" ({FormatSize(result.TotalSize)}, {result.FileCount} file(s))");
        TorrentIndexed?.Invoke(result);
    }

    public static string FormatSize(long bytes) => TorrentText.FormatSize(bytes);

    public async ValueTask DisposeAsync()
    {
        // Each step is isolated so that one failing can't skip the rest - in particular the index
        // must always be closed, and the workers' final popularity flush must run before that.
        try { _cts?.Cancel(); } catch (ObjectDisposedException) { }
        _resolutionQueue.Writer.TryComplete();

        // Taking the port mapping back out can wait on a slow router, so it runs alongside the rest.
        var mapperStopping = StopPortMapperAsync();

        try { await Crawler.StopAsync().ConfigureAwait(false); }
        catch (Exception ex) { Log($"Crawler did not stop cleanly: {ex.Message}"); }

        // The workers only wait on cancellable operations, so this is normally instant. The limit is
        // a backstop: closing the window must never hang on a background lookup.
        try { await Task.WhenAll(_workers).WaitAsync(WorkerShutdownGrace).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (TimeoutException) { Log("Background lookups were still running at shutdown and were abandoned."); }
        catch (Exception ex) { Log($"Background workers did not stop cleanly: {ex.Message}"); }

        await Engine.DisposeAsync().ConfigureAwait(false);
        await mapperStopping.ConfigureAwait(false);
        _scraper.Dispose();
        Index.Dispose();
    }

    private async Task StopPortMapperAsync()
    {
        if (_portMapper is null) return;
        try { await _portMapper.DisposeAsync().ConfigureAwait(false); }
        catch (Exception ex) { Log($"Port mapping did not shut down cleanly: {ex.Message}"); }
    }
}
