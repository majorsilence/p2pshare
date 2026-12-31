using Majorsilence.Forms;
using Majorsilence.Forms.Headless;
using P2PShare.Core;
using P2PShare.Core.Api;
using P2PShare.Core.Settings;
using P2PShare.Desktop;
using P2PShare.Desktop.Tabs;

namespace P2PShare.Desktop.Tests;

/// <summary>The live mesh on the Network tab. Set P2PSHARE_UI_SNAPSHOTS to keep the pictures.</summary>
public class MeshViewTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "p2pshare-ui-tests", Guid.NewGuid().ToString("N"));

    static MeshViewTests() => HeadlessRenderer.Use();

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private P2PShareService NewService(int tab)
    {
        var settings = AppSettings.Load(_dir);
        settings.DownloadsDirectory = Path.Combine(_dir, "downloads");
        settings.CrawlerPort = 0;
        settings.ListenPort = 0;
        settings.DhtPort = 0;
        settings.Trackers = new List<string>();
        settings.Ui.SelectedTab = tab;
        return new P2PShareService(settings, enableNetwork: false);
    }

    private static MeshSnapshot FullMesh()
    {
        var random = new Random(7);
        string Id() => random.NextInt64(0, 1L << 32).ToString("X8");
        var nodes = new List<MeshNode>();
        for (var i = 0; i < 40; i++) nodes.Add(new MeshNode(Id(), true, i * 2, i > 0 && i % 2 == 0 ? random.Next(i) : -1));
        for (var i = 0; i < 80; i++) nodes.Add(new MeshNode(Id(), false, i, i / 4));
        return new MeshSnapshot(Id(), nodes);
    }

    private static NetworkTab TabOf(MainForm form) =>
        (NetworkTab)form.Controls.OfType<TabControl>().Single().TabPages[3].Controls[0];

    [Theory]
    [InlineData(360, 720)]
    [InlineData(768, 1024)]
    [InlineData(1000, 680)]
    [InlineData(1280, 800)]
    public async Task The_mesh_has_room_and_is_drawn_at_every_width(int width, int height)
    {
        await using var service = NewService(tab: 3);
        service.Settings.Ui.WindowWidth = width;
        service.Settings.Ui.WindowHeight = height;
        using var form = new MainForm(service);
        var tab = TabOf(form);
        tab.Mesh.Show(FullMesh());
        HeadlessRenderer.CapturePng(form, width, height);
        var png = HeadlessRenderer.CapturePng(form, width, height);

        Assert.InRange(tab.Mesh.Width, 270, width);
        Assert.True(tab.Mesh.Height >= 200, $"the mesh is only {tab.Mesh.Height} high");
        if (Environment.GetEnvironmentVariable("P2PSHARE_UI_SNAPSHOTS") is { Length: > 0 } folder)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(Path.Combine(folder, $"mesh-{width}.png"), png);
        }
    }

    [Theory]
    [InlineData(3, true)]
    [InlineData(0, false)]
    public async Task The_mesh_is_asked_for_only_while_the_network_tab_is_in_front(int selected, bool asked)
    {
        await using var service = NewService(selected);
        using var form = new MainForm(service);
        HeadlessRenderer.CapturePng(form, 1000, 680);

        TabOf(form).RefreshMesh();

        Assert.Equal(asked, TabOf(form).AskedForMesh);
    }

    [Fact]
    public void Pointing_at_a_node_says_what_it_is_and_who_named_it()
    {
        var view = new MeshView { Width = 400, Height = 400 };
        view.Show(new MeshSnapshot("00000000", new[]
        {
            new MeshNode("40000080", true, 0, -1),
            new MeshNode("C0000080", false, 30, 0),
        }));

        var at = view.PositionOf(new MeshNode("C0000080", false, 30, 0));
        var index = view.NodeAt(new System.Drawing.Point((int)at.X, (int)at.Y));

        Assert.Equal(1, index);
        Assert.Equal("Node C0000080: heard of 30 s ago, named by 40000080", view.Describe(index));
        Assert.Equal("Node 40000080: wrote to us just now", view.Describe(0));
        Assert.Equal(-1, view.NodeAt(new System.Drawing.Point(200, 200)));
        Assert.Equal("Live DHT mesh: 1 in contact, 1 heard of", view.Caption);
    }
}
