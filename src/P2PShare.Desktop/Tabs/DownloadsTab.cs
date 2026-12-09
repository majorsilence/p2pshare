using System.Text.RegularExpressions;
using Majorsilence.Forms;
using MonoTorrent.Client;
using P2PShare.Core;
using P2PShare.Core.Api;
using P2PShare.Core.Engine;
using P2PShare.Desktop.Dialogs;
using Timer = Majorsilence.Forms.Timer;

namespace P2PShare.Desktop.Tabs;

public sealed partial class DownloadsTab : UserControl
{
    private const int MaxTorrentFileBytes = 5 * 1024 * 1024; // what a service accepts

    private readonly Panel _topPanel;
    private readonly ToolItem[] _tools;
    private readonly IShareClient _client;
    private readonly ListView _list;
    private readonly Label _statusLabel;
    private readonly Timer _refreshTimer;
    private readonly Notice _notice = new();

    public DownloadsTab(IShareClient client)
    {
        _client = client;

        _topPanel = new Panel { Dock = DockStyle.Top, Height = 44 };
        var addMagnet = new Button { Text = "Add Magnet..." };
        addMagnet.StyleClasses.Add("primary");
        addMagnet.Click += (_, _) => AddMagnet();
        var addTorrent = new Button { Text = "Add .torrent..." };
        addTorrent.Click += (_, _) => AddTorrentFile();
        var pause = new Button { Text = "Pause" };
        pause.Click += (_, _) => WithSelected(s => _client.PauseAsync(s.InfoHashHex));
        var resume = new Button { Text = "Resume" };
        resume.Click += (_, _) => WithSelected(s => _client.ResumeAsync(s.InfoHashHex));
        var remove = new Button { Text = "Remove" };
        remove.Click += (_, _) => RemoveSelected();
        var openFolder = new Button { Text = "Open folder" };
        openFolder.Click += (_, _) => OpenSelectedFolder();
        var copyMagnet = new Button { Text = "Copy magnet link" };
        copyMagnet.Click += (_, _) => CopySelectedMagnet();
        _tools = new[]
        {
            new ToolItem(addMagnet, 130) { Span = 3 },
            new ToolItem(addTorrent, 140) { Span = 3 },
            new ToolItem(pause, 70),
            new ToolItem(resume, 74),
            new ToolItem(remove, 78),
            new ToolItem(openFolder, 110) { Span = 3 },
            new ToolItem(copyMagnet, 130) { Span = 3 },
        };
        foreach (var item in _tools) _topPanel.Controls.Add(item.Control);

        _statusLabel = new Label { Dock = DockStyle.Bottom, Height = 24, TextAlign = ContentAlignment.MiddleLeft };
        _statusLabel.StyleClasses.Add("status");

        _list = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            GridLines = true,
            MultiSelect = false,
        };
        _list.Columns.Add("Name", 300);
        _list.Columns.Add("Progress", 70);
        _list.Columns.Add("Status", 90);
        _list.Columns.Add("Time left", 70);
        _list.Columns.Add("Down", 80);
        _list.Columns.Add("Up", 80);
        _list.Columns.Add("Peers", 50);
        _list.Columns.Add("Size", 90);
        _list.Columns.Add("Role", 60);

        var context = new ContextMenuStrip();
        context.Items.Add(new ToolStripMenuItem("Open folder", null, (_, _) => OpenSelectedFolder()));
        context.Items.Add(new ToolStripMenuItem("Copy magnet link", null, (_, _) => CopySelectedMagnet()));
        context.Items.Add(new ToolStripMenuItem("Pause", null, (_, _) => WithSelected(s => _client.PauseAsync(s.InfoHashHex))));
        context.Items.Add(new ToolStripMenuItem("Resume", null, (_, _) => WithSelected(s => _client.ResumeAsync(s.InfoHashHex))));
        context.Items.Add(new ToolStripMenuItem("Remove...", null, (_, _) => RemoveSelected()));
        _list.ContextMenuStrip = context;
        _list.ItemDoubleClicked += (_, _) => OpenSelectedFolder();
        _list.KeyDown += (_, e) => { if (e.KeyCode == Keys.Delete) RemoveSelected(); };

