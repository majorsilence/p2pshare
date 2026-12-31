using System.Text.Json;
using Majorsilence.Forms;
using Majorsilence.Forms.Headless;
using MonoTorrent.Client;
using P2PShare.Core;
using P2PShare.Core.Api;
using P2PShare.Core.Engine;
using P2PShare.Core.Search;
using P2PShare.Core.Settings;
using P2PShare.Desktop;
using P2PShare.Desktop.Tabs;

namespace P2PShare.Desktop.Tests;

/// <summary>
/// The window against an engine that is somewhere else. A stand-in client answers instead of a
/// service, so these check what the window does with a remote client's answers, not the network.
/// </summary>
public class HeadlessWindowTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "p2pshare-ui-tests", Guid.NewGuid().ToString("N"));

    static HeadlessWindowTests() => HeadlessRenderer.Use();

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private sealed class StubClient : IShareClient
    {
        public bool IsRemote => true;
        public string Description => "http://stub.example.org:6980";
        public string? Problem { get; set; }
        public AppSettings Settings { get; } = new() { AppDataDirectory = Path.GetTempPath() };
        public UiState Ui { get; } = new();
        public int UiSaves { get; private set; }
        public int SettingsSaves { get; private set; }
        public int Prunes { get; private set; }
        public ServiceStatus Status { get; set; } = ServiceStatus.Empty;
        public IReadOnlyList<TransferSnapshot> Transfers { get; set; } = Array.Empty<TransferSnapshot>();
        public Task<MeshSnapshot> GetMeshAsync(CancellationToken token = default) => Task.FromResult(MeshSnapshot.Empty);
        public List<SearchResult> Results { get; } = new();

        public void SaveUi() => UiSaves++;
        public Task SaveSettingsAsync() { SettingsSaves++; return Task.CompletedTask; }
        public void SubscribeToActivity(Action<ActivityEntry> handler) => handler(new ActivityEntry(DateTime.Now, "stub says hello"));

        public Task<IReadOnlyList<SearchResult>> SearchAsync(
            string query, int limit, ContentCategory? category, bool excludeAdult, SearchSort sort, bool descending,
            bool openOnly = false, CancellationToken token = default) =>
            Task.FromResult<IReadOnlyList<SearchResult>>(Results.Where(r => r.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList());

        public Task<IReadOnlyList<IndexedFile>> GetFilesAsync(string infoHashHex, CancellationToken token = default) =>
            Task.FromResult<IReadOnlyList<IndexedFile>>(new[] { new IndexedFile("remote.txt", 1) });

        public Task<TransferSnapshot> AddDownloadAsync(string input) => throw new NotSupportedException();
        public Task<TransferSnapshot> AddTorrentFileAsync(string path) => throw new NotSupportedException();
        public Task<TransferSnapshot> AddTorrentAsync(byte[] torrent) => throw new NotSupportedException();
        public Task<bool> ShareAsync(string path) => Task.FromResult(true);
        public Task PauseAsync(string infoHashHex) => Task.CompletedTask;
        public Task ResumeAsync(string infoHashHex) => Task.CompletedTask;
        public Task RemoveTransferAsync(string infoHashHex) => Task.CompletedTask;
        public Task<string?> GetMagnetLinkAsync(string infoHashHex) => Task.FromResult<string?>("magnet:?xt=urn:btih:" + infoHashHex);

        public Task<PruneSummary> PruneIndexAsync()
        {
            Prunes++;
            return Task.FromResult(new PruneSummary(DateTime.Now, 0, 7, 100));
        }

        public Task<(long Before, long After)> CompactIndexAsync() => Task.FromResult((2_000L, 1_000L));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static TransferSnapshot Download(string name, bool seed = false) =>
        new(new string('a', 40), name, 1_000, 10, 0, 0, 3, TorrentState.Downloading, "/srv/dl", seed, "/srv/dl/" + name);

    private static Form Host(Control control)
    {
        var form = new Form();
        control.Dock = DockStyle.Fill;
        form.Controls.Add(control);
        HeadlessRenderer.CapturePng(form, 1000, 600);
        return form;
    }

    private static IEnumerable<Control> Descendants(Control root)
    {
        foreach (Control child in root.Controls)
        {
            yield return child;
            foreach (var deeper in Descendants(child)) yield return deeper;
        }
    }

    private static string[] Rows(Control tab) =>
        Descendants(tab).OfType<ListView>().Single().Items.Cast<ListViewItem>().Select(i => i.Text).ToArray();

    // ---- the window ------------------------------------------------------------------------

    [Fact]
    public void The_window_says_which_service_it_is_connected_to_and_when_that_is_lost()
    {
        var stub = new StubClient { Status = ServiceStatus.Empty with { IndexedTorrents = 1234 } };
        using var form = new MainForm(stub);

        form.RefreshStatusBar();
        Assert.Contains("http://stub.example.org:6980", form.Text, StringComparison.Ordinal);
        Assert.Equal("Connected to http://stub.example.org:6980", form.ConnectionText);

        stub.Problem = "Can't reach the service (connection refused).";
        form.RefreshStatusBar();
        Assert.StartsWith("Not connected to http://stub.example.org:6980", form.ConnectionText, StringComparison.Ordinal);
        Assert.Contains("connection refused", form.ConnectionText, StringComparison.Ordinal);
    }

    [Fact]
    public void The_windows_own_state_is_saved_through_the_client_not_into_the_services_settings()
    {
        var stub = new StubClient();
        stub.Ui.WindowWidth = 900;
        using var form = new MainForm(stub);

        form.SaveUiState();

        Assert.Equal(1, stub.UiSaves);
        Assert.Equal(0, stub.SettingsSaves);
    }

    // ---- the tabs --------------------------------------------------------------------------

    [Fact]
    public void Downloads_and_the_library_list_what_the_service_reports()
    {
        var stub = new StubClient { Transfers = new[] { Download("big.iso"), Download("shared-folder", seed: true) } };

        var downloads = new DownloadsTab(stub);
        Host(downloads);
        var library = new LibraryTab(stub);
        Host(library);

        Assert.Equal(new[] { "big.iso", "shared-folder" }, Rows(downloads));
        Assert.Equal(new[] { "shared-folder" }, Rows(library));
    }

    [Fact]
    public void Searching_asks_the_client_and_shows_its_answer()
    {
        var stub = new StubClient { Status = ServiceStatus.Empty with { IndexedTorrents = 2 } };
        stub.Results.Add(new SearchResult(Hash(1), "ocean waves", 100, 1, DateTime.UtcNow, DateTime.UtcNow, 1, "magnet:?x"));
        stub.Results.Add(new SearchResult(Hash(2), "desert sands", 100, 1, DateTime.UtcNow, DateTime.UtcNow, 1, "magnet:?y"));
        var tab = new SearchTab(stub);
        Host(tab);
        Assert.True(tab.WaitForResults(TimeSpan.FromSeconds(10)));
        Assert.Equal(2, tab.Results.Items.Count);

        tab.QueryBox.Text = "ocean";
        Assert.True(tab.WaitForResults(TimeSpan.FromSeconds(10)));

        Assert.Equal(new[] { "ocean waves" }, tab.Results.Items.Cast<ListViewItem>().Select(i => i.Text));
        Assert.Contains("1 match(es) for \"ocean\" out of 2", tab.StatusText, StringComparison.Ordinal);
    }

    private static string Hash(int n) => n.ToString("x40");

    [Fact]
    public void The_network_tab_shows_the_services_figures_and_says_so_when_it_cannot_be_reached()
    {
        var stub = new StubClient
        {
            Status = ServiceStatus.Empty with
            {
                Crawler = new CrawlerStats(true, 321, 10, 20, 30, 40, 50),
                DhtState = "Ready",
                DhtNodeCount = 77,
                IndexedTorrents = 66_000,
                IndexFileBytes = 280L * 1024 * 1024,
            },
        };
        var tab = new NetworkTab(stub);
        Host(tab);

        tab.RefreshStats();
        var text = Descendants(tab).OfType<Label>().Select(l => l.Text).ToList();
        Assert.Contains("Crawler DHT nodes known: 321", text);
        Assert.Contains("Download engine DHT: Ready, 77 node(s)", text);
        Assert.Contains(text, t => t.StartsWith("Search index: ", StringComparison.Ordinal) && t.Contains("280 MB", StringComparison.Ordinal));

        stub.Problem = "The service did not answer in time.";
        tab.RefreshStats();
        Assert.Contains(Descendants(tab).OfType<Label>(), l => l.Text.StartsWith("Not connected to the service: The service did not answer in time.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Prune_now_sends_the_limits_to_the_service_and_asks_it_to_prune()
    {
        var stub = new StubClient();
        stub.Settings.IndexMaxTorrents = 600_000;
        var tab = new NetworkTab(stub);
        Host(tab);
        tab.MaxTorrentsBox.Value = 250_000;

        await tab.PruneNowAsync();
        tab.RefreshStats();

        Assert.Equal(250_000, stub.Settings.IndexMaxTorrents);
        Assert.Equal(1, stub.SettingsSaves);
        Assert.Equal(1, stub.Prunes);
        Assert.Contains("Removed 7 torrents", tab.IndexText, StringComparison.Ordinal);
    }

    // ---- starting up -----------------------------------------------------------------------

    private static string? NoEnvironment(string _) => null;

    [Fact]
    public void With_no_options_the_window_starts_its_own_engine_unless_a_service_is_found()
    {
        var options = StartupOptions.Parse(Array.Empty<string>(), NoEnvironment);

        Assert.Null(options.Connect);
        Assert.Null(options.Token);
        Assert.False(options.ForceLocal);
        Assert.False(options.AllowInsecure);
    }

    [Fact]
    public void A_service_address_and_token_can_come_from_the_command_line_or_the_environment()
    {
        var fromLine = StartupOptions.Parse(new[] { "--connect", "http://127.0.0.1:6980", "--token", " abc " }, NoEnvironment);
        Assert.Equal(new Uri("http://127.0.0.1:6980"), fromLine.Connect);
        Assert.Equal("abc", fromLine.Token);

        string? Env(string name) => name switch
        {
            StartupOptions.ServerEnvironmentVariable => "https://files.example.org:7443",
            ServiceDiscovery.TokenEnvironmentVariable => "from-env",
            _ => null,
        };
        var fromEnvironment = StartupOptions.Parse(Array.Empty<string>(), Env);
        Assert.Equal(new Uri("https://files.example.org:7443"), fromEnvironment.Connect);
        Assert.Equal("from-env", fromEnvironment.Token);
    }

    [Fact]
    public void A_token_file_keeps_the_token_out_of_the_process_list()
    {
        Directory.CreateDirectory(_dir);
        var file = Path.Combine(_dir, "token.txt");
        File.WriteAllText(file, "  secret-from-a-file\r\n");

        var options = StartupOptions.Parse(new[] { "--connect", "http://127.0.0.1:6980", "--token-file", file }, NoEnvironment);

        Assert.Equal("secret-from-a-file", options.Token);
        Assert.Throws<ArgumentException>(() => StartupOptions.Parse(new[] { "--token-file", Path.Combine(_dir, "missing.txt") }, NoEnvironment));
    }

    [Theory]
    [InlineData("--unknown")]
    [InlineData("--connect")]
    [InlineData("--connect", "not a url")]
    [InlineData("--help")]
    [InlineData("--local", "--connect", "http://127.0.0.1:6980")]
    public void Bad_options_are_explained_instead_of_ignored(params string[] args) =>
        Assert.Throws<ArgumentException>(() => StartupOptions.Parse(args, NoEnvironment));

    [Fact]
    public async Task Connecting_to_a_named_service_needs_a_token_and_never_falls_back_to_a_local_engine()
    {
        var options = StartupOptions.Parse(new[] { "--connect", "http://127.0.0.1:1" }, NoEnvironment);
        await Assert.ThrowsAsync<ShareClientException>(() => Startup.OpenAsync(options, _dir, enableNetwork: false));

        var withToken = StartupOptions.Parse(new[] { "--connect", "http://127.0.0.1:1", "--token", "abc" }, NoEnvironment);
        var ex = await Assert.ThrowsAsync<ShareClientException>(() => Startup.OpenAsync(withToken, _dir, enableNetwork: false));
        Assert.Contains("Can't reach the service", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_nothing_running_the_window_runs_its_own_engine_and_keeps_the_folder_to_itself()
    {
        await using var session = await Startup.OpenAsync(StartupOptions.Parse(Array.Empty<string>(), NoEnvironment), _dir, enableNetwork: false);

        Assert.False(session.Client.IsRemote);
        // A second window, or a service, must not start an engine on the same folder.
        var second = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Startup.OpenAsync(StartupOptions.Parse(new[] { "--local" }, NoEnvironment), _dir, enableNetwork: false));
        Assert.Contains("Another P2PShare is already using", second.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_stale_service_marker_does_not_stop_the_window_starting_its_own_engine()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(
            Path.Combine(_dir, ServiceDiscovery.MarkerFileName),
            JsonSerializer.Serialize(new ServiceMarker("http://127.0.0.1:1", 2_000_000_000), ApiJson.Options));

        await using var session = await Startup.OpenAsync(StartupOptions.Parse(Array.Empty<string>(), NoEnvironment), _dir, enableNetwork: false);

        Assert.False(session.Client.IsRemote);
    }

    [Fact]
    public async Task A_service_that_is_running_here_but_cannot_be_used_is_reported_when_the_folder_is_taken()
    {
        Directory.CreateDirectory(_dir);
        // A marker for a live process (this one) that is not listening, and a folder someone holds.
        ServiceDiscovery.WriteMarker(_dir, "http://127.0.0.1:1");
        using var held = InstanceLock.TryAcquire(_dir);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Startup.OpenAsync(StartupOptions.Parse(Array.Empty<string>(), NoEnvironment), _dir, enableNetwork: false));

        Assert.Contains("seems to be running on this computer", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Another P2PShare is already using", ex.Message, StringComparison.Ordinal);
    }
}
