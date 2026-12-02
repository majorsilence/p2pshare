using Majorsilence.Forms;
using P2PShare.Core;
using P2PShare.Core.Engine;
using Timer = Majorsilence.Forms.Timer;

namespace P2PShare.Desktop.Tabs;

public sealed class LibraryTab : UserControl
{
    private const string Hint =
        "Shared items are seeded and announced on the DHT. Copy a magnet link to give one to someone. Stopping never deletes your files.";

    private readonly P2PShareService _service;
    private readonly ListView _list;
    private readonly Label _statusLabel;
    private readonly Timer _refreshTimer;
    private readonly Notice _notice = new();

    public LibraryTab(P2PShareService service)
    {
        _service = service;
        BackColor = Theme.PanelBackground;

        var topPanel = new Panel { Dock = DockStyle.Top, Height = 44 };
        var addFolder = new Button { Left = 10, Top = 8, Width = 140, Height = 28, Text = "Share Folder..." };
        addFolder.Click += (_, _) => ShareFolder();
        var addFile = new Button { Left = 158, Top = 8, Width = 120, Height = 28, Text = "Share File..." };
        addFile.Click += (_, _) => ShareFile();
        var stopSharing = new Button { Left = 286, Top = 8, Width = 130, Height = 28, Text = "Stop Sharing" };
        stopSharing.Click += (_, _) => StopSharingSelected();
        var openFolder = new Button { Left = 424, Top = 8, Width = 110, Height = 28, Text = "Open folder" };
        openFolder.Click += (_, _) => OpenSelectedFolder();
        var copyMagnet = new Button { Left = 542, Top = 8, Width = 140, Height = 28, Text = "Copy magnet link" };
        copyMagnet.Click += (_, _) => CopySelectedMagnet();
        topPanel.Controls.Add(addFolder);
        topPanel.Controls.Add(addFile);
        topPanel.Controls.Add(stopSharing);
        topPanel.Controls.Add(openFolder);
        topPanel.Controls.Add(copyMagnet);

        _statusLabel = new Label { Dock = DockStyle.Bottom, Height = 24, TextAlign = ContentAlignment.MiddleLeft, Text = Hint };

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
        Controls.Add(topPanel);

        _refreshTimer = new Timer { Interval = 1000 };
        _refreshTimer.Tick += (_, _) => RefreshList();
        _refreshTimer.Start();
    }

    private async void ShareFolder()
    {
        using var dialog = new FolderBrowserDialog { Description = "Choose a folder to share" };
        var result = FindForm() is Form owner ? dialog.ShowDialog(owner) : dialog.ShowDialog();
        if (result == DialogResult.OK && !string.IsNullOrWhiteSpace(dialog.SelectedPath))
            await ShareAndReport(dialog.SelectedPath);
    }

    private async void ShareFile()
    {
        using var dialog = new OpenFileDialog { Filter = "All files (*.*)|*.*" };
        var result = FindForm() is Form owner ? dialog.ShowDialog(owner) : dialog.ShowDialog();
        if (result == DialogResult.OK && !string.IsNullOrWhiteSpace(dialog.FileName))
            await ShareAndReport(dialog.FileName);
    }

    private async Task ShareAndReport(string path)
    {
        _notice.Show("Preparing to share (large folders take a while to hash)...");
        RefreshList();

        var ok = await _service.AddSharedPathAsync(path);
        if (!ok) MessageBox.Show($"Couldn't start sharing:\n{path}\n\nSee the Network tab's activity log for details.", "Share");
        else _notice.Show("Now sharing. Select it and use \"Copy magnet link\" to give it to someone.");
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
            await _service.RemoveTransferAsync(snapshot.InfoHashHex);
            RefreshList();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Couldn't stop sharing:\n{ex.Message}", "Share");
        }
    }

    private void OpenSelectedFolder()
    {
        if (SelectedTransfer() is { } snapshot) Shell.OpenTransferFolder(snapshot);
    }

    private void CopySelectedMagnet()
    {
        if (SelectedTransfer() is not { } snapshot) return;
        if (_service.Engine.GetMagnetLink(snapshot.InfoHashHex) is { } magnet && Shell.Copy(magnet, "Magnet link"))
            _notice.Show("Magnet link copied.");
        RefreshList();
    }

    private void RefreshList()
    {
        var seeds = _service.Engine.GetSnapshots().Where(s => s.IsSeedOnly).ToList();

        _list.Repopulate(seeds, s => s.InfoHashHex, s =>
        {
            var row = new ListViewItem(s.Name);
            row.SubItems.Add(Format.State(s.State));
            row.SubItems.Add($"{P2PShareService.FormatSize(s.UploadRateBps)}/s");
            row.SubItems.Add(s.AvailablePeers.ToString());
            row.SubItems.Add(P2PShareService.FormatSize(s.TotalSize));
            row.SubItems.Add(s.SavePath);
            return row;
        });

        var text = _notice.Or(Hint);
        if (_statusLabel.Text != text) _statusLabel.Text = text;
    }
}
