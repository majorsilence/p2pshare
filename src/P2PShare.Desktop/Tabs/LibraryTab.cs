using Majorsilence.Forms;
using P2PShare.Core;
using P2PShare.Core.Api;
using P2PShare.Core.Engine;
using P2PShare.Desktop.Dialogs;
using Timer = Majorsilence.Forms.Timer;

namespace P2PShare.Desktop.Tabs;

public sealed partial class LibraryTab : UserControl
{
    private const string Hint =
        "Shared items are seeded and announced on the DHT. Copy a magnet link to give one to someone. Stopping never deletes your files.";

    private readonly IShareClient _client;
    private readonly ListView _list;
    private readonly Label _statusLabel;
    private readonly Timer _refreshTimer;
    private readonly Notice _notice = new();
    private readonly Panel _topPanel;
    private readonly ToolItem[] _tools;

    public LibraryTab(IShareClient client)
    {
        _client = client;

        _topPanel = new Panel { Dock = DockStyle.Top, Height = 44 };
        var addFolder = new Button { Text = "Share Folder..." };
        addFolder.StyleClasses.Add("primary");
        addFolder.Click += (_, _) => ShareFolder();
        var addFile = new Button { Text = "Share File..." };
        addFile.Click += (_, _) => ShareFile();
        var stopSharing = new Button { Text = "Stop Sharing" };
        stopSharing.Click += (_, _) => StopSharingSelected();
        var openFolder = new Button { Text = "Open folder" };
        openFolder.Click += (_, _) => OpenSelectedFolder();
        var copyMagnet = new Button { Text = "Copy magnet link" };
        copyMagnet.Click += (_, _) => CopySelectedMagnet();
        _tools = new[]
        {
            new ToolItem(addFolder, 140) { Span = 3 },
            new ToolItem(addFile, 120) { Span = 3 },
            new ToolItem(stopSharing, 130),
            new ToolItem(openFolder, 110),
            new ToolItem(copyMagnet, 140),
        };
        foreach (var item in _tools) _topPanel.Controls.Add(item.Control);

        _statusLabel = new Label { Dock = DockStyle.Bottom, Height = 24, TextAlign = ContentAlignment.MiddleLeft, Text = Hint };
        _statusLabel.StyleClasses.Add("status");

        _list = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            GridLines = true,
            MultiSelect = false,
        };
        _list.Columns.Add("Name", 280);
        _list.Columns.Add("Status", 100);
        _list.Columns.Add("Up", 90);
        _list.Columns.Add("Peers", 60);
        _list.Columns.Add("Size", 100);
        _list.Columns.Add("Path", 260);

        var context = new ContextMenuStrip();
        context.Items.Add(new ToolStripMenuItem("Copy magnet link", null, (_, _) => CopySelectedMagnet()));
        context.Items.Add(new ToolStripMenuItem("Open folder", null, (_, _) => OpenSelectedFolder()));
        context.Items.Add(new ToolStripMenuItem("Stop sharing", null, (_, _) => StopSharingSelected()));
        _list.ContextMenuStrip = context;
        _list.ItemDoubleClicked += (_, _) => OpenSelectedFolder();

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
        _statusLabel.Height = size == LayoutSize.Expanded ? 24 : 52; // the hint is a long sentence
        ListColumns.Fit(_list, Width, size switch
        {
            LayoutSize.Compact => new[] { 0, 90, 0, 0, 80, 0 },
            LayoutSize.Medium => new[] { 0, 100, 90, 60, 100, 0 },
            _ => new[] { 0, 100, 90, 60, 100, 260 },
        });
    }

    private async void ShareFolder()
    {
        if (_client.IsRemote)
        {
            await ShareRemotePathAsync("folder");
            return;
        }

        using var dialog = new FolderBrowserDialog { Description = "Choose a folder to share" };
        var result = FindForm() is Form owner ? await dialog.ShowDialogAsync(owner) : await dialog.ShowDialogAsync();
        if (result == DialogResult.OK && !string.IsNullOrWhiteSpace(dialog.SelectedPath))
            await ShareAndReport(dialog.SelectedPath);
    }

    private async void ShareFile()
    {
        if (_client.IsRemote)
        {
            await ShareRemotePathAsync("file");
            return;
        }

        using var dialog = new OpenFileDialog { Filter = "All files (*.*)|*.*" };
        var result = FindForm() is Form owner ? await dialog.ShowDialogAsync(owner) : await dialog.ShowDialogAsync();
        if (result == DialogResult.OK && !string.IsNullOrWhiteSpace(dialog.FileName))
            await ShareAndReport(dialog.FileName);
    }

    // The folder pickers show this machine's disks; a service shares its own, so the path is typed.
    private async Task ShareRemotePathAsync(string what)
    {
        using var dialog = new PromptDialog(
            $"Share a {what}",
            $"Full path of the {what} to share, on the machine running the service:", "", Ask.Fitting(this, 460, 160));
        if (await Ask.DialogAsync(this, dialog) == DialogResult.OK && !string.IsNullOrWhiteSpace(dialog.Value))
            await ShareAndReport(dialog.Value.Trim());
    }

    private async Task ShareAndReport(string path)
    {
        _notice.Show("Preparing to share (large folders take a while to hash)...");
        RefreshList();

        try
        {
            var ok = await _client.ShareAsync(path);
            if (!ok) await Ask.MessageAsync(this, $"Couldn't start sharing:\n{path}\n\nSee the Network tab's activity log for details.", "Share");
            else _notice.Show("Now sharing. Select it and use \"Copy magnet link\" to give it to someone.");
        }
        catch (Exception ex)
        {
            await Ask.MessageAsync(this, $"Couldn't start sharing:\n{path}\n\n{ex.Message}", "Share");
        }
        RefreshList();
    }

    private TransferSnapshot? SelectedTransfer()
    {
        if (_list.SelectedItem?.Tag is TransferSnapshot snapshot) return snapshot;
        _notice.Show("Select a shared item first.");
        RefreshList();
        return null;
    }

    private async void StopSharingSelected()
    {
        if (SelectedTransfer() is not { } snapshot) return;

        try
        {
            await _client.RemoveTransferAsync(snapshot.InfoHashHex);
            RefreshList();
        }
        catch (Exception ex)
        {
            await Ask.MessageAsync(this, $"Couldn't stop sharing:\n{ex.Message}", "Share");
        }
    }

    private void OpenSelectedFolder()
    {
        if (SelectedTransfer() is not { } snapshot) return;

        // A folder on a service's machine can't be opened from here; say where it is instead.
        if (_client.IsRemote) _notice.Show($"On the machine running the service: {Shell.FolderOf(snapshot)}");
        else _ = Shell.OpenTransferFolderAsync(this, snapshot);
        RefreshList();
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
        RefreshList();
    }

    private void RefreshList()
    {
        var seeds = _client.Transfers.Where(s => s.IsSeedOnly).ToList();

        _list.Repopulate(seeds, s => s.InfoHashHex, s =>
        {
            var row = new ListViewItem(s.Name);
            row.SubItems.Add(Format.State(s.State));
            row.SubItems.Add($"{TorrentText.FormatSize(s.UploadRateBps)}/s");
            row.SubItems.Add(s.AvailablePeers.ToString());
            row.SubItems.Add(TorrentText.FormatSize(s.TotalSize));
            row.SubItems.Add(s.SavePath);
            return row;
        });

        var text = _notice.Or(Hint);
        if (_statusLabel.Text != text) _statusLabel.Text = text;
    }
}
