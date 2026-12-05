using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using MonoTorrent.BEncoding;
using MonoTorrent.Client;
using P2PShare.Core.Dht;
using P2PShare.Core.Engine;
using P2PShare.Core.Net;
using P2PShare.Core.Settings;

namespace P2PShare.Core.Tests;

/// <summary>
/// Peer hints: the sender of a token-checked announce_peer is handed to that torrent's lookup,
/// through a tracker on 127.0.0.1. Everything here stays on loopback.
/// </summary>
public class PeerHintTests
{
    private const string Hash = "0123456789abcdef0123456789abcdef01234567";
    private static IPEndPoint Peer(string address, int port = 6881) => new(IPAddress.Parse(address), port);

    // ---- the store --------------------------------------------------------------------------

    private sealed class Clock
    {
        public DateTime Now = new(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);
    }

    [Fact]
    public void Hints_are_kept_per_torrent_without_duplicates_and_in_any_letter_case()
    {
        var hints = new PeerHints();

        hints.Add(Hash, Peer("203.0.113.5"));
        hints.Add(Hash.ToUpperInvariant(), Peer("203.0.113.5"));
        hints.Add(Hash, Peer("203.0.113.6", 51413));

        Assert.Equal(new[] { Peer("203.0.113.5"), Peer("203.0.113.6", 51413) }, hints.Get(Hash.ToUpperInvariant()));
        Assert.Empty(hints.Get("ffffffffffffffffffffffffffffffffffffffff"));
    }

    [Fact]
    public void Only_the_newest_peers_for_a_torrent_are_kept()
    {
        var hints = new PeerHints();

        for (int i = 1; i <= PeerHints.MaxPeersPerTorrent + 3; i++)
            hints.Add(Hash, Peer($"203.0.113.{i}"));

        var kept = hints.Get(Hash);
        Assert.Equal(PeerHints.MaxPeersPerTorrent, kept.Count);
        Assert.Equal(Peer("203.0.113.4"), kept[0]);
        Assert.Equal(Peer($"203.0.113.{PeerHints.MaxPeersPerTorrent + 3}"), kept[^1]);
    }

    [Fact]
    public void Hints_expire()
    {
        var clock = new Clock();
        var hints = new PeerHints(lifetime: TimeSpan.FromMinutes(30), clock: () => clock.Now);
        hints.Add(Hash, Peer("203.0.113.5"));

        clock.Now += TimeSpan.FromMinutes(29);
        hints.Add(Hash, Peer("203.0.113.6"));
        clock.Now += TimeSpan.FromMinutes(2);

        Assert.Equal(new[] { Peer("203.0.113.6") }, hints.Get(Hash));
        clock.Now += TimeSpan.FromMinutes(30);
        Assert.Empty(hints.Get(Hash));
        Assert.Equal(0, hints.Count);
    }

    [Fact]
    public void A_full_store_sheds_the_torrents_heard_of_longest_ago()
    {
        var clock = new Clock();
        var hints = new PeerHints(capacity: 10, clock: () => clock.Now);

        for (int i = 0; i < 11; i++)
        {
            hints.Add($"{i:x40}", Peer("203.0.113.5"));
            clock.Now += TimeSpan.FromSeconds(1);
        }

        Assert.InRange(hints.Count, 1, 10);
        Assert.Empty(hints.Get($"{0:x40}"));
        Assert.NotEmpty(hints.Get($"{10:x40}"));
    }

    [Fact]
    public void Removing_a_torrent_forgets_its_hints()
    {
        var hints = new PeerHints();
        hints.Add(Hash, Peer("203.0.113.5"));

        hints.Remove(Hash);

        Assert.Empty(hints.Get(Hash));
    }

    [Theory]
    [InlineData("127.0.0.1", 6881)]
    [InlineData("0.0.0.0", 6881)]
    [InlineData("169.254.10.1", 6881)]
    [InlineData("224.0.0.1", 6881)]
    [InlineData("255.255.255.255", 6881)]
    [InlineData("203.0.113.5", 0)]
    [InlineData("2001:db8::1", 6881)]
    public void Addresses_no_real_peer_could_have_are_refused(string address, int port)
    {
        var hints = new PeerHints();

        Assert.False(hints.Add(Hash, Peer(address, port)));
        Assert.Empty(hints.Get(Hash));
    }

