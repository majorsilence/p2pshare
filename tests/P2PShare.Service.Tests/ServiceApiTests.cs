using System.Net;
using System.Net.Http.Headers;
using MonoTorrent;
using P2PShare.Core.Api;
using P2PShare.Core.Engine;
using P2PShare.Core.Search;
using P2PShare.Core.Settings;
using P2PShare.Service;

namespace P2PShare.Service.Tests;

/// <summary>The headless service and its remote client, end to end over loopback.</summary>
public class ServiceApiTests
{
    private const string MagnetHash = "0123456789abcdef0123456789abcdef01234567";
    private static readonly string Magnet = $"magnet:?xt=urn:btih:{MagnetHash}&dn=Example";

    private static string Hash(int n) => n.ToString("x40");

    private static void Add(RunningService host, int n, string name, long size = 100) =>
        host.Service.Index.UpsertResolved(new FetchedMetadata(Hash(n), name, size, new[] { ("a.mkv", size) }));

    // ---- who may talk to it ---------------------------------------------------------------

    [Fact]
    public async Task A_client_with_the_token_sees_the_status_and_settings()
    {
        await using var host = await RunningService.StartAsync();
        Add(host, 1, "ocean waves");

        await using var client = await host.ConnectAsync();

        Assert.True(client.IsRemote);
        Assert.Null(client.Problem);
        Assert.Equal(host.Service.Settings.DownloadsDirectory, client.Settings.DownloadsDirectory);
        Assert.Equal(1, client.Status.IndexedTorrents);
        Assert.Equal(host.Service.Settings.IndexMaxTorrents, client.Settings.IndexMaxTorrents);
    }

