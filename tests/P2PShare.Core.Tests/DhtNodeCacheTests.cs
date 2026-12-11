using System.Buffers.Binary;
using System.Net;
using MonoTorrent;
using MonoTorrent.BEncoding;
using MonoTorrent.Client;
using MonoTorrent.Connections.Dht;
using MonoTorrent.Dht;
using P2PShare.Core.Engine;

namespace P2PShare.Core.Tests;

/// <summary>
/// MonoTorrent's DHT nodes kept between runs, so a start doesn't bootstrap from the public routers. The
/// DHT here is a stand-in that sends nothing: it hands out a node list when asked to save and records
/// what it is given, so none of this touches the network.
/// </summary>
public class DhtNodeCacheTests
{
    /// <summary>A DHT that knows the nodes it was made with and does nothing else.</summary>
    private sealed class FakeDht : IDhtEngine
    {
        private readonly byte[] _saved;
        private int _starts;

        public FakeDht(byte[] saved) => _saved = saved;

        public List<byte[]> Added { get; } = new();

        public byte[]? StartedWith { get; private set; }

        public int Starts => Volatile.Read(ref _starts);

        public event EventHandler<PeersFoundEventArgs>? PeersFound { add { } remove { } }

        public event EventHandler? StateChanged { add { } remove { } }

        public TimeSpan AnnounceInterval => TimeSpan.FromMinutes(30);
        public bool Disposed { get; private set; }
        public ITransferMonitor Monitor { get; } = new NoTraffic();
        public TimeSpan MinimumAnnounceInterval => TimeSpan.FromMinutes(5);
        public int NodeCount => 0;
        public DhtState State { get; private set; } = DhtState.NotReady;

        public void Add(IEnumerable<ReadOnlyMemory<byte>> nodes) => Added.AddRange(nodes.Select(n => n.ToArray()));
        public void Announce(InfoHash infoHash, int port) { }
        public void GetPeers(InfoHash infoHash) { }
        public Task<ReadOnlyMemory<byte>> SaveNodesAsync() => Task.FromResult<ReadOnlyMemory<byte>>(_saved);
        public Task SetListenerAsync(IDhtListener listener) => Task.CompletedTask;
        public Task StartAsync() => StartAsync(ReadOnlyMemory<byte>.Empty);

        public Task StartAsync(ReadOnlyMemory<byte> initialNodes)
        {
            StartedWith = initialNodes.ToArray();
            State = DhtState.Ready;
            Interlocked.Increment(ref _starts);
            return Task.CompletedTask;
        }

        public Task StopAsync()
        {
            State = DhtState.NotReady;
            return Task.CompletedTask;
        }

        public void Dispose() => Disposed = true;

        private sealed class NoTraffic : ITransferMonitor
        {
            public long BytesSent => 0;
            public long BytesReceived => 0;
            public long DownloadRate => 0;
            public long UploadRate => 0;
        }
    }

    /// <summary>A node in compact form: 20-byte id, IPv4 address, port.</summary>
    private static byte[] Node(byte id, string address, int port)
    {
        var node = new byte[DhtNodeCache.CompactNodeLength];
        node.AsSpan(0, 20).Fill(id);
        IPAddress.Parse(address).GetAddressBytes().CopyTo(node, 20);
        BinaryPrimitives.WriteUInt16BigEndian(node.AsSpan(24), (ushort)port);
        return node;
    }

    /// <summary>What MonoTorrent's <c>DhtEngine.SaveNodesAsync</c> returns: a bencoded list of compact nodes.</summary>
    private static byte[] AsSaved(params byte[][] nodes)
    {
        var list = new BEncodedList();
        foreach (var node in nodes) list.Add(new BEncodedString(node));
        return list.Encode();
    }

    private static TorrentEngine NewEngine(TempDir dir, FakeDht dht) =>
        new(new EngineOptions(dir.File("downloads"), dir.File("cache"), Net.FreeTcpPort(), 0, 0, 0, EnableNetworkDiscovery: false),
            Factories.Default.WithDhtCreator(() => dht), shutdownGrace: TimeSpan.FromSeconds(5),
            dhtEndPoint: new IPEndPoint(IPAddress.Loopback, 0));