    [Fact]
    public void A_peer_on_the_local_network_is_a_real_peer()
    {
        Assert.True(new PeerHints().Add(Hash, Peer("192.168.1.20")));
    }

    // ---- the tracker on 127.0.0.1 ----------------------------------------------------------

    private static async Task<byte[]> AskAsync(UdpClient client, int port, byte[] request)
    {
        await client.SendAsync(request, new IPEndPoint(IPAddress.Loopback, port));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        return (await client.ReceiveAsync(cts.Token)).Buffer;
    }

    private static byte[] ConnectRequest(int transaction)
    {
        var request = new byte[16];
        BinaryPrimitives.WriteInt64BigEndian(request, 0x41727101980);
        BinaryPrimitives.WriteInt32BigEndian(request.AsSpan(8), 0);
        BinaryPrimitives.WriteInt32BigEndian(request.AsSpan(12), transaction);
        return request;
    }

    private static byte[] AnnounceRequest(long connectionId, int transaction, string hash, int numWant = -1)
    {
        var request = new byte[98];
        BinaryPrimitives.WriteInt64BigEndian(request, connectionId);
        BinaryPrimitives.WriteInt32BigEndian(request.AsSpan(8), 1);
        BinaryPrimitives.WriteInt32BigEndian(request.AsSpan(12), transaction);
        Convert.FromHexString(hash).CopyTo(request, 16);
        BinaryPrimitives.WriteInt32BigEndian(request.AsSpan(92), numWant);
        return request;
    }

