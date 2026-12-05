using Majorsilence.Forms;
using Majorsilence.Forms.Drawing;
using P2PShare.Core;
using P2PShare.Core.Api;
using P2PShare.Desktop.Tabs;
using Timer = Majorsilence.Forms.Timer;

namespace P2PShare.Desktop;

public sealed class MainForm : Form
{
    private readonly IShareClient _client;
    private readonly ToolStripStatusLabel _connectionLabel;
    private readonly ToolStripStatusLabel _nodesLabel;
    private readonly ToolStripStatusLabel _speedLabel;
    private readonly ToolStripStatusLabel _indexLabel;
    private readonly Timer _statusTimer;
    private readonly TabControl _tabs;
    private readonly SearchTab _searchTab;

    public MainForm(P2PShareService service) : this(new LocalClient(service)) { }

    public MainForm(IShareClient client)
    {
        _client = client;
        var ui = client.Ui;

        Text = client.IsRemote ? $"P2PShare - {client.Description}" : "P2PShare - DHT File Sharing";
        AppIdentity.Apply(this);
        // Clamped because a hand-edited settings.json can say anything.
        ClientSize = new System.Drawing.Size(Math.Clamp(ui.WindowWidth, 820, 4000), Math.Clamp(ui.WindowHeight, 520, 2400));
        MinimumSize = new System.Drawing.Size(820, 520);
        StartPosition = FormStartPosition.CenterScreen;
        if (ui.Maximized) WindowState = FormWindowState.Maximized;
        BackColor = Theme.WindowBackground;
        Font = new Font("Tahoma", 9f, bold: false, italic: false);

        // This backend docks children in the order they're added, so the Dock.Fill control must
        // be added first - otherwise it claims the whole client area before the top/bottom bars
        // reserve their space, and the tab strip ends up painted underneath the menu.
        _tabs = new TabControl { Dock = DockStyle.Fill };
        _searchTab = new SearchTab(client);
        _tabs.TabPages.Add(MakeTabPage("Search", _searchTab));
        _tabs.TabPages.Add(MakeTabPage("Downloads", new DownloadsTab(client)));
        _tabs.TabPages.Add(MakeTabPage("Library", new LibraryTab(client)));
        _tabs.TabPages.Add(MakeTabPage("Network", new NetworkTab(client)));
        _tabs.TabPages.Add(MakeTabPage("Settings", new SettingsTab(client)));
        Controls.Add(_tabs);
        _tabs.SelectedIndex = Math.Clamp(ui.SelectedTab, 0, _tabs.TabPages.Count - 1);

        // Ctrl+F reaches the search box from anywhere.
        KeyPreview = true;
        KeyDown += (_, e) =>
        {
            if (!e.Control || e.KeyCode != Keys.F) return;
            _tabs.SelectedIndex = 0;
            _searchTab.FocusQuery();
            e.Handled = true;
        };

        var statusStrip = new StatusStrip();
        _connectionLabel = new ToolStripStatusLabel($"Service: {client.Description}");
        _nodesLabel = new ToolStripStatusLabel("DHT nodes: 0");
        _speedLabel = new ToolStripStatusLabel("↓ 0 KB/s   ↑ 0 KB/s");
        _indexLabel = new ToolStripStatusLabel("Indexed: 0") { Spring = true, TextAlign = ContentAlignment.MiddleRight };
        if (client.IsRemote)
        {
            statusStrip.Items.Add(_connectionLabel);
            statusStrip.Items.Add(new ToolStripStatusLabel("|"));
        }
        statusStrip.Items.Add(_nodesLabel);
        statusStrip.Items.Add(new ToolStripStatusLabel("|"));
        statusStrip.Items.Add(_speedLabel);
        statusStrip.Items.Add(_indexLabel);
        Controls.Add(statusStrip);

        var menu = BuildMenu();
        Controls.Add(menu);
        MainMenuStrip = menu;

        _statusTimer = new Timer { Interval = 1000 };
        _statusTimer.Tick += (_, _) => RefreshStatusBar();
        _statusTimer.Start();

        FormClosing += OnFormClosing;
    }

    private static TabPage MakeTabPage(string title, Control content)
    {
        var page = new TabPage(title);
        content.Dock = DockStyle.Fill;
        page.Controls.Add(content);
        return page;
    }

    private MenuStrip BuildMenu()
    {
        var menu = new MenuStrip();

        var file = new ToolStripMenuItem("&File");
        file.DropDownItems.Add(new ToolStripMenuItem("E&xit", null, (_, _) => Close()));

        var transfers = new ToolStripMenuItem("&Transfers");
        transfers.DropDownItems.Add(new ToolStripMenuItem("Open &Downloads Folder", null, (_, _) => OpenDownloadsFolder()));

        var help = new ToolStripMenuItem("&Help");
        help.DropDownItems.Add(new ToolStripMenuItem("&About P2PShare", null, (_, _) => ShowAbout()));

        menu.Items.Add(file);
        menu.Items.Add(transfers);
        menu.Items.Add(help);
        return menu;
    }

    private void OpenDownloadsFolder()
    {
        if (_client.IsRemote)
        {
            MessageBox.Show(
                $"Downloads are saved on the machine running the service, in:\n{_client.Settings.DownloadsDirectory}", "Downloads Folder");
            return;
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = _client.Settings.DownloadsDirectory,
                UseShellExecute = true,
            });
        }
        catch
        {
            MessageBox.Show(_client.Settings.DownloadsDirectory, "Downloads Folder");
        }
    }

    private void ShowAbout()
    {
        MessageBox.Show(
            "P2PShare\n\n" +
            "A file-sharing client in the spirit of the classic Napster / Kazaa / eMule era, " +
            "rebuilt on the BitTorrent mainline DHT. Search results come from a local index this " +
            "app builds itself by observing public DHT traffic - there is no central server.\n\n" +
            "Built with Majorsilence.Forms and MonoTorrent.",
            "About P2PShare",
            MessageBoxButtons.OK,
            MessageBoxIcon.Information);
    }

    internal string ConnectionText => _connectionLabel.Text;

    internal void RefreshStatusBar()
    {
        var status = _client.Status;
        _connectionLabel.Text = _client.Problem is { } problem
            ? $"Not connected to {_client.Description}: {problem}"
            : $"Connected to {_client.Description}";
        _nodesLabel.Text = $"DHT nodes: {status.Crawler.NodeCount}";
        _speedLabel.Text = $"↓ {P2PShareService.FormatSize(status.DownloadRateBps)}/s   ↑ {P2PShareService.FormatSize(status.UploadRateBps)}/s";
        _indexLabel.Text = $"Indexed: {status.IndexedTorrents:N0}";
    }

    private void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        _statusTimer.Stop();
        SaveUiState();
    }

    /// <summary>Remembers the window and tab for next time (the search tab records its own view).</summary>
    internal void SaveUiState()
    {
        try
        {
            lock (_client.Settings.SyncRoot)
            {
                var ui = _client.Ui;
                ui.Maximized = WindowState == FormWindowState.Maximized;
                // A maximized or minimized size isn't the one to restore to.
                if (WindowState == FormWindowState.Normal)
                {
                    ui.WindowWidth = ClientSize.Width;
                    ui.WindowHeight = ClientSize.Height;
                }
                ui.SelectedTab = _tabs.SelectedIndex;
            }
            _client.SaveUi();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Losing the window position must not stop the app from closing.
        }
    }
}