    private static readonly byte[] NodeA = Node(1, "198.51.100.7", 6881);
    private static readonly byte[] NodeB = Node(2, "203.0.113.20", 51413);

    // ---- the file -------------------------------------------------------------------------

    [Fact]
    public void What_the_dht_saves_is_turned_into_the_form_it_loads_and_unusable_entries_are_left_out()
    {
        var list = new BEncodedList
        {
            new BEncodedString(NodeA),
            new BEncodedString(new byte[25]),                  // not a compact node
            new BEncodedNumber(7),                              // not a string at all
            new BEncodedString(Node(3, "198.51.100.8", 0)),     // port 0 can't be asked
            new BEncodedString(Node(4, "0.0.0.0", 6881)),       // nor can no address
            new BEncodedString(NodeB),
        };

        Assert.Equal(NodeA.Concat(NodeB).ToArray(), DhtNodeCache.FromSaved(list.Encode()));
        Assert.Empty(DhtNodeCache.FromSaved(new BEncodedList().Encode()));
        Assert.Empty(DhtNodeCache.FromSaved(ReadOnlySpan<byte>.Empty));
        Assert.Empty(DhtNodeCache.FromSaved("not bencoded at all"u8));
    }

    [Fact]
    public void Only_a_file_of_whole_nodes_is_read_back()
    {
        using var dir = new TempDir();
        var path = dir.File("nodes.dat");
        Assert.Null(DhtNodeCache.Read(path));

        DhtNodeCache.Write(path, NodeA.Concat(NodeB).ToArray());
        Assert.Equal(NodeA.Concat(NodeB).ToArray(), DhtNodeCache.Read(path));

        File.WriteAllBytes(path, AsSaved(NodeA, NodeB)); // MonoTorrent's own list form: not ours
        Assert.Null(DhtNodeCache.Read(path));
        File.WriteAllBytes(path, new byte[DhtNodeCache.CompactNodeLength * (DhtNodeCache.MaxNodes + 1)]);
        Assert.Null(DhtNodeCache.Read(path));
        File.WriteAllBytes(path, Array.Empty<byte>());
        Assert.Null(DhtNodeCache.Read(path));
    }

    // ---- the engine -----------------------------------------------------------------------

    [Fact]
    public async Task The_nodes_are_saved_at_shutdown_while_a_lookup_runs_and_handed_to_the_dht_at_the_next_start()
    {
        using var dir = new TempDir();
        var first = new FakeDht(AsSaved(NodeA, NodeB));
        string path;
        using var stop = new CancellationTokenSource();
        Task<FetchedMetadata?> lookup;
        await using (var engine = NewEngine(dir, first))
        {
            path = engine.DhtNodeCachePath;
            Assert.Equal(0, engine.LoadedDhtNodes);
            Assert.Empty(first.Added);

            // A lookup that won't find anything keeps one of MonoTorrent's private torrents running, as
            // the search's lookups always do; that is what stopped MonoTorrent's own save.
            lookup = engine.TryFetchMetadataAsync(new string('c', 40), TimeSpan.FromSeconds(60), stop.Token);
            Assert.True(await Net.WaitUntilAsync(() => first.Starts > 0, TimeSpan.FromSeconds(10)), "the DHT never started");
        } // shut down with the lookup still going
        stop.Cancel();
        Assert.Null(await lookup);

        Assert.Equal(NodeA.Concat(NodeB).ToArray(), File.ReadAllBytes(path));
        Assert.False(File.Exists(dir.File(Path.Combine("cache", "dht_nodes.cache"))), "MonoTorrent's own save should be off");

        var second = new FakeDht(AsSaved());
        await using var restarted = NewEngine(dir, second);
        Assert.Equal(2, restarted.LoadedDhtNodes);
        Assert.Equal(NodeA.Concat(NodeB).ToArray(), Assert.Single(second.Added));
    }