    [Fact]
    public async Task The_mesh_is_served_to_a_client_and_to_nobody_else()
    {
        await using var host = await RunningService.StartAsync();
        await using var client = await host.ConnectAsync();
        using var http = new HttpClient { BaseAddress = host.Address };

        Assert.Equal(host.Service.Crawler.GetMesh().SelfId, (await client.GetMeshAsync()).SelfId);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("api/mesh")).StatusCode);
    }

    [Fact]
    public async Task A_wrong_token_is_refused_with_a_message_a_person_can_act_on()
    {
        await using var host = await RunningService.StartAsync();

        var ex = await Assert.ThrowsAsync<ShareClientException>(() => host.ConnectAsync("not-the-token-0123456789"));

        Assert.Contains("did not accept the token", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_token_nothing_is_served_and_outside_the_api_there_is_nothing()
    {
        await using var host = await RunningService.StartAsync();
        using var http = new HttpClient { BaseAddress = host.Address };

        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("api/overview")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("api/settings")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.PostAsync("api/shares", new StringContent("{\"path\":\"/\"}"))).StatusCode);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "wrong");
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("api/overview")).StatusCode);

        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", RunningService.Token);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("api/overview")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("swagger")).StatusCode);
    }

    [Fact]
    public async Task A_plain_http_address_on_another_machine_is_refused_before_anything_is_sent()
    {
        var ex = await Assert.ThrowsAsync<ShareClientException>(() =>
            RemoteClient.ConnectAsync(new Uri("http://203.0.113.5:6980"), RunningService.Token));

        Assert.Contains("unprotected", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_token_check_does_not_care_about_length_or_a_prefix()
    {
        Assert.True(ServiceApi.TokenMatches("abcdefghijklmnop", "abcdefghijklmnop"));
        Assert.False(ServiceApi.TokenMatches("abcdefghijklmno", "abcdefghijklmnop"));
        Assert.False(ServiceApi.TokenMatches("abcdefghijklmnopq", "abcdefghijklmnop"));
        Assert.False(ServiceApi.TokenMatches("", "abcdefghijklmnop"));
        Assert.False(ServiceApi.TokenMatches(null, "abcdefghijklmnop"));
    }

    // ---- searching ------------------------------------------------------------------------

    [Fact]
    public async Task Searching_gives_the_same_answers_as_the_index_does_locally()
    {
        await using var host = await RunningService.StartAsync();
        Add(host, 1, "ocean waves", size: 300);
        Add(host, 2, "ocean floor", size: 100);
        Add(host, 3, "desert sands", size: 200);
        await using var client = await host.ConnectAsync();

        var matches = await client.SearchAsync("ocean", 50, null, false, SearchSort.Size, descending: false);
        Assert.Equal(new[] { "ocean floor", "ocean waves" }, matches.Select(r => r.Name));

        var everything = await client.SearchAsync("", 2, null, false, SearchSort.Default, true);
        Assert.Equal(2, everything.Count); // the limit applies

        var software = await client.SearchAsync("", 50, ContentCategory.Software, false, SearchSort.Default, true);
        Assert.Empty(software);
    }

    [Fact]
    public async Task The_file_list_of_a_result_comes_back()
    {
        await using var host = await RunningService.StartAsync();
        Add(host, 1, "ocean waves");
        await using var client = await host.ConnectAsync();

        var files = await client.GetFilesAsync(Hash(1));

        Assert.Equal("a.mkv", Assert.Single(files).Path);
        await Assert.ThrowsAsync<ShareClientException>(() => client.GetFilesAsync("../../etc/passwd"));
    }

    // ---- downloads and shares -------------------------------------------------------------

    [Fact]
    public async Task A_magnet_download_can_be_added_paused_resumed_and_removed()
    {
        await using var host = await RunningService.StartAsync(startEngine: true);
        await using var client = await host.ConnectAsync();

        var added = await client.AddDownloadAsync(Magnet);
        Assert.Equal(MagnetHash, added.InfoHashHex, ignoreCase: true);
        Assert.True(await RunningService.EventuallyAsync(() => client.Transfers.Count == 1), "the transfer list should follow");
        Assert.Single(AppSettings.Load(host.Directory).Downloads); // remembered by the service, not the window

        await client.PauseAsync(MagnetHash);
        await client.ResumeAsync(MagnetHash);

        var link = await client.GetMagnetLinkAsync(MagnetHash);
        Assert.StartsWith($"magnet:?xt=urn:btih:{MagnetHash}", link, StringComparison.Ordinal);
        Assert.DoesNotContain("&tr=", link, StringComparison.Ordinal);

        await client.RemoveTransferAsync(MagnetHash);
        Assert.True(await RunningService.EventuallyAsync(() => client.Transfers.Count == 0));
        Assert.Empty(AppSettings.Load(host.Directory).Downloads);
    }

    [Fact]
    public async Task A_remote_caller_cannot_make_the_service_read_a_path()
    {
        await using var host = await RunningService.StartAsync();
        var existing = host.File("secret.txt");
        await File.WriteAllTextAsync(existing, "not for you");
        await using var client = await host.ConnectAsync();

        foreach (var input in new[] { existing, "/etc/passwd", @"C:\Windows\win.ini", "", "not a thing" })
        {
            var ex = await Assert.ThrowsAsync<ShareClientException>(() => client.AddDownloadAsync(input));
            Assert.Contains("magnet link or an info-hash", ex.Message, StringComparison.Ordinal);
        }
        Assert.Empty(host.Service.Engine.GetSnapshots());
    }

    private static async Task<(string Path, string Hash)> MakeTorrentAsync(RunningService host)
    {
        var data = host.File("sample.bin");
        await File.WriteAllBytesAsync(data, Enumerable.Range(0, 70_000).Select(i => (byte)(i * 7)).ToArray());
        var creator = new TorrentCreator(TorrentType.V1Only) { StoreMD5 = false, StoreSHA1 = true };
        var dictionary = await creator.CreateAsync(new TorrentFileSource(data));
        var path = host.File("sample.torrent");
        await File.WriteAllBytesAsync(path, dictionary.Encode());
        return (path, Torrent.Load(dictionary).InfoHashes.V1OrV2.ToHex());
    }

    [Fact]
    public async Task A_torrent_file_on_the_clients_machine_is_uploaded_and_added()
    {
        await using var host = await RunningService.StartAsync(startEngine: true);
        var (path, hash) = await MakeTorrentAsync(host);
        await using var client = await host.ConnectAsync();

        var added = await client.AddTorrentFileAsync(path);

        Assert.Equal(hash, added.InfoHashHex, ignoreCase: true);
        Assert.Equal("sample.bin", added.Name);
        Assert.Empty(Directory.GetFiles(Path.Combine(host.Directory, "torrents", "uploads"))); // nothing left lying around
    }

    [Fact]
    public async Task Something_that_is_not_a_torrent_is_refused_when_uploaded()
    {
        await using var host = await RunningService.StartAsync();
        var junk = host.File("junk.torrent");
        await File.WriteAllTextAsync(junk, "this is not bencoded");
        await using var client = await host.ConnectAsync();

        var ex = await Assert.ThrowsAsync<ShareClientException>(() => client.AddTorrentFileAsync(junk));

        Assert.Contains("not a valid .torrent", ex.Message, StringComparison.Ordinal);
        Assert.Empty(host.Service.Engine.GetSnapshots());
    }

    [Fact]
    public async Task Sharing_needs_a_full_path_that_exists_on_the_service_machine()
    {
        await using var host = await RunningService.StartAsync(startEngine: true);
        var file = host.File("to-share.bin");
        await File.WriteAllBytesAsync(file, Enumerable.Range(0, 70_000).Select(i => (byte)(i * 3)).ToArray());
        await using var client = await host.ConnectAsync();

        var relative = await Assert.ThrowsAsync<ShareClientException>(() => client.ShareAsync("to-share.bin"));
        Assert.Contains("full path", relative.Message, StringComparison.Ordinal);
        var missing = await Assert.ThrowsAsync<ShareClientException>(() => client.ShareAsync(host.File("nope.bin")));
        Assert.Contains("no such file or folder", missing.Message, StringComparison.Ordinal);

        Assert.True(await client.ShareAsync(file));
        Assert.True(await RunningService.EventuallyAsync(() => client.Transfers.Any(t => t.IsSeedOnly)));
        Assert.Contains(file, AppSettings.Load(host.Directory).SharedPaths);
    }

    // ---- settings, index upkeep, activity -------------------------------------------------

    [Fact]
    public async Task Settings_changed_in_the_window_are_checked_saved_and_kept_by_the_service()
    {
        await using var host = await RunningService.StartAsync();
        await using var client = await host.ConnectAsync();

        client.Settings.MaxDownloadKBps = 500;
        client.Settings.Trackers = new List<string> { "udp://tracker.example.org:1337/announce" };
        await client.SaveSettingsAsync();

        var onDisk = AppSettings.Load(host.Directory);
        Assert.Equal(500, onDisk.MaxDownloadKBps);
        Assert.Equal(new[] { "udp://tracker.example.org:1337/announce" }, onDisk.Trackers);

        client.Settings.ListenPort = 80; // below the usable range
        var ex = await Assert.ThrowsAsync<ShareClientException>(client.SaveSettingsAsync);
        Assert.Contains("port", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(80, AppSettings.Load(host.Directory).ListenPort);
    }

    [Fact]
    public async Task A_client_cannot_change_what_the_service_shares_or_where_it_keeps_its_data()
    {
        await using var host = await RunningService.StartAsync();
        await using var client = await host.ConnectAsync();
        var dataFolder = host.Service.Settings.AppDataDirectory;

        // The settings contract has no field for these, so a hand-made request can't set them either.
        using var http = new HttpClient { BaseAddress = host.Address };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", RunningService.Token);
        var current = ServiceSettings.From(host.Service.Settings);
        var json = System.Text.Json.JsonSerializer.Serialize(current, ApiJson.Options)
            .TrimEnd('}') + ",\"appDataDirectory\":\"C:/elsewhere\",\"sharedPaths\":[\"/\"]}";
        var response = await http.PutAsync("api/settings", new StringContent(json, System.Text.Encoding.UTF8, "application/json"));

        Assert.True(response.IsSuccessStatusCode);
        Assert.Equal(dataFolder, host.Service.Settings.AppDataDirectory);
        Assert.Empty(host.Service.Settings.SharedPaths);
    }

    [Fact]
    public async Task The_index_can_be_pruned_and_compacted_from_the_window()
    {
        await using var host = await RunningService.StartAsync();
        Add(host, 1, "ocean waves");
        await using var client = await host.ConnectAsync();

        var summary = await client.PruneIndexAsync();
        var (before, after) = await client.CompactIndexAsync();

        Assert.Equal(0, summary.Removed);
        Assert.Equal(1, summary.Remaining);
        Assert.True(before > 0 && after > 0);
    }

    [Fact]
    public async Task The_activity_log_reaches_the_window_including_what_happened_before_it_connected()
    {
        await using var host = await RunningService.StartAsync(startEngine: true);
        await using var client = await host.ConnectAsync();

        var lines = new List<string>();
        client.SubscribeToActivity(entry => { lock (lines) lines.Add(entry.Message); });

        Assert.True(await RunningService.EventuallyAsync(() => { lock (lines) return lines.Any(l => l.Contains("DHT crawler listening", StringComparison.Ordinal)); }));
    }

    [Fact]
    public async Task A_service_that_goes_away_is_reported_and_picked_up_again_when_it_returns()
    {
        await using var host = await RunningService.StartAsync();
        Add(host, 1, "ocean waves");
        await using var client = await host.ConnectAsync();
        Assert.Null(client.Problem);

        await host.StopListeningAsync();
        Assert.True(await RunningService.EventuallyAsync(() => client.Problem is not null), "the loss should be noticed");
        Assert.Equal(1, client.Status.IndexedTorrents); // the last figures stay on screen

        await host.ResumeListeningAsync();
        Assert.True(await RunningService.EventuallyAsync(() => client.Problem is null, TimeSpan.FromSeconds(30)), "the service coming back should be noticed");
    }

    [Fact]
    public async Task The_windows_own_state_stays_on_the_windows_machine()
    {
        await using var host = await RunningService.StartAsync();
        await using var client = await host.ConnectAsync();

        client.Ui.WindowWidth = 1234;
        client.SaveUi();

        Assert.True(File.Exists(host.File("client-ui.json")));
        Assert.Equal(1000, host.Service.Settings.Ui.WindowWidth); // the service's copy is untouched
        await using var again = await host.ConnectAsync();
        Assert.Equal(1234, again.Ui.WindowWidth);
    }
}
