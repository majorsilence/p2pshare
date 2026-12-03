using System.Text.Json;
using MonoTorrent.Client;
using P2PShare.Core.Api;
using P2PShare.Core.Engine;
using P2PShare.Core.Settings;

namespace P2PShare.Core.Tests;

/// <summary>The pieces a window and a headless service share: the token, finding a running service, one engine per folder, the wire types.</summary>
public class HeadlessSupportTests
{
    // ---- the token --------------------------------------------------------------------------

    [Fact]
    public void A_token_is_made_once_kept_and_long_enough_to_be_unguessable()
    {
        using var dir = new TempDir();

        var first = ServiceDiscovery.LoadOrCreateToken(dir.Path);
        var second = ServiceDiscovery.LoadOrCreateToken(dir.Path);

        Assert.Equal(first, second);
        Assert.True(first.Length >= 40);
        Assert.Equal(first, File.ReadAllText(Path.Combine(dir.Path, ServiceDiscovery.TokenFileName)).Trim());
        // Safe to paste into a header or a command line.
        Assert.DoesNotContain('+', first);
        Assert.DoesNotContain('/', first);
        Assert.DoesNotContain('=', first);
    }

    [Fact]
    public void Two_folders_get_different_tokens()
    {
        using var a = new TempDir();
        using var b = new TempDir();

        Assert.NotEqual(ServiceDiscovery.LoadOrCreateToken(a.Path), ServiceDiscovery.LoadOrCreateToken(b.Path));
    }

    [Fact]
    public void On_unix_the_token_file_can_only_be_read_by_its_owner()
    {
        if (OperatingSystem.IsWindows()) return; // permissions there come from the folder's ACL
        using var dir = new TempDir();
        ServiceDiscovery.LoadOrCreateToken(dir.Path);

        var mode = File.GetUnixFileMode(Path.Combine(dir.Path, ServiceDiscovery.TokenFileName));

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
    }

    [Fact]
    public void A_token_from_the_environment_wins_and_must_be_long_enough()
    {
        using var dir = new TempDir();
        var original = Environment.GetEnvironmentVariable(ServiceDiscovery.TokenEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(ServiceDiscovery.TokenEnvironmentVariable, "from-the-environment-0123456789");
            Assert.Equal("from-the-environment-0123456789", ServiceDiscovery.LoadOrCreateToken(dir.Path));
            Assert.False(File.Exists(Path.Combine(dir.Path, ServiceDiscovery.TokenFileName))); // nothing written

            Environment.SetEnvironmentVariable(ServiceDiscovery.TokenEnvironmentVariable, "short");
            Assert.Throws<InvalidOperationException>(() => ServiceDiscovery.LoadOrCreateToken(dir.Path));
        }
        finally
        {
            Environment.SetEnvironmentVariable(ServiceDiscovery.TokenEnvironmentVariable, original);
        }
    }

    // ---- finding a running service -----------------------------------------------------------

    [Fact]
    public void A_running_service_on_this_machine_is_found_with_its_token()
    {
        using var dir = new TempDir();
        ServiceDiscovery.WriteMarker(dir.Path, "http://127.0.0.1:6980");

        var found = ServiceDiscovery.FindLocal(dir.Path);

        Assert.NotNull(found);
        Assert.Equal(new Uri("http://127.0.0.1:6980"), found.Value.Address);
        Assert.Equal(ServiceDiscovery.LoadOrCreateToken(dir.Path), found.Value.Token);

        ServiceDiscovery.RemoveMarker(dir.Path);
        Assert.Null(ServiceDiscovery.FindLocal(dir.Path));
    }