    [Fact]
    public async Task The_nodes_are_saved_while_running_and_a_dht_that_knows_none_leaves_the_last_list_alone()
    {
        using var dir = new TempDir();
        await using (var engine = NewEngine(dir, new FakeDht(AsSaved(NodeA))))
        {
            Assert.Equal(1, await engine.SaveDhtNodesAsync());
            Assert.Equal(NodeA, File.ReadAllBytes(engine.DhtNodeCachePath));
        }

        await using (var engine = NewEngine(dir, new FakeDht(AsSaved())))
        {
            Assert.Equal(0, await engine.SaveDhtNodesAsync());
            Assert.Equal(NodeA, File.ReadAllBytes(engine.DhtNodeCachePath));
        }
        Assert.Equal(NodeA, File.ReadAllBytes(dir.File(Path.Combine("cache", DhtNodeCache.FileName))));
    }

    [Fact]
    public async Task Offline_there_is_no_dht_and_nothing_is_saved()
    {
        using var dir = new TempDir();
        var engine = new TorrentEngine(
            new EngineOptions(dir.File("downloads"), dir.File("cache"), Net.FreeTcpPort(), 0, 0, 0, EnableNetworkDiscovery: false));
        await engine.DisposeAsync();

        Assert.False(File.Exists(engine.DhtNodeCachePath));
    }

    /// <summary>
    /// Why the app saves the nodes itself. MonoTorrent 3.0.2 saves them only in its engine's stop, which
    /// runs when the last of all its torrents stops, and a metadata lookup is one of them. The app stops
    /// its downloads and shares and disposes the engine while cancelled lookups are still winding down
    /// (MonoTorrent doesn't always let them finish promptly), so with the search running the file was
    /// never written. Both runs here follow the app's order; only the lookup differs. (If the second
    /// starts saving, a newer MonoTorrent handles this itself.)
    /// </summary>
    [Fact]
    public async Task MonoTorrent_on_its_own_saves_no_nodes_while_a_lookup_is_running()
    {
        foreach (var lookupRunning in new[] { false, true })
        {
            using var dir = new TempDir();
            var file = Loopback.WriteFile(dir.File("shared.bin"), 50_000, seed: 3);
            var settings = new EngineSettingsBuilder
            {
                CacheDirectory = dir.File("cache"),
                ListenEndPoints = new Dictionary<string, IPEndPoint> { ["ipv4"] = new(IPAddress.Loopback, 0) },
                DhtEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                AllowPortForwarding = false,
                AllowLocalPeerDiscovery = false,
                AutoSaveLoadDhtCache = true,
            }.ToSettings();
            var dht = new FakeDht(AsSaved(NodeA));
            var engine = new ClientEngine(settings, Factories.Default.WithDhtCreator(() => dht));
            var cache = dir.File(Path.Combine("cache", "dht_nodes.cache"));
            using var stop = new CancellationTokenSource();
            Task? lookup = null;
            bool savedByStop;
            try
            {
                var torrent = await new TorrentCreator(TorrentType.V1Only).CreateAsync(new TorrentFileSource(file));
                var share = await engine.AddAsync(Torrent.Load(torrent), dir.Path);
                await share.StartAsync();
                if (lookupRunning)
                    lookup = engine.DownloadMetadataAsync(new MagnetLink(InfoHash.FromHex(new string('d', 40))), stop.Token);
                Assert.True(await Net.WaitUntilAsync(() => dht.Starts > 0 && share.State == TorrentState.Seeding, TimeSpan.FromSeconds(20)));

                await engine.StopAllAsync(); // what TorrentEngine.DisposeAsync does, then Dispose
                savedByStop = File.Exists(cache);
            }
            finally
            {
                engine.Dispose();
                // The lookup's own stop comes after the engine is gone, and can't save any more.
                stop.Cancel();
                if (lookup is not null)
                {
                    try { await lookup.WaitAsync(TimeSpan.FromSeconds(10)); }
                    catch (Exception) { /* how a cancelled lookup ends doesn't matter here */ }
                }
            }

            Assert.Equal(!lookupRunning, savedByStop);
            Assert.Equal(!lookupRunning, File.Exists(cache));
        }
    }
}
