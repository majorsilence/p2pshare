using Majorsilence.Forms;
using Majorsilence.Forms.Headless;
using P2PShare.Core;
using P2PShare.Core.Engine;
using P2PShare.Core.Search;
using P2PShare.Core.Settings;
using P2PShare.Desktop;
using P2PShare.Desktop.Tabs;

namespace P2PShare.Desktop.Tests;

/// <summary>
/// The window at the widths of a phone, a tablet and a laptop. The browser build is the same code, so
/// what holds here holds there. Set P2PSHARE_UI_SNAPSHOTS to keep the pictures.
/// </summary>
public class ResponsiveLayoutTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "p2pshare-ui-tests", Guid.NewGuid().ToString("N"));

    static ResponsiveLayoutTests() => HeadlessRenderer.Use();

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private P2PShareService NewService()
    {
        var settings = AppSettings.Load(_dir);
        settings.DownloadsDirectory = Path.Combine(_dir, "downloads");
        settings.CrawlerPort = 0;
        settings.ListenPort = 0;
        settings.DhtPort = 0;
        settings.Trackers = new List<string>();
        var service = new P2PShareService(settings, enableNetwork: false);
        for (var i = 0; i < 6; i++)
        {
            service.Index.UpsertResolved(new FetchedMetadata(
                i.ToString("x40"), $"Ubuntu 24.04 Desktop amd64 mirror {i}", 4_000_000_000, new[] { ("image.iso", 4_000_000_000L) }));
        }
        return service;
    }

    private static IEnumerable<Control> Descendants(Control root)
    {
        foreach (Control child in root.Controls)
        {
            yield return child;
            foreach (var deeper in Descendants(child)) yield return deeper;
        }
    }

    private static void Snapshot(string name, byte[] png)
    {
        if (Environment.GetEnvironmentVariable("P2PSHARE_UI_SNAPSHOTS") is not { Length: > 0 } folder) return;
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, name + ".png"), png);
    }

    [Theory]
    [InlineData(360, 720)]
    [InlineData(390, 800)]
    [InlineData(768, 1024)]
    [InlineData(1280, 800)]
    public async Task Nothing_runs_off_the_side_of_any_tab(int width, int height)
    {
        await using var service = NewService();
        var names = new[] { "search", "downloads", "library", "network", "settings" };

        for (var tab = 0; tab < names.Length; tab++)
        {
            // A fresh window for each tab: the offscreen renderer keeps showing what it drew first.
            service.Settings.Ui.SelectedTab = tab;
            service.Settings.Ui.WindowWidth = width;
            service.Settings.Ui.WindowHeight = height;
            using var form = new MainForm(service);
            HeadlessRenderer.CapturePng(form, width, height);
            var tabs = Assert.Single(form.Controls.OfType<TabControl>());
            var page = tabs.TabPages[tab];
            if (page.Controls[0] is SearchTab search) Assert.True(search.WaitForResults(TimeSpan.FromSeconds(10)));
            Snapshot($"{names[tab]}-{width}", HeadlessRenderer.CapturePng(form, width, height));

            foreach (var control in Descendants(page).Where(c => c.Visible && c.Dock == DockStyle.None && c is Button or Label or TextBox or ComboBox or CheckBox or NumericUpDown or GroupBox))
            {
                var parent = control.Parent!;
                // A page that scrolls down on a phone needs room for its scroll bar, or it also scrolls sideways.
                var scrolls = width < 600 && parent is ScrollableControl { AutoScroll: true };
                var room = parent.Width - (scrolls ? 17 : 0);
                Assert.True(
                    control.Right <= room,
                    $"At {width}px on {names[tab]}: {control.GetType().Name} \"{control.Text}\" ends at {control.Right}, past the room in its {parent.GetType().Name} ({room}).");
                Assert.True(control.Left >= 0, $"At {width}px on {names[tab]}: \"{control.Text}\" starts off the left edge.");
            }
        }
    }

    [Fact]
    public async Task A_phone_sees_the_name_size_and_seeders_and_a_laptop_sees_every_column()
    {
        await using var service = NewService();

        static int[] Widths(SearchTab tab) => tab.Results.Columns.Cast<ColumnHeader>().Select(c => c.Width).ToArray();

        var phone = new SearchTab(service);
        var phoneForm = new Form();
        phone.Dock = DockStyle.Fill;
        phoneForm.Controls.Add(phone);
        HeadlessRenderer.CapturePng(phoneForm, 390, 800);
        var compact = Widths(phone);
        // Name, Category, Size, Seeds, Leechers, Files, Seen, First seen
        Assert.Equal(new[] { false, true, false, false, true, true, true, true }, compact.Select(w => w == 0));
        Assert.True(compact.Sum() <= 390, $"The phone list is {compact.Sum()} wide.");

        var laptop = new SearchTab(service);
        var laptopForm = new Form();
        laptop.Dock = DockStyle.Fill;
        laptopForm.Controls.Add(laptop);
        HeadlessRenderer.CapturePng(laptopForm, 1280, 800);
        Assert.All(Widths(laptop), w => Assert.True(w > 0));
        Assert.True(Widths(laptop)[0] > 500, "The name column should take the spare width of a wide window.");
    }

    [Fact]
    public async Task A_window_narrowed_and_widened_lays_itself_out_again()
    {
        await using var service = NewService();
        var tab = new SearchTab(service);
        var form = new Form();
        tab.Dock = DockStyle.Fill;
        form.Controls.Add(tab);
        HeadlessRenderer.CapturePng(form, 1280, 800);
        var buttons = () => Descendants(tab).OfType<Button>().ToDictionary(b => b.Text);
        var refresh = buttons()["Refresh"];
        Assert.True(refresh.Visible);
        var wideTop = buttons()["Download"].Top;

        form.ClientSize = new System.Drawing.Size(390, 800);
        HeadlessRenderer.CapturePng(form, 390, 800);
        Assert.False(refresh.Visible); // the phone layout leaves it out
        Assert.True(buttons()["Download"].Height > 28, "Buttons are taller for a finger.");

        form.ClientSize = new System.Drawing.Size(1280, 800);
        HeadlessRenderer.CapturePng(form, 1280, 800);
        Assert.True(refresh.Visible);
        Assert.Equal(wideTop, buttons()["Download"].Top);
    }

    [Fact]
    public async Task The_window_can_be_made_as_narrow_as_a_phone()
    {
        await using var service = NewService();
        using var form = new MainForm(service);

        Assert.True(form.MinimumSize.Width <= 390);
    }

    [Fact]
    public async Task The_status_line_keeps_to_the_essentials_on_a_phone()
    {
        await using var service = NewService();
        service.Settings.Ui.WindowWidth = 390;
        using var form = new MainForm(service);
        HeadlessRenderer.CapturePng(form, 390, 800);
        form.RefreshStatusBar();

        Assert.Contains("Down", form.StatusText, StringComparison.Ordinal);
        Assert.Contains("Indexed: 6", form.StatusText, StringComparison.Ordinal);
        Assert.DoesNotContain("DHT nodes", form.StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_dialog_on_a_phone_is_no_wider_than_the_phone()
    {
        await using var service = NewService();
        using var form = new MainForm(service);
        HeadlessRenderer.CapturePng(form, 390, 800);
        var tab = Assert.Single(form.Controls.OfType<TabControl>()).TabPages[0].Controls[0];

        var size = P2PShare.Desktop.Dialogs.Ask.Fitting(tab, 680, 420);

        Assert.True(size.Width <= 390 - 16, $"{size.Width}");
        Assert.True(size.Height <= 420);
    }
}
