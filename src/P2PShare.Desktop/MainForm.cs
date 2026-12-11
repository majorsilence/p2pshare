using Majorsilence.Forms;
using Majorsilence.Forms.Drawing;
using P2PShare.Core;
using P2PShare.Core.Api;
using P2PShare.Desktop.Dialogs;
using P2PShare.Desktop.Tabs;
using Timer = Majorsilence.Forms.Timer;

namespace P2PShare.Desktop;

public sealed partial class MainForm : Form
{
    /// <summary>Narrower than any phone, so a window dragged small takes the phone's layout like a browser does.</summary>
    internal static readonly System.Drawing.Size SmallestWindow = new(360, 480);

    private readonly IShareClient _client;
    private readonly Func<Task>? _signOut;
    private readonly Func<string, string, Task>? _changePassword;
    private readonly Panel _statusBar;
    private readonly Label _statusLabel;
    private readonly Label _indexLabel;
    private readonly Timer _statusTimer;
    private readonly TabControl _tabs;
    private readonly SearchTab _searchTab;
    private readonly Dictionary<string, ToolStripMenuItem> _appearanceItems = new();
    private string _connectionText = "";

    /// <param name="signOut">Ends a browser's session; null for a window, which has none.</param>
    /// <param name="changePassword">Changes a browser user's password (current, new); null for a window, which has no user.</param>
    public MainForm(IShareClient client, Func<Task>? signOut = null, Func<string, string, Task>? changePassword = null)
    {
        _client = client;
        _signOut = signOut;
        _changePassword = changePassword;
        var ui = client.Ui;
        AppTheme.Apply(ui.ColorScheme); // before the first control, so none is made with the built-in look

        Text = client.IsRemote ? $"P2PShare - {client.Description}" : "P2PShare - DHT File Sharing";
        AppIdentity.Apply(this);
        // Clamped because a hand-edited settings.json can say anything.
        ClientSize = new System.Drawing.Size(
            Math.Clamp(ui.WindowWidth, SmallestWindow.Width, 4000), Math.Clamp(ui.WindowHeight, SmallestWindow.Height, 2400));
        MinimumSize = SmallestWindow;
        StartPosition = FormStartPosition.CenterScreen;
        if (ui.Maximized) WindowState = FormWindowState.Maximized;

        // This backend docks children in the order they're added, so the Dock.Fill control must
        // be added first - otherwise it claims the whole client area before the top/bottom bars
        // reserve their space, and the tab strip ends up painted underneath the menu.
        _tabs = new TabControl { Dock = DockStyle.Fill, HotTrack = true }; // HotTrack: the theme's hovered-tab look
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

        // The framework's status strip gives every item the same fixed width, which cuts a service's
        // address short; two labels laid out here fit any width.
        _statusBar = new Panel { Dock = DockStyle.Bottom, Height = 24 };
        _statusBar.StyleClasses.Add("statusbar");
        _statusLabel = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
        _indexLabel = new Label { Dock = DockStyle.Right, Width = 130, TextAlign = ContentAlignment.MiddleRight };
        _statusLabel.StyleClasses.Add("status");
        _indexLabel.StyleClasses.Add("status");
        _statusBar.Controls.Add(_statusLabel);
        _statusBar.Controls.Add(_indexLabel);
        Controls.Add(_statusBar);

        var menu = BuildMenu();
        Controls.Add(menu);
        MainMenuStrip = menu;

        Resize += (_, _) => RefreshStatusBar();
        _statusTimer = new Timer { Interval = 1000 };
        _statusTimer.Tick += (_, _) => RefreshStatusBar();
        _statusTimer.Start();
        RefreshStatusBar();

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
        // A browser tab is closed by the browser; what a page offers is its user's password and signing out.
        if (_changePassword is not null)
            file.DropDownItems.Add(new ToolStripMenuItem("Change &password...", null, async (_, _) => await ChangePasswordAsync(_changePassword)));
        if (_signOut is not null) file.DropDownItems.Add(new ToolStripMenuItem("&Sign out", null, async (_, _) => await _signOut()));
        else file.DropDownItems.Add(new ToolStripMenuItem("E&xit", null, (_, _) => Close()));

        var transfers = new ToolStripMenuItem("&Transfers");
        transfers.DropDownItems.Add(new ToolStripMenuItem("Open &Downloads Folder", null, async (_, _) => await OpenDownloadsFolderAsync()));

        // Light, dark, or whatever the system (a browser: the page's setting) says.
        var view = new ToolStripMenuItem("&View");
        var current = AppTheme.Normalize(_client.Ui.ColorScheme);
        foreach (var (scheme, text) in new[] { ("System", "&Match the system"), ("Light", "&Light"), ("Dark", "&Dark") })
        {
            var item = new ToolStripMenuItem(text, null, (_, _) => ChooseAppearance(scheme)) { Checked = scheme == current };
            _appearanceItems[scheme] = item;
            view.DropDownItems.Add(item);
        }

        var help = new ToolStripMenuItem("&Help");
        help.DropDownItems.Add(new ToolStripMenuItem("&About P2PShare", null, async (_, _) => await ShowAboutAsync()));

        menu.Items.Add(file);
        menu.Items.Add(transfers);
        menu.Items.Add(view);
        menu.Items.Add(help);
        return menu;
    }

