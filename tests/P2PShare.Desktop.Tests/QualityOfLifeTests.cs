using Majorsilence.Forms;
using Majorsilence.Forms.Headless;
using MonoTorrent.Client;
using P2PShare.Core;
using P2PShare.Core.Engine;
using P2PShare.Core.Search;
using P2PShare.Core.Settings;
using P2PShare.Desktop;
using P2PShare.Desktop.Dialogs;
using P2PShare.Desktop.Tabs;

namespace P2PShare.Desktop.Tests;

/// <summary>Searching, sorting, downloading and remembering the view, on the offscreen backend.</summary>
public class QualityOfLifeTests : IDisposable
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(10);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "p2pshare-ui-tests", Guid.NewGuid().ToString("N"));

    static QualityOfLifeTests() => HeadlessRenderer.Use();

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private P2PShareService NewService()
    {
        var settings = AppSettings.Load(_dir);
        settings.DownloadsDirectory = Path.Combine(_dir, "downloads");
        settings.CrawlerPort = 0;
        settings.Trackers = new List<string>(); // the default list is the public trackers
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        settings.ListenPort = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return new P2PShareService(settings, enableNetwork: false);
    }

    private static void Add(P2PShareService service, int n, string name, long size = 100, string file = "a.mkv") =>
        service.Index.UpsertResolved(new FetchedMetadata(n.ToString("x40"), name, size, new[] { (file, size) }));

    private static string[] Rows(SearchTab tab) => tab.Results.Items.Cast<ListViewItem>().Select(i => i.Text).ToArray();

    private static Form Host(Control control)
    {
        var form = new Form();
        control.Dock = DockStyle.Fill;
        form.Controls.Add(control);
        HeadlessRenderer.CapturePng(form, 1000, 600);
        return form;
    }

    [Fact]
    public async Task Typing_searches_after_a_short_pause_without_pressing_anything()
    {
        await using var service = NewService();
        Add(service, 1, "ocean waves");
        Add(service, 2, "desert sands");
        var tab = new SearchTab(service);
        Host(tab);
        Assert.True(tab.WaitForResults(Soon));
        Assert.Equal(2, Rows(tab).Length);

        tab.QueryBox.Text = "oce";
        tab.Tick();
        Assert.Equal(2, Rows(tab).Length); // still within the typing pause

        Assert.True(tab.WaitForResults(Soon));
        Assert.Equal(new[] { "ocean waves" }, Rows(tab));
        Assert.Contains("1 match(es) for \"oce\" out of 2", tab.StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Clicking_a_column_sorts_then_reverses_then_returns_to_the_default()
    {
        await using var service = NewService();
        Add(service, 1, "middle", 500);
        Add(service, 2, "largest", 900);
        Add(service, 3, "smallest", 1);
        var tab = new SearchTab(service);
        Host(tab);
        Assert.True(tab.WaitForResults(Soon));
        var newestFirst = Rows(tab);

        tab.SortByColumn(2); // Size
        Assert.True(tab.WaitForResults(Soon));
        Assert.Equal(new[] { "largest", "middle", "smallest" }, Rows(tab));
        Assert.Equal("Size ▼", tab.Results.Columns[2].Text);

        tab.SortByColumn(2);
        Assert.True(tab.WaitForResults(Soon));
        Assert.Equal(new[] { "smallest", "middle", "largest" }, Rows(tab));
        Assert.Equal("Size ▲", tab.Results.Columns[2].Text);

        tab.SortByColumn(2);
        Assert.True(tab.WaitForResults(Soon));
        Assert.Equal(newestFirst, Rows(tab));
        Assert.Equal("Size", tab.Results.Columns[2].Text);
    }

    [Fact]
    public async Task A_real_click_on_a_header_sorts()
    {
        await using var service = NewService();
        Add(service, 1, "bbb");
        Add(service, 2, "aaa");
        var tab = new SearchTab(service);
        var form = Host(tab);
        Assert.True(tab.WaitForResults(Soon));

        // The list starts below the 80px toolbar; walk down until the click lands on the header.
        for (int y = 80; y < 140 && tab.Results.Columns[0].Text == "Name"; y += 4)
            HeadlessRenderer.Click(form, 60, y, MouseButtons.Left);

        Assert.Equal("Name ▲", tab.Results.Columns[0].Text);
        Assert.True(tab.WaitForResults(Soon));
        Assert.Equal(new[] { "aaa", "bbb" }, Rows(tab));
    }

    [Fact]
    public async Task The_search_view_is_restored_next_time()
    {
        await using var service = NewService();
        Add(service, 1, "an album", file: "song.mp3");
        Add(service, 2, "a film");
        service.Settings.Ui.SearchCategory = "Music";
        service.Settings.Ui.HideAdult = false;
        service.Settings.Ui.SearchSort = "Size";
        service.Settings.Ui.SearchSortDescending = false;

        var tab = new SearchTab(service);
        Host(tab);
        Assert.True(tab.WaitForResults(Soon));

        Assert.Equal(new[] { "an album" }, Rows(tab));
        Assert.Equal("Size ▲", tab.Results.Columns[2].Text);

        tab.SortByColumn(0);
        Assert.Equal("Name", service.Settings.Ui.SearchSort);
        Assert.False(service.Settings.Ui.SearchSortDescending);
        Assert.Equal("Music", service.Settings.Ui.SearchCategory);
        Assert.False(service.Settings.Ui.HideAdult);
    }

    [Fact]
    public async Task Nonsense_in_the_remembered_view_is_ignored()
    {
        await using var service = NewService();
        Add(service, 1, "thing");
        service.Settings.Ui.SearchCategory = "Nope";
        service.Settings.Ui.SearchSort = "999";

        var tab = new SearchTab(service);
        Host(tab);

        Assert.True(tab.WaitForResults(Soon));
        Assert.Single(Rows(tab));
        Assert.Equal("Name", tab.Results.Columns[0].Text);
    }

    [Fact]
    public async Task Downloading_a_result_reports_in_the_status_line_instead_of_a_dialog()
    {
        await using var service = NewService();
        await service.StartAsync();
        Add(service, 1, "wanted");
        var tab = new SearchTab(service);
        Host(tab);
        Assert.True(tab.WaitForResults(Soon));
        var result = Assert.IsType<SearchResult>(tab.Results.Items[0].Tag);

        await tab.DownloadAsync(result);
        tab.Tick();
        Assert.Equal("Added to Downloads: wanted", tab.StatusText);
        Assert.Single(service.Engine.GetSnapshots());

        await tab.DownloadAsync(result);
        tab.Tick();
        Assert.Equal("Already in Downloads: wanted", tab.StatusText);
        Assert.Single(service.Engine.GetSnapshots());
    }

    [Fact]
    public async Task The_window_size_and_tab_come_back_and_ctrl_f_goes_to_search()
    {
        await using var service = NewService();
        var first = new MainForm(service);
        var tabs = Assert.Single(first.Controls.OfType<TabControl>());
        first.ClientSize = new System.Drawing.Size(900, 600);
        tabs.SelectedIndex = 3;
        first.SaveUiState();

        var saved = AppSettings.Load(_dir).Ui;
        Assert.Equal((900, 600, 3), (saved.WindowWidth, saved.WindowHeight, saved.SelectedTab));

        var second = new MainForm(service);
        var secondTabs = Assert.Single(second.Controls.OfType<TabControl>());
        Assert.Equal(new System.Drawing.Size(900, 600), second.ClientSize);
        Assert.Equal(3, secondTabs.SelectedIndex);

        HeadlessRenderer.CapturePng(second, 900, 600);
        HeadlessRenderer.KeyDown(second, Keys.Control | Keys.F);
        Assert.Equal(0, secondTabs.SelectedIndex);
    }

    [Fact]
    public async Task Everything_fits_at_the_smallest_window_size()
    {
        await using var service = NewService();
        await service.StartAsync();
        Add(service, 1, "Example Torrent", 123_456_789);
        await service.AddDownloadAsync("magnet:?xt=urn:btih:0123456789ABCDEF0123456789ABCDEF01234567");
        var form = new MainForm(service);
        var tabs = Assert.Single(form.Controls.OfType<TabControl>());
        var snapshots = Environment.GetEnvironmentVariable("P2PSHARE_UI_SNAPSHOTS");

        for (int i = 0; i < 3; i++) // the tabs with button rows
        {
            tabs.SelectedIndex = i;
            HeadlessRenderer.CapturePng(form, 820, 520);
            var png = HeadlessRenderer.CapturePng(form, 820, 520);
            if (!string.IsNullOrEmpty(snapshots))
            {
                Directory.CreateDirectory(snapshots);
                File.WriteAllBytes(Path.Combine(snapshots, $"small{i}.png"), png);
            }

            var page = tabs.TabPages[i];
            foreach (var button in Descendants(page).OfType<Button>())
                Assert.True(button.Right <= page.Width, $"\"{button.Text}\" runs off the {page.Text} tab ({button.Right} > {page.Width})");
        }
    }

    private static IEnumerable<Control> Descendants(Control root)
    {
        foreach (Control child in root.Controls)
        {
            yield return child;
            foreach (var deeper in Descendants(child)) yield return deeper;
        }
    }

    [Fact]
    public void The_file_list_dialog_lists_the_files()
    {
        var result = new SearchResult(new string('a', 40), "pack", 30, 5, DateTime.UtcNow, DateTime.UtcNow, 1, "magnet:?x");
        using var dialog = new FilesDialog(result, new[] { new IndexedFile("one.txt", 10), new IndexedFile("two.txt", 20) });

        HeadlessRenderer.CapturePng(dialog, 680, 420);

        Assert.Equal(new[] { "one.txt", "two.txt" }, dialog.Files.Items.Cast<ListViewItem>().Select(i => i.Text));
    }

    [Theory]
    [InlineData("  magnet:?xt=urn:btih:abc  ", "magnet:?xt=urn:btih:abc")]
    [InlineData("0123456789ABCDEF0123456789ABCDEF01234567", "0123456789ABCDEF0123456789ABCDEF01234567")]
    [InlineData("just some copied text", "")]
    [InlineData(@"\\someserver\share\file.torrent", "")]
    [InlineData(null, "")]
    public void Add_magnet_is_prefilled_only_with_something_it_can_add(string? clipboard, string expected) =>
        Assert.Equal(expected, DownloadsTab.MagnetFrom(clipboard));

    private static TransferSnapshot Transfer(long size, double progress, long rate, TorrentState state = TorrentState.Downloading) =>
        new("00", "x", size, progress, rate, 0, 0, state, "", false);

    [Fact]
    public void Time_left_is_worked_out_from_speed_and_what_remains()
    {
        Assert.Equal("50s", Format.TimeLeft(Transfer(1_000, 50, 10)));
        Assert.Equal("1m 40s", Format.TimeLeft(Transfer(1_000, 0, 10)));
        Assert.Equal("2h 46m", Format.TimeLeft(Transfer(100_000, 0, 10)));
        Assert.Equal("1d 3h", Format.TimeLeft(Transfer(1_000_000, 0, 10)));
        Assert.Equal("-", Format.TimeLeft(Transfer(1_000, 50, 0)));
        Assert.Equal("-", Format.TimeLeft(Transfer(1_000, 100, 10)));
        Assert.Equal("-", Format.TimeLeft(Transfer(0, 0, 10)));
        Assert.Equal("-", Format.TimeLeft(Transfer(1_000, 50, 10, TorrentState.Paused)));
        Assert.Equal("-", Format.TimeLeft(Transfer(long.MaxValue / 2, 0, 1)));
    }

    [Fact]
    public void The_index_line_gives_the_size_the_limits_and_the_last_prune()
    {
        Assert.Equal(
            $"Search index: {66_000:N0} torrents, 280 MB on disk. Limits: {500_000:N0} torrents at most, no age limit; nothing pruned yet this session.",
            NetworkTab.DescribeIndex(66_000, 280L * 1024 * 1024, 500_000, 0, null));
        Assert.Contains("no size limit, 30 day(s) since last seen at most", NetworkTab.DescribeIndex(1, 0, 0, 30, null), StringComparison.Ordinal);
        // A limit too low to be meant is shown as what will really be used.
        Assert.Contains($"{1000:N0} torrents at most", NetworkTab.DescribeIndex(1, 0, 5, 0, null), StringComparison.Ordinal);
        var last = new PruneSummary(new DateTime(2026, 12, 3, 14, 5, 0), 2, 3, 99);
        Assert.Contains("last prune 14:05 removed 5", NetworkTab.DescribeIndex(1, 0, 0, 0, last), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Prune_now_saves_the_limits_and_says_when_there_is_nothing_to_remove()
    {
        await using var service = NewService();
        Add(service, 1, "ocean waves");
        var tab = new NetworkTab(service);
        Host(tab);

        Assert.Equal(AppSettings.DefaultIndexMaxTorrents, (int)tab.MaxTorrentsBox.Value);
        tab.MaxTorrentsBox.Value = 5;     // too low to be meant: raised to the minimum
        tab.MaxAgeBox.Value = 90;
        await tab.PruneNowAsync();
        tab.RefreshStats();

        Assert.Equal(AppSettings.MinIndexMaxTorrents, (int)tab.MaxTorrentsBox.Value);
        Assert.Contains("Nothing to remove", tab.IndexText, StringComparison.Ordinal);
        var saved = AppSettings.Load(_dir);
        Assert.Equal(AppSettings.MinIndexMaxTorrents, saved.IndexMaxTorrents);
        Assert.Equal(90, saved.IndexMaxAgeDays);
        Assert.Equal(1, service.Index.TotalIndexed());
    }

    [Fact]
    public async Task Shrink_file_reports_the_size_before_and_after()
    {
        await using var service = NewService();
        Add(service, 1, "ocean waves");
        var tab = new NetworkTab(service);
        Host(tab);

        await tab.ShrinkFileAsync();
        tab.RefreshStats();

        Assert.Contains("Database file:", tab.IndexText, StringComparison.Ordinal);
        Assert.Equal(1, service.Index.TotalIndexed());
    }

    [Fact]
    public void The_lookup_line_gives_a_success_rate_and_later_a_pace()
    {
        Assert.Equal("Metadata lookups: 0 tried, 0 resolved, 0 waiting",
            NetworkTab.DescribeLookups(0, 0, 0, TimeSpan.Zero));
        Assert.Equal($"Metadata lookups: {4000:N0} tried, {1000:N0} resolved (25%), {999:N0} waiting - about {500:N0} an hour",
            NetworkTab.DescribeLookups(4000, 1000, 999, TimeSpan.FromHours(2)));
    }
}
