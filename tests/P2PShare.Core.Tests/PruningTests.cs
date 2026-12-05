using System.Globalization;
using System.Net;
using Microsoft.Data.Sqlite;
using P2PShare.Core.Dht;
using P2PShare.Core.Engine;
using P2PShare.Core.Net;
using P2PShare.Core.Search;
using P2PShare.Core.Settings;
using P2PShare.Core.Util;

namespace P2PShare.Core.Tests;

/// <summary>Keeping the search index to a size: what goes, what stays, and that nothing keeps pointing at what went.</summary>
public class PruningTests
{
    private static string Hash(int n) => n.ToString("x40");

    private static void Add(SearchIndex index, int n, string name = "torrent", int fileCount = 1) =>
        index.UpsertResolved(new FetchedMetadata(
            Hash(n), $"{name} {n}", 100,
            Enumerable.Range(0, fileCount).Select(i => ($"folder/file-{i}.bin", 10L)).ToArray()));

    /// <summary>Makes a row look as if it was last seen <paramref name="days"/> ago.</summary>
    private static void Backdate(string path, int n, int days)
    {
        using var raw = new SqliteConnection($"Data Source={path};Pooling=False");
        raw.Open();
        using var cmd = raw.CreateCommand();
        cmd.CommandText = "UPDATE torrents SET last_seen_utc = $when WHERE info_hash = $hash";
        cmd.Parameters.AddWithValue("$when", (DateTime.UtcNow - TimeSpan.FromDays(days)).ToString("o", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$hash", Hash(n));
        cmd.ExecuteNonQuery();
    }

    private static string[] Hashes(SearchIndex index) =>
        index.Search("", limit: 1000).Select(r => r.InfoHashHex).OrderBy(h => h, StringComparer.Ordinal).ToArray();

    // ---- the index ----------------------------------------------------------------------

    [Fact]
    public void Nothing_is_removed_while_the_index_is_within_its_limits()
    {
        using var dir = new TempDir();
        using var index = new SearchIndex(dir.File("search.db"));
        for (var i = 1; i <= 5; i++) Add(index, i);

        Assert.Equal(0, index.Prune(maxTorrents: 5, maxAge: TimeSpan.FromDays(30)).Removed);
        Assert.Equal(0, index.Prune(maxTorrents: 0, maxAge: null).Removed); // no limits at all
        Assert.Equal(5, index.TotalIndexed());
    }

    [Fact]
    public void Over_the_limit_it_trims_to_nine_tenths_so_it_is_not_due_again_straight_away()
    {
        using var dir = new TempDir();
        using var index = new SearchIndex(dir.File("search.db"));
        for (var i = 1; i <= 21; i++) Add(index, i);

        var result = index.Prune(maxTorrents: 20, maxAge: null);

        Assert.Equal(3, result.RemovedByLimit);  // 21 down to 18, which is 90% of 20
        Assert.Equal(18, result.Remaining);
        Assert.Equal(18, index.TotalIndexed());
        Assert.Equal(0, index.Prune(maxTorrents: 20, maxAge: null).Removed);
    }

    [Fact]
    public void When_it_must_choose_dead_torrents_go_first_then_unchecked_ones_and_seeded_ones_last()
    {
        using var dir = new TempDir();
        using var index = new SearchIndex(dir.File("search.db"));
        for (var i = 1; i <= 9; i++) Add(index, i);
        index.RecordScrape(new Dictionary<string, ScrapeCounts>
        {
            [Hash(1)] = new(40, 0, 0), // seeded
            [Hash(2)] = new(0, 0, 0),  // trackers know nobody
            [Hash(3)] = new(2, 0, 0),  // seeded
            [Hash(4)] = new(0, 3, 0),  // nobody seeding
            [Hash(5)] = new(9, 0, 0),  // seeded
            // 6, 7, 8 and 9 have not been checked
        });

        // 9 rows against a limit of 8 trims to 7, so two go.
        var result = index.Prune(maxTorrents: 8, maxAge: null);

        Assert.Equal(new[] { Hash(2), Hash(4) }, result.RemovedHashes.OrderBy(h => h, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void Among_equals_the_least_seen_and_longest_ago_go_first()
    {
        using var dir = new TempDir();
        var path = dir.File("search.db");
        using var index = new SearchIndex(path);
        for (var i = 1; i <= 6; i++) Add(index, i);
        Backdate(path, 3, days: 20);
        Backdate(path, 5, days: 10);
        index.RecordSightings(new Dictionary<string, int> { [Hash(3)] = 5 }); // popular, and seen just now

        // Removing one over a limit of 5 means trimming to 4, so two go: unchecked ones, oldest first.
        var removed = index.Prune(maxTorrents: 5, maxAge: null).RemovedHashes;

        Assert.DoesNotContain(Hash(3), removed); // seen often, so it stays however old it was
        Assert.Contains(Hash(5), removed);
        Assert.Equal(2, removed.Count);
    }

    [Fact]
    public void Torrents_not_seen_for_long_enough_go_and_newer_ones_stay()
    {
        using var dir = new TempDir();
        var path = dir.File("search.db");
        using var index = new SearchIndex(path);
        for (var i = 1; i <= 4; i++) Add(index, i);
        Backdate(path, 1, days: 90);
        Backdate(path, 2, days: 31);
        Backdate(path, 3, days: 5);

        var result = index.Prune(maxTorrents: 0, maxAge: TimeSpan.FromDays(30));

        Assert.Equal(2, result.RemovedByAge);
        Assert.Equal(0, result.RemovedByLimit);
        Assert.Equal(new[] { Hash(3), Hash(4) }, Hashes(index));
    }

    [Fact]
    public void Torrents_on_the_keep_list_survive_both_rules()
    {
        using var dir = new TempDir();
        var path = dir.File("search.db");
        using var index = new SearchIndex(path);
        for (var i = 1; i <= 6; i++) Add(index, i);
        Backdate(path, 1, days: 400);
        Backdate(path, 2, days: 400);
        index.RecordScrape(new Dictionary<string, ScrapeCounts> { [Hash(1)] = new(0, 0, 0) }); // the likeliest to go

        // Hash 1 is protected, in a different letter case than it was stored in.
        var result = index.Prune(maxTorrents: 5, maxAge: TimeSpan.FromDays(30), keep: new[] { Hash(1).ToUpperInvariant() });

        Assert.Contains(Hash(1), Hashes(index));
        Assert.DoesNotContain(Hash(2), Hashes(index)); // the same age, not protected
        Assert.DoesNotContain(Hash(1), result.RemovedHashes);
    }

    [Fact]
    public void Everything_that_reads_the_index_agrees_afterwards()
    {
        using var dir = new TempDir();
        var path = dir.File("search.db");
        using (var index = new SearchIndex(path))
        {
            for (var i = 1; i <= 6; i++) Add(index, i, name: i <= 3 ? "alpha" : "beta");
            for (var i = 1; i <= 3; i++) Backdate(path, i, days: 60);

            var result = index.Prune(maxTorrents: 0, maxAge: TimeSpan.FromDays(30));

            Assert.Equal(3, result.Removed);
            Assert.Equal(3, index.TotalIndexed());
            Assert.Empty(index.Search("alpha"));            // the full-text table no longer has them
            Assert.Equal(3, index.Search("beta").Count);
            Assert.All(result.RemovedHashes, h => Assert.False(index.Contains(h)));
            Assert.Equal(3, index.AllInfoHashes().Count);
        }

        using var reopened = new SearchIndex(path);
        Assert.Equal(3, reopened.TotalIndexed());          // and so does what is on disk
    }

    [Fact]
    public void A_removed_torrent_can_be_indexed_again()
    {
        using var dir = new TempDir();
        var path = dir.File("search.db");
        using var index = new SearchIndex(path);
        Add(index, 1);
        Backdate(path, 1, days: 60);
        index.Prune(maxTorrents: 0, maxAge: TimeSpan.FromDays(30));

        Add(index, 1);

        Assert.Equal(1, index.TotalIndexed());
        Assert.Single(index.Search("torrent"));
    }

    [Fact]
    public void A_cancelled_prune_stops_and_reports_only_what_it_did()
    {
        using var dir = new TempDir();
        var path = dir.File("search.db");
        using var index = new SearchIndex(path);
        for (var i = 1; i <= 3; i++)
        {
            Add(index, i);
            Backdate(path, i, days: 60);
        }
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        var result = index.Prune(maxTorrents: 0, maxAge: TimeSpan.FromDays(30), token: cancelled.Token);

        Assert.Equal(0, result.Removed);
        Assert.Equal(3, index.TotalIndexed());
    }

    [Fact]
    public void Compacting_gives_the_space_of_removed_torrents_back_to_the_disk()
    {
        using var dir = new TempDir();
        var path = dir.File("search.db");
        using var index = new SearchIndex(path);
        for (var i = 1; i <= 120; i++) Add(index, i, fileCount: 200);
        for (var i = 1; i <= 100; i++) Backdate(path, i, days: 60);

        index.Prune(maxTorrents: 0, maxAge: TimeSpan.FromDays(30));
        var before = index.FileSizeBytes();
        index.Compact();
        var after = index.FileSizeBytes();

        Assert.True(before > 0);
        Assert.True(after < before, $"expected the file to shrink, but it went from {before} to {after} bytes");
        Assert.Equal(20, index.TotalIndexed());
        Assert.Equal(20, index.Search("torrent").Count); // still searchable afterwards
    }

    [Fact]
    public void An_expiring_set_can_be_asked_without_being_added_to()
    {
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var set = new ExpiringSet(10, TimeSpan.FromHours(1), () => now);

        Assert.False(set.Contains("a"));
        Assert.False(set.Contains("a")); // asking did not add it
        set.TryAdd("a");
        Assert.True(set.Contains("a"));
        now += TimeSpan.FromHours(2);
        Assert.False(set.Contains("a"));
    }

    // ---- the service ----------------------------------------------------------------------

    private static AppSettings OfflineSettings(TempDir dir)
    {
        var settings = AppSettings.Load(dir.Path);
        settings.DownloadsDirectory = dir.File("downloads");
        settings.ListenPort = Net.FreeTcpPort();
        settings.CrawlerPort = 0;
        settings.Trackers = new List<string>(); // the default list is the public trackers
        return settings;
    }

    private static void Observe(P2PShareService service, int n, ObservationKind kind = ObservationKind.GetPeers) =>
        service.OnInfoHashObserved(new InfoHashObservation(
            new NodeId(Convert.FromHexString(Hash(n))), kind, new IPEndPoint(IPAddress.Loopback, 6881), null));

    private static List<string> Queued(P2PShareService service)
    {
        var queued = new List<string>();
        while (service.ResolutionQueue.TryRead(out var hash)) queued.Add(hash);
        return queued;
    }

    [Fact]
    public async Task The_service_prunes_by_age_forgets_what_it_removed_and_does_not_look_it_up_again()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "search.db");
        using (var index = new SearchIndex(path))
            for (var i = 1; i <= 3; i++) Add(index, i);
        Backdate(path, 1, days: 40);
        Backdate(path, 2, days: 40);

        var settings = OfflineSettings(dir);
        settings.IndexMaxTorrents = 0;
        settings.IndexMaxAgeDays = 30;
        await using var service = new P2PShareService(settings, enableNetwork: false);

        var summary = await service.PruneIndexAsync();

        Assert.Equal(2, summary.RemovedByAge);
        Assert.Equal(1, summary.Remaining);
        Assert.Equal(summary, service.LastPrune);
        Assert.Equal(1, service.Index.TotalIndexed());

        Observe(service, 1);       // pruned a moment ago: not worth putting back
        Observe(service, 3);       // still indexed: counts as a sighting, needs no lookup
        Observe(service, 99);      // a stranger: looked up as usual
        Assert.Equal(new[] { Hash(99) }, Queued(service));
    }

    [Fact]
    public async Task A_limit_below_the_minimum_is_raised_to_it_so_a_typo_cannot_empty_the_index()
    {
        using var dir = new TempDir();
        using (var index = new SearchIndex(Path.Combine(dir.Path, "search.db")))
            for (var i = 1; i <= 10; i++) Add(index, i);

        var settings = OfflineSettings(dir);
        settings.IndexMaxTorrents = 5;
        await using var service = new P2PShareService(settings, enableNetwork: false);

        var summary = await service.PruneIndexAsync();

        Assert.Equal(0, summary.Removed);
        Assert.Equal(10, service.Index.TotalIndexed());
        Assert.Null(service.LastPrune); // a pass that removes nothing is not worth reporting
    }

    [Fact]
    public async Task Downloads_stay_in_the_index_however_old_they_are()
    {
        const string downloaded = "0123456789abcdef0123456789abcdef01234567";
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "search.db");
        using (var index = new SearchIndex(path))
        {
            index.UpsertResolved(new FetchedMetadata(downloaded, "wanted", 100, new[] { ("f", 1L) }));
            Add(index, 1);
        }
        Backdate(path, 1, days: 400);
        using (var raw = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            raw.Open();
            using var cmd = raw.CreateCommand();
            cmd.CommandText = "UPDATE torrents SET last_seen_utc = '2020-01-01T00:00:00.0000000Z' WHERE info_hash = $hash";
            cmd.Parameters.AddWithValue("$hash", downloaded);
            cmd.ExecuteNonQuery();
        }

        var settings = OfflineSettings(dir);
        settings.IndexMaxAgeDays = 30;
        await using var service = new P2PShareService(settings, enableNetwork: false);
        await service.StartAsync();
        await service.AddDownloadAsync($"magnet:?xt=urn:btih:{downloaded}");

        var summary = await service.PruneIndexAsync();

        Assert.Equal(1, summary.RemovedByAge);
        Assert.NotNull(service.Index.Get(downloaded));
        Assert.Null(service.Index.Get(Hash(1)));
    }

    [Fact]
    public async Task The_service_can_compact_the_database()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "search.db");
        using (var index = new SearchIndex(path))
            for (var i = 1; i <= 60; i++) Add(index, i, fileCount: 200);
        for (var i = 1; i <= 50; i++) Backdate(path, i, days: 60);

        var settings = OfflineSettings(dir);
        settings.IndexMaxAgeDays = 30;
        await using var service = new P2PShareService(settings, enableNetwork: false);
        await service.PruneIndexAsync();

        var (before, after) = await service.CompactIndexAsync();

        Assert.True(after < before);
        Assert.Equal(10, service.Index.TotalIndexed());
    }

    // ---- settings -------------------------------------------------------------------------

    [Fact]
    public void The_index_limits_default_to_a_size_cap_and_no_age_limit_and_are_saved()
    {
        using var dir = new TempDir();
        var settings = AppSettings.Load(dir.Path);
        Assert.Equal(AppSettings.DefaultIndexMaxTorrents, settings.IndexMaxTorrents);
        Assert.Equal(0, settings.IndexMaxAgeDays);

        settings.IndexMaxTorrents = 123_456;
        settings.IndexMaxAgeDays = 45;
        settings.Save();

        var loaded = AppSettings.Load(dir.Path);
        Assert.Equal(123_456, loaded.IndexMaxTorrents);
        Assert.Equal(45, loaded.IndexMaxAgeDays);
    }
}
