using System.Text.RegularExpressions;
using Majorsilence.Forms;
using MonoTorrent.Client;
using P2PShare.Core;
using P2PShare.Core.Api;
using P2PShare.Core.Engine;
using P2PShare.Core.Search;
using P2PShare.Desktop.Dialogs;
using Timer = Majorsilence.Forms.Timer;

namespace P2PShare.Desktop.Tabs;

public sealed class DownloadsTab : UserControl
{
    private readonly IShareClient _client;
    private readonly ListView _list;
    private readonly Label _statusLabel;
    private readonly Timer _refreshTimer;
    private readonly Notice _notice = new();

    public DownloadsTab(P2PShareService service) : this(new LocalClient(service)) { }

    public DownloadsTab(IShareClient client)
    {
        _client = client;
        BackColor = Theme.PanelBackground;

        var topPanel = new Panel { Dock = DockStyle.Top, Height = 44 };
        var addMagnet = new Button { Left = 10, Top = 8, Width = 130, Height = 28, Text = "Add Magnet..." };
        addMagnet.Click += (_, _) => AddMagnet();
        var addTorrent = new Button { Left = 148, Top = 8, Width = 140, Height = 28, Text = "Add .torrent..." };
        addTorrent.Click += (_, _) => AddTorrentFile();
        var pause = new Button { Left = 298, Top = 8, Width = 70, Height = 28, Text = "Pause" };
        pause.Click += (_, _) => WithSelected(s => _client.PauseAsync(s.InfoHashHex));
        var resume = new Button { Left = 372, Top = 8, Width = 74, Height = 28, Text = "Resume" };
        resume.Click += (_, _) => WithSelected(s => _client.ResumeAsync(s.InfoHashHex));
        var remove = new Button { Left = 450, Top = 8, Width = 78, Height = 28, Text = "Remove" };
        remove.Click += (_, _) => RemoveSelected();
        var openFolder = new Button { Left = 538, Top = 8, Width = 110, Height = 28, Text = "Open folder" };
        openFolder.Click += (_, _) => OpenSelectedFolder();
        var copyMagnet = new Button { Left = 652, Top = 8, Width = 130, Height = 28, Text = "Copy magnet link" };
        copyMagnet.Click += (_, _) => CopySelectedMagnet();
        topPanel.Controls.Add(addMagnet);
        topPanel.Controls.Add(addTorrent);
        topPanel.Controls.Add(pause);
        topPanel.Controls.Add(resume);
        topPanel.Controls.Add(remove);
        topPanel.Controls.Add(openFolder);
        topPanel.Controls.Add(copyMagnet);

        _statusLabel = new Label { Dock = DockStyle.Bottom, Height = 24, TextAlign = ContentAlignment.MiddleLeft };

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
        Controls.Add(topPanel);

        _refreshTimer = new Timer { Interval = 1000 };
        _refreshTimer.Tick += (_, _) => RefreshList();
        _refreshTimer.Start();
        RefreshList();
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

        using var dialog = new PromptDialog("Add Magnet Link", "Paste a magnet: link (or a 40-character info-hash) to start downloading:", suggested);
        var result = FindForm() is Form owner ? dialog.ShowDialog(owner) : dialog.ShowDialog();
        if (result == DialogResult.OK && !string.IsNullOrWhiteSpace(dialog.Value))
            await AddAsync(() => _client.AddDownloadAsync(dialog.Value), "Add Magnet");
    }

    private async void AddTorrentFile()
    {
        using var dialog = new OpenFileDialog { Filter = "Torrent files (*.torrent)|*.torrent|All files (*.*)|*.*" };
        var result = FindForm() is Form owner ? dialog.ShowDialog(owner) : dialog.ShowDialog();
        if (result == DialogResult.OK && !string.IsNullOrWhiteSpace(dialog.FileName))
            await AddAsync(() => _client.AddTorrentFileAsync(dialog.FileName), "Add Torrent");
    }

    // Adding is asynchronous, so errors (a bad magnet, a corrupt .torrent) only surface when it is
    // awaited. Previously the task was dropped and the user was never told it had failed.
    private async Task AddAsync(Func<Task<TransferSnapshot>> add, string caption)
    {
        try
        {
            var added = await add();
            _notice.Show($"Added: {SearchIndex.SanitizeName(added.Name, added.InfoHashHex)}");
            RefreshList();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Couldn't add that download:\n{ex.Message}", caption);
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
            MessageBox.Show(ex.Message, "P2PShare");
        }
    }

    private void RemoveSelected()
    {
        if (SelectedTransfer() is not { } snapshot) return;

        var name = SearchIndex.SanitizeName(snapshot.Name, snapshot.InfoHashHex);
        var answer = MessageBox.Show(
            $"Remove \"{name}\" from the list?\n\nFiles already on disk are kept.",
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
        else Shell.OpenTransferFolder(snapshot);
        RefreshStatus(_client.Transfers);
    }

    private async void CopySelectedMagnet()
    {
        if (SelectedTransfer() is not { } snapshot) return;
        try
        {
            if (await _client.GetMagnetLinkAsync(snapshot.InfoHashHex) is { } magnet && Shell.Copy(magnet, "Magnet link"))
                _notice.Show("Magnet link copied.");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Couldn't get the magnet link:\n{ex.Message}", "P2PShare");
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
            row.SubItems.Add($"{P2PShareService.FormatSize(s.DownloadRateBps)}/s");
            row.SubItems.Add($"{P2PShareService.FormatSize(s.UploadRateBps)}/s");
            row.SubItems.Add(s.AvailablePeers.ToString());
            row.SubItems.Add(P2PShareService.FormatSize(s.TotalSize));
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
