using Majorsilence.Forms;
using P2PShare.Core;
using P2PShare.Core.Search;

namespace P2PShare.Desktop.Dialogs;

/// <summary>What is inside a search result, so it can be judged before downloading it.</summary>
public sealed class FilesDialog : Form
{
    internal ListView Files { get; }

    public FilesDialog(SearchResult result, IReadOnlyList<IndexedFile> files)
    {
        Text = $"Files - {result.Name}";
        ClientSize = new System.Drawing.Size(680, 420);
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;
        BackColor = Theme.PanelBackground;

        var summary = new Label
        {
            Dock = DockStyle.Top,
            Height = 28,
            TextAlign = ContentAlignment.MiddleLeft,
            Text = files.Count < result.FileCount
                ? $"{result.FileCount:N0} files, {P2PShareService.FormatSize(result.TotalSize)} - the first {files.Count:N0} are listed."
                : $"{result.FileCount:N0} file(s), {P2PShareService.FormatSize(result.TotalSize)}",
        };

        var buttons = new Panel { Dock = DockStyle.Bottom, Height = 44 };
        var download = new Button { Left = 10, Top = 8, Width = 110, Height = 28, Text = "Download", DialogResult = DialogResult.OK };
        var close = new Button { Left = 128, Top = 8, Width = 90, Height = 28, Text = "Close", DialogResult = DialogResult.Cancel };
        buttons.Controls.Add(download);
        buttons.Controls.Add(close);
        CancelButton = close;

        Files = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, GridLines = true };
        Files.Columns.Add("File", 540);
        Files.Columns.Add("Size", 100);
        foreach (var file in files)
        {
            var row = new ListViewItem(file.Path);
            row.SubItems.Add(P2PShareService.FormatSize(file.Length));
            Files.Items.Add(row);
        }

        // The fill control goes in first - see MainForm for why.
        Controls.Add(Files);
        Controls.Add(buttons);
        Controls.Add(summary);
    }
}