        Controls.Add(_list);
        Controls.Add(_statusLabel);
        Controls.Add(_topPanel);
        this.OnWidthChange(Arrange);

        _refreshTimer = new Timer { Interval = 1000 };
        _refreshTimer.Tick += (_, _) => RefreshList();
        _refreshTimer.Start();
        RefreshList();
    }

    private void Arrange()
    {
        var size = Responsive.SizeFor(Width);
        _topPanel.Height = Toolbar.Arrange(_tools, Width, size == LayoutSize.Compact);
        _statusLabel.Height = size == LayoutSize.Compact ? 36 : 24;
        ListColumns.Fit(_list, Width, size switch
        {
            LayoutSize.Compact => new[] { 0, 62, 84, 0, 0, 0, 0, 0, 0 },
            LayoutSize.Medium => new[] { 0, 70, 90, 70, 80, 0, 0, 90, 0 },
            _ => new[] { 0, 70, 90, 70, 80, 80, 50, 90, 60 },
        });
    }

    /// <summary>
    /// The clipboard text if it is something "Add Magnet" accepts, else empty. Deliberately does not
    /// go through <see cref="DownloadSource.Parse"/>: that checks the disk, and merely opening a
    /// dialog must not probe whatever path happens to be on the clipboard.
    /// </summary>
    internal static string MagnetFrom(string? clipboard)
    {
        var text = clipboard?.Trim() ?? "";
        return text.StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase) || Regex.IsMatch(text, "^[0-9a-fA-F]{40}$")
            ? text
            : "";
    }

    private async void AddMagnet()
    {
        var suggested = "";
        try { suggested = MagnetFrom(Clipboard.GetText()); }
        catch (Exception) { /* an unreadable clipboard just means an empty box */ }

        using var dialog = new PromptDialog(
            "Add Magnet Link", "Paste a magnet: link (or a 40-character info-hash) to start downloading:", suggested,
            Ask.Fitting(this, 460, 160));
        if (await Ask.DialogAsync(this, dialog) == DialogResult.OK && !string.IsNullOrWhiteSpace(dialog.Value))
            await AddAsync(() => _client.AddDownloadAsync(dialog.Value), "Add Magnet");
    }

    // Reads the picked file itself: a browser hands over its contents, never a path.
    private async void AddTorrentFile()
    {
        using var dialog = new OpenFileDialog { Filter = "Torrent files (*.torrent)|*.torrent|All files (*.*)|*.*" };
        var chosen = FindForm() is Form owner ? await dialog.ShowDialogAsync(owner) : await dialog.ShowDialogAsync();
        if (chosen != DialogResult.OK || string.IsNullOrWhiteSpace(dialog.FileName)) return;

        byte[] contents;
        try
        {
            await using var file = await dialog.OpenFileAsync();
            contents = await ReadTorrentAsync(file);
        }
        catch (Exception ex)
        {
            await Ask.MessageAsync(this, $"Couldn't read that file:\n{ex.Message}", "Add Torrent");
            return;
        }

        await AddAsync(() => _client.AddTorrentAsync(contents), "Add Torrent");
    }

    internal static async Task<byte[]> ReadTorrentAsync(Stream file)
    {
        using var copy = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int read;
        while ((read = await file.ReadAsync(buffer)) > 0)
        {
            if (copy.Length + read > MaxTorrentFileBytes) throw new IOException("That file is too large to be a .torrent file.");
            copy.Write(buffer, 0, read);
        }
        return copy.ToArray();
    }

    // Adding is asynchronous, so errors (a bad magnet, a corrupt .torrent) only surface when it is
    // awaited. Previously the task was dropped and the user was never told it had failed.
    private async Task AddAsync(Func<Task<TransferSnapshot>> add, string caption)
    {
        try
        {
            var added = await add();
            _notice.Show($"Added: {TorrentText.SanitizeName(added.Name, added.InfoHashHex)}");
            RefreshList();
        }
        catch (Exception ex)
        {
            await Ask.MessageAsync(this, $"Couldn't add that download:\n{ex.Message}", caption);
        }
    }

    private TransferSnapshot? SelectedTransfer()
    {
        if (_list.SelectedItem?.Tag is TransferSnapshot snapshot) return snapshot;
        _notice.Show("Select a transfer first.");
        RefreshStatus(_client.Transfers);
        return null;
    }

    private void WithSelected(Func<TransferSnapshot, Task> action)
    {
        if (SelectedTransfer() is { } snapshot) Run(() => action(snapshot));
    }

    private async void Run(Func<Task> action)
    {
        try
        {
            await action();
            RefreshList();
        }
        catch (Exception ex)
        {
            await Ask.MessageAsync(this, ex.Message, "P2PShare");
        }
    }

    private async void RemoveSelected()
    {
        if (SelectedTransfer() is not { } snapshot) return;

        var name = TorrentText.SanitizeName(snapshot.Name, snapshot.InfoHashHex);
        var answer = await Ask.MessageAsync(
            this, $"Remove \"{name}\" from the list?\n\nFiles already on disk are kept.",
            "Remove transfer", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        // Act on what the question named, whatever the list has selected by now.
        if (answer == DialogResult.Yes)
            Run(() => _client.RemoveTransferAsync(snapshot.InfoHashHex));
    }

    private void OpenSelectedFolder()
    {
        if (SelectedTransfer() is not { } snapshot) return;

        // A folder on a service's machine can't be opened from here; say where it is instead.
        if (_client.IsRemote) _notice.Show($"On the machine running the service: {Shell.FolderOf(snapshot)}");
        else _ = Shell.OpenTransferFolderAsync(this, snapshot);
        RefreshStatus(_client.Transfers);
    }

    private async void CopySelectedMagnet()
    {
        if (SelectedTransfer() is not { } snapshot) return;
        try
        {
            if (await _client.GetMagnetLinkAsync(snapshot.InfoHashHex) is { } magnet && await Shell.CopyAsync(this, magnet, "Magnet link"))
                _notice.Show("Magnet link copied.");
        }
        catch (Exception ex)
        {
            await Ask.MessageAsync(this, $"Couldn't get the magnet link:\n{ex.Message}", "P2PShare");
        }
        RefreshStatus(_client.Transfers);
    }

    private void RefreshList()
    {
        var snapshots = _client.Transfers;
        _list.Repopulate(snapshots, s => s.InfoHashHex, s =>
        {
            var row = new ListViewItem(s.Name);
            row.SubItems.Add($"{s.ProgressPercent:0.0}%");
            row.SubItems.Add(Format.State(s.State));
            row.SubItems.Add(Format.TimeLeft(s));
            row.SubItems.Add($"{TorrentText.FormatSize(s.DownloadRateBps)}/s");
            row.SubItems.Add($"{TorrentText.FormatSize(s.UploadRateBps)}/s");
            row.SubItems.Add(s.AvailablePeers.ToString());
            row.SubItems.Add(TorrentText.FormatSize(s.TotalSize));
            row.SubItems.Add(s.IsSeedOnly ? "Seed" : "Leech");
            return row;
        });
        RefreshStatus(snapshots);
    }

    private void RefreshStatus(IReadOnlyList<TransferSnapshot> snapshots)
    {
        var summary = snapshots.Count == 0
            ? "No transfers yet. Double-click a search result, or use Add Magnet."
            : $"{snapshots.Count} transfer(s), {snapshots.Count(s => s.State == TorrentState.Downloading)} downloading. " +
              "Double-click one to open its folder.";
        var text = _notice.Or(summary);
        if (_statusLabel.Text != text) _statusLabel.Text = text;
    }
}