    private void ChooseAppearance(string scheme)
    {
        lock (_client.Settings.SyncRoot) _client.Ui.ColorScheme = scheme;
        AppTheme.SetColorScheme(scheme);
        foreach (var (name, item) in _appearanceItems) item.Checked = name == scheme;
        SaveUiState();
    }

    private async Task OpenDownloadsFolderAsync()
    {
        if (_client.IsRemote)
        {
            await Ask.MessageAsync(
                _tabs, $"Downloads are saved on the machine running the service, in:\n{_client.Settings.DownloadsDirectory}", "Downloads Folder");
            return;
        }

        if (!Shell.OpenFolder(_client.Settings.DownloadsDirectory))
            await Ask.MessageAsync(_tabs, _client.Settings.DownloadsDirectory, "Downloads Folder");
    }

    private async Task ChangePasswordAsync(Func<string, string, Task> change)
    {
        using var dialog = new PasswordDialog(change, Ask.Fitting(_tabs, 420, PasswordDialog.PreferredHeight));
        if (await Ask.DialogAsync(_tabs, dialog) != DialogResult.OK) return;
        await Ask.MessageAsync(
            _tabs, "Your password has been changed. Any other browser signed in as you has been signed out.", "Change password");
    }

    private Task ShowAboutAsync() =>
        Ask.MessageAsync(
            _tabs,
            "P2PShare\n\n" +
            "A file-sharing client in the spirit of the classic Napster / Kazaa / eMule era, " +
            "rebuilt on the BitTorrent mainline DHT. Search results come from a local index this " +
            "app builds itself by observing public DHT traffic - there is no central server.\n\n" +
            "Built with Majorsilence.Forms and MonoTorrent.",
            "About P2PShare",
            MessageBoxButtons.OK,
            MessageBoxIcon.Information);

    internal string ConnectionText => _connectionText;

    internal string StatusText => $"{_statusLabel.Text}   {_indexLabel.Text}";

    internal void RefreshStatusBar()
    {
        var status = _client.Status;
        var compact = Responsive.SizeFor(ClientSize.Width) == LayoutSize.Compact;
        _connectionText = _client.Problem is { } problem
            ? $"Not connected to {_client.Description}: {problem}"
            : $"Connected to {_client.Description}";

        // Words rather than arrow signs: the browser's built-in fonts don't have them all.
        var rates = $"Down {TorrentText.FormatSize(status.DownloadRateBps)}/s   Up {TorrentText.FormatSize(status.UploadRateBps)}/s";
        var parts = new List<string>();
        if (_client.IsRemote && (!compact || _client.Problem is not null)) parts.Add(_connectionText);
        if (!compact) parts.Add($"DHT nodes: {status.Crawler.NodeCount}");
        if (!compact || _client.Problem is null) parts.Add(rates);
        var text = string.Join("   |   ", parts);
        if (_statusLabel.Text != text) _statusLabel.Text = text;

        var indexed = $"Indexed: {status.IndexedTorrents:N0}";
        if (_indexLabel.Text != indexed) _indexLabel.Text = indexed;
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
