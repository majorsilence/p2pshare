using Majorsilence.Forms;
using P2PShare.Core;
using P2PShare.Core.Search;

namespace P2PShare.Desktop.Dialogs;

/// <summary>What is inside a search result, so it can be judged before downloading it.</summary>
public sealed class FilesDialog : Form
{
    internal ListView Files { get; }

    /// <param name="size">The dialog's client size; smaller on a small screen.</param>
    public FilesDialog(SearchResult result, IReadOnlyList<IndexedFile> files, System.Drawing.Size? size = null)
    {
        Text = $"Files - {result.Name}";
        var client = size ?? new System.Drawing.Size(680, 420);
        ClientSize = client;
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;

        var summary = new Label
        {
            Dock = DockStyle.Top,
            Height = client.Width < 500 ? 40 : 28,
            TextAlign = ContentAlignment.MiddleLeft,
            Text = files.Count < result.FileCount
                ? $"{result.FileCount:N0} files, {TorrentText.FormatSize(result.TotalSize)} - the first {files.Count:N0} are listed."
                : $"{result.FileCount:N0} file(s), {TorrentText.FormatSize(result.TotalSize)}",
        };

        var buttons = new Panel { Dock = DockStyle.Bottom, Height = 48 };
        var download = new Button { Left = 10, Top = 8, Width = 110, Height = 32, Text = "Download", DialogResult = DialogResult.OK };
        download.StyleClasses.Add("primary");
        var close = new Button { Left = 128, Top = 8, Width = 90, Height = 32, Text = "Close", DialogResult = DialogResult.Cancel };
        buttons.Controls.Add(download);
        buttons.Controls.Add(close);
        CancelButton = close;

        Files = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, GridLines = true };
        Files.Columns.Add("File", 540);
        Files.Columns.Add("Size", 100);
        ListColumns.Fit(Files, client.Width, 0, 90);
        foreach (var file in files)
        {
            var row = new ListViewItem(file.Path);
            row.SubItems.Add(TorrentText.FormatSize(file.Length));
            Files.Items.Add(row);
        }

        // The fill control goes in first - see MainForm for why.
        Controls.Add(Files);
        Controls.Add(buttons);
        Controls.Add(summary);
    }
}