    [Fact]
    public void A_marker_left_by_a_service_that_died_is_ignored()
    {
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, ServiceDiscovery.MarkerFileName),
            JsonSerializer.Serialize(new ServiceMarker("http://127.0.0.1:6980", 2_000_000_000), ApiJson.Options));

        Assert.Null(ServiceDiscovery.FindLocal(dir.Path));
    }

    [Theory]
    [InlineData("http://192.0.2.7:6980")]
    [InlineData("not a url")]
    [InlineData("")]
    public void A_marker_that_does_not_point_at_this_machine_is_ignored(string url)
    {
        // The token is read from the same folder and sent to whatever the marker names, so only
        // this machine's own addresses are believed.
        using var dir = new TempDir();
        File.WriteAllText(
            Path.Combine(dir.Path, ServiceDiscovery.MarkerFileName),
            JsonSerializer.Serialize(new ServiceMarker(url, Environment.ProcessId), ApiJson.Options));

        Assert.Null(ServiceDiscovery.FindLocal(dir.Path));
    }

    [Fact]
    public void A_damaged_marker_is_ignored()
    {
        using var dir = new TempDir();
        File.WriteAllText(Path.Combine(dir.Path, ServiceDiscovery.MarkerFileName), "{ not json");

        Assert.Null(ServiceDiscovery.FindLocal(dir.Path));
    }

    // ---- one engine per folder ---------------------------------------------------------------

    [Fact]
    public void A_data_folder_is_held_by_one_process_at_a_time()
    {
        using var dir = new TempDir();

        var first = InstanceLock.TryAcquire(dir.Path);
        Assert.NotNull(first);
        Assert.Null(InstanceLock.TryAcquire(dir.Path));

        first.Dispose();
        using var again = InstanceLock.TryAcquire(dir.Path);
        Assert.NotNull(again);
    }

    [Fact]
    public void Different_folders_do_not_get_in_each_others_way()
    {
        using var a = new TempDir();
        using var b = new TempDir();

        using var first = InstanceLock.TryAcquire(a.Path);
        using var second = InstanceLock.TryAcquire(b.Path);

        Assert.NotNull(first);
        Assert.NotNull(second);
    }

    // ---- the settings a client may change ----------------------------------------------------

    private static string FullPath(string name) => Path.Combine(Path.GetTempPath(), name);

    private static ServiceSettings Valid() => new()
    {
        DownloadsDirectory = FullPath("p2pshare-downloads"),
        ListenPort = 51413,
        DhtPort = 51414,
        CrawlerPort = 6969,
        MaxDownloadKBps = 100,
        MaxUploadKBps = 50,
        Trackers = new List<string> { "udp://tracker.example.org:1337/announce" },
        UseTrackersForLookups = false,
        ScrapeSeederCounts = false,
        IndexMaxTorrents = 5000,
        IndexMaxAgeDays = 30,
    };

    [Fact]
    public void Settings_survive_the_trip_out_and_back()
    {
        using var dir = new TempDir();
        var settings = AppSettings.Load(dir.Path);
        Valid().ApplyTo(settings);

        var sent = ServiceSettings.From(settings);
        var json = JsonSerializer.Serialize(sent, ApiJson.Options);
        var received = JsonSerializer.Deserialize<ServiceSettings>(json, ApiJson.Options)!;
        var other = AppSettings.Load(Path.Combine(dir.Path, "other"));
        received.ApplyTo(other);

        Assert.Equal(json, JsonSerializer.Serialize(ServiceSettings.From(other), ApiJson.Options));
        Assert.Equal(5000, other.IndexMaxTorrents);
        Assert.Equal(new[] { "udp://tracker.example.org:1337/announce" }, other.Trackers);
    }

    [Theory]
    [InlineData("relative/folder")]
    [InlineData("")]
    public void A_downloads_folder_must_be_a_full_path(string folder)
    {
        using var dir = new TempDir();
        var settings = AppSettings.Load(dir.Path);
        var before = JsonSerializer.Serialize(ServiceSettings.From(settings), ApiJson.Options);
        var update = Valid();
        update.DownloadsDirectory = folder;

        Assert.Throws<ArgumentException>(() => update.ApplyTo(settings));
        Assert.Equal(before, JsonSerializer.Serialize(ServiceSettings.From(settings), ApiJson.Options)); // nothing half-applied
    }

    [Fact]
    public void Values_outside_what_the_app_accepts_are_refused_without_changing_anything()
    {
        using var dir = new TempDir();
        var settings = AppSettings.Load(dir.Path);
        var before = JsonSerializer.Serialize(ServiceSettings.From(settings), ApiJson.Options);

        var edits = new List<Action<ServiceSettings>>
        {
            s => s.ListenPort = 80,
            s => s.DhtPort = 70_000,
            s => s.CrawlerPort = -1,
            s => s.MaxDownloadKBps = -5,
            s => s.MaxUploadKBps = 2_000_000,
            s => s.IndexMaxTorrents = -1,
            s => s.IndexMaxAgeDays = 100_000,
            s => s.Trackers = new List<string> { "ftp://not-a-tracker.example.org/announce" },
        };
        foreach (var edit in edits)
        {
            var update = Valid();
            edit(update);
            Assert.Throws<ArgumentException>(() => update.ApplyTo(settings));
        }

        Assert.Equal(before, JsonSerializer.Serialize(ServiceSettings.From(settings), ApiJson.Options));
    }

    [Fact]
    public void A_client_keeps_a_services_path_even_when_it_looks_odd_to_the_clients_own_system()
    {
        using var dir = new TempDir();
        var mirror = AppSettings.Load(dir.Path);
        var fromLinuxService = Valid();
        fromLinuxService.DownloadsDirectory = "/srv/p2pshare/downloads";

        fromLinuxService.CopyTo(mirror);

        Assert.Equal("/srv/p2pshare/downloads", mirror.DownloadsDirectory);
    }

    // ---- what goes over the wire -------------------------------------------------------------

    [Fact]
    public void The_overview_the_window_polls_keeps_everything_through_json()
    {
        var snapshot = new TransferSnapshot("ab".PadRight(40, 'c'), "Ubuntu", 3_000_000_000, 57.8, 1_000_000, 50_000, 12, TorrentState.Downloading, "/srv/dl", false, "/srv/dl/Ubuntu");
        var prune = new PruneSummary(new DateTime(2026, 12, 3, 14, 5, 0, DateTimeKind.Local), 10, 20, 999);
        var status = new ServiceStatus(
            new CrawlerStats(true, 321, 1_000_000_000_000, 5, 6, 7, 8), "Ready", 99, 111, 222, 3, 2, 1, 66_000, 280_000_000, prune);
        var overview = new Overview(status, new[] { snapshot });

        var json = JsonSerializer.Serialize(overview, ApiJson.Options);
        var back = JsonSerializer.Deserialize<Overview>(json, ApiJson.Options)!;

        Assert.Equal(snapshot, back.Transfers.Single());
        Assert.Equal(status.Crawler, back.Status.Crawler);
        Assert.Equal(status.IndexedTorrents, back.Status.IndexedTorrents);
        Assert.Equal(prune.Removed, back.Status.LastPrune!.Removed);
        Assert.Equal(prune.TimeLocal, back.Status.LastPrune.TimeLocal);
    }

    [Fact]
    public void A_newer_service_sending_extra_fields_does_not_break_an_older_window()
    {
        var json = """{"input":"magnet:?xt=urn:btih:abc","somethingNew":{"x":1}}""";

        var request = JsonSerializer.Deserialize<DownloadRequest>(json, ApiJson.Options);

        Assert.Equal("magnet:?xt=urn:btih:abc", request!.Input);
    }
}