    private static List<IPEndPoint> PeersIn(byte[] reply)
    {
        var peers = new List<IPEndPoint>();
        for (int offset = 20; offset + 6 <= reply.Length; offset += 6)
            peers.Add(new IPEndPoint(new IPAddress(reply.AsSpan(offset, 4)), BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(offset + 4))));
        return peers;
    }

    [Fact]
    public async Task The_tracker_answers_an_announce_with_the_peers_on_offer()
    {
        await using var tracker = new HintTracker();
        using var client = Net.NewLoopbackClient();
        using var offer = tracker.Offer(Hash, new[] { Peer("203.0.113.5"), Peer("198.51.100.7", 51413) });

        var connected = await AskAsync(client, tracker.Port, ConnectRequest(7));
        Assert.Equal(0, BinaryPrimitives.ReadInt32BigEndian(connected));
        Assert.Equal(7, BinaryPrimitives.ReadInt32BigEndian(connected.AsSpan(4)));
        var connectionId = BinaryPrimitives.ReadInt64BigEndian(connected.AsSpan(8));

        var announced = await AskAsync(client, tracker.Port, AnnounceRequest(connectionId, 8, Hash.ToUpperInvariant()));

        Assert.Equal(1, BinaryPrimitives.ReadInt32BigEndian(announced));
        Assert.Equal(8, BinaryPrimitives.ReadInt32BigEndian(announced.AsSpan(4)));
        Assert.Equal(new[] { Peer("203.0.113.5"), Peer("198.51.100.7", 51413) }, PeersIn(announced));
        Assert.Equal(1, tracker.AnnouncesAnswered);
        Assert.StartsWith("udp://127.0.0.1:", tracker.Url);
    }

    [Fact]
    public async Task A_withdrawn_or_unknown_torrent_gets_no_peers()
    {
        await using var tracker = new HintTracker();
        using var client = Net.NewLoopbackClient();
        var offer = tracker.Offer(Hash, new[] { Peer("203.0.113.5") });
        var connectionId = BinaryPrimitives.ReadInt64BigEndian((await AskAsync(client, tracker.Port, ConnectRequest(1))).AsSpan(8));

        offer.Dispose();
        var afterWithdrawal = await AskAsync(client, tracker.Port, AnnounceRequest(connectionId, 2, Hash));
        var unknown = await AskAsync(client, tracker.Port, AnnounceRequest(connectionId, 3, "ffffffffffffffffffffffffffffffffffffffff"));

        Assert.Empty(PeersIn(afterWithdrawal));
        Assert.Empty(PeersIn(unknown));
        Assert.Equal(0, tracker.AnnouncesAnswered);
    }

    [Fact]
    public async Task A_withdrawn_offer_does_not_take_back_a_newer_one()
    {
        await using var tracker = new HintTracker();
        var first = tracker.Offer(Hash, new[] { Peer("203.0.113.5") });
        using var second = tracker.Offer(Hash, new[] { Peer("203.0.113.6") });

        first.Dispose();

        var connectionId = BinaryPrimitives.ReadInt64BigEndian(tracker.Answer(ConnectRequest(1))!.AsSpan(8));
        Assert.Equal(new[] { Peer("203.0.113.6") }, PeersIn(tracker.Answer(AnnounceRequest(connectionId, 2, Hash))!));
    }

    [Fact]
    public async Task The_tracker_gives_no_more_peers_than_asked_for()
    {
        await using var tracker = new HintTracker();
        using var offer = tracker.Offer(Hash, Enumerable.Range(1, 5).Select(i => Peer($"203.0.113.{i}")));
        var connectionId = BinaryPrimitives.ReadInt64BigEndian(tracker.Answer(ConnectRequest(1))!.AsSpan(8));

        Assert.Equal(2, PeersIn(tracker.Answer(AnnounceRequest(connectionId, 2, Hash, numWant: 2))!).Count);
        Assert.Equal(5, PeersIn(tracker.Answer(AnnounceRequest(connectionId, 3, Hash, numWant: -1))!).Count);
    }

    [Fact]
    public async Task Malformed_or_unconnected_requests_get_no_reply()
    {
        await using var tracker = new HintTracker();
        using var offer = tracker.Offer(Hash, new[] { Peer("203.0.113.5") });

        Assert.Null(tracker.Answer(new byte[5]));
        Assert.Null(tracker.Answer(AnnounceRequest(connectionId: 42, transaction: 1, Hash))); // never connected
        var wrongProtocol = ConnectRequest(1);
        wrongProtocol[0] ^= 0xFF;
        Assert.Null(tracker.Answer(wrongProtocol));
        var connectionId = BinaryPrimitives.ReadInt64BigEndian(tracker.Answer(ConnectRequest(1))!.AsSpan(8));
        Assert.Null(tracker.Answer(AnnounceRequest(connectionId, 1, Hash).AsSpan(0, 60))); // cut short
    }

    // ---- the crawler checks the token ------------------------------------------------------

    [Fact]
    public async Task Only_an_announce_carrying_the_token_we_gave_that_address_counts_as_checked()
    {
        await using var crawler = new DhtCrawler(bootstrapNodes: Array.Empty<(string, int)>());
        var observed = new ConcurrentQueue<InfoHashObservation>();
        crawler.InfoHashObserved += observed.Enqueue;
        await crawler.StartAsync(0, CancellationToken.None);
        using var client = Net.NewLoopbackClient();
        var hash = new BEncodedString(Net.Bytes(20, 0x5A));
        var id = new BEncodedString(Net.Bytes(20, 3));

        var reply = await Net.RoundTripAsync(client, crawler.LocalPort,
            Net.KrpcQuery("get_peers", new BEncodedDictionary { { "id", id }, { "info_hash", hash } }));
        var token = (BEncodedString)((BEncodedDictionary)reply["r"])["token"];

        async Task<bool> AnnounceWith(BEncodedString? withToken)
        {
            var args = new BEncodedDictionary { { "id", id }, { "info_hash", hash }, { "port", new BEncodedNumber(6881) } };
            if (withToken is not null) args.Add("token", withToken);
            while (observed.TryDequeue(out _)) { }
            await Net.RoundTripAsync(client, crawler.LocalPort, Net.KrpcQuery("announce_peer", args));
            return Assert.Single(observed).TokenValid;
        }

        Assert.True(await AnnounceWith(token));
        Assert.False(await AnnounceWith(new BEncodedString("made-up!")));
        Assert.False(await AnnounceWith(null));

        crawler.RotateTokenSecret();
        Assert.True(await AnnounceWith(token)); // still good for one rotation
        crawler.RotateTokenSecret();
        Assert.False(await AnnounceWith(token));
    }

    // ---- the service turns checked announces into hints ------------------------------------

    private static AppSettings OfflineSettings(TempDir dir)
    {
        var settings = AppSettings.Load(dir.Path);
        settings.DownloadsDirectory = dir.File("downloads");
        settings.ListenPort = Net.FreeTcpPort();
        settings.CrawlerPort = 0;
        settings.Trackers = new List<string>(); // the default list is the public trackers
        return settings;
    }

    [Fact]
    public async Task Only_a_checked_announce_for_a_torrent_not_yet_indexed_becomes_a_hint()
    {
        using var dir = new TempDir();
        var indexedHash = "00000000000000000000000000000000000000cc";
        using (var index = new P2PShare.Core.Search.SearchIndex(Path.Combine(dir.Path, "search.db")))
            index.UpsertResolved(new FetchedMetadata(indexedHash, "already indexed", 1, new[] { ("f", 1L) }));
        await using var service = new P2PShareService(OfflineSettings(dir), enableNetwork: false);
        var from = Peer("203.0.113.5", 40000);
        NodeId Id(string hex) => new(Convert.FromHexString(hex));

        service.OnInfoHashObserved(new InfoHashObservation(Id(Hash), ObservationKind.AnnouncePeer, from, 6881, TokenValid: true));
        service.OnInfoHashObserved(new InfoHashObservation(Id("11" + Hash[2..]), ObservationKind.AnnouncePeer, from, 6881, TokenValid: false));
        service.OnInfoHashObserved(new InfoHashObservation(Id("22" + Hash[2..]), ObservationKind.GetPeers, from, null));
        service.OnInfoHashObserved(new InfoHashObservation(Id(indexedHash), ObservationKind.AnnouncePeer, from, 6881, TokenValid: true));

        Assert.Equal(new[] { Peer("203.0.113.5", 6881) }, service.PeerHints.Get(Hash)); // the announced port, not the query's
        Assert.Empty(service.PeerHints.Get("11" + Hash[2..]));
        Assert.Empty(service.PeerHints.Get("22" + Hash[2..]));
        Assert.Empty(service.PeerHints.Get(indexedHash));
        Assert.Equal(1, service.PeerHints.Count);
    }

    // ---- a lookup reaches a hinted peer ----------------------------------------------------

    private static TorrentEngine NewEngine(TempDir dir, string name, int listenPort) => new(new EngineOptions(
        dir.File($"{name}-downloads"), dir.File($"{name}-cache"), listenPort, 0, 0, 0, EnableNetworkDiscovery: false));

    [Fact]
    public async Task A_lookup_with_no_dht_finds_the_metadata_from_a_hinted_peer_and_not_without_one()
    {
        using var dir = new TempDir();
        var file = dir.File("hinted.bin");
        File.WriteAllBytes(file, Enumerable.Range(0, 70_000).Select(i => (byte)(i * 13)).ToArray());

        var seederPort = Net.FreeTcpPort();
        await using var seeder = NewEngine(dir, "seeder", seederPort);
        var shared = await seeder.ShareAsync(file, dir.File("made"));
        Assert.True(await Net.WaitUntilAsync(
            () => seeder.GetSnapshots().Any(s => s.State == TorrentState.Seeding), TimeSpan.FromSeconds(20)));

        // Offline there is no DHT and no tracker, so nothing can be found without the hint...
        await using (var unhinted = NewEngine(dir, "unhinted", Net.FreeTcpPort()))
            Assert.Null(await unhinted.TryFetchMetadataAsync(shared.InfoHashHex, TimeSpan.FromSeconds(4), CancellationToken.None));

        // ...and with it the lookup goes straight to the seeder. (A separate engine: the abandoned
        // lookup above can still be winding down, and MonoTorrent won't take the same torrent twice.)
        await using var looker = NewEngine(dir, "looker", Net.FreeTcpPort());
        var with = await looker.TryFetchMetadataAsync(shared.InfoHashHex, TimeSpan.FromSeconds(20), CancellationToken.None,
            peerHints: new[] { new IPEndPoint(IPAddress.Loopback, seederPort) });

        Assert.NotNull(with);
        Assert.Equal("hinted.bin", with.Name);
        Assert.Equal(70_000, with.TotalSize);
        Assert.True(looker.HintedAnnounces >= 1);
    }
}
