using Majorsilence.Forms;
using Majorsilence.Forms.Drawing;
using P2PShare.Core;
using P2PShare.Core.Api;
using P2PShare.Core.Net;
using P2PShare.Desktop.Dialogs;

namespace P2PShare.Desktop.Tabs;

public sealed partial class SettingsTab : UserControl
{
    private readonly IShareClient _client;
    private readonly TextBox _downloadsPath;
    private readonly NumericUpDown _maxDownload;
    private readonly NumericUpDown _maxUpload;
    private readonly NumericUpDown _listenPort;
    private readonly NumericUpDown _dhtPort;
    private readonly NumericUpDown _crawlerPort;
    private readonly TextBox _trackers;
    private readonly CheckBox _trackersForLookups;
    private readonly CheckBox _seederCounts;

    public SettingsTab(IShareClient client)
    {
        _client = client;
        BackColor = Theme.PanelBackground;
        AutoScroll = true;

        var downloadsGroup = new GroupBox { Text = "Downloads" };
        _downloadsPath = new TextBox { ReadOnly = true, Text = client.Settings.DownloadsDirectory };
        var browse = new Button { Text = "Change..." };
        browse.Click += (_, _) => ChangeDownloadsFolder();
        downloadsGroup.Controls.Add(_downloadsPath);
        downloadsGroup.Controls.Add(browse);

        var bandwidthGroup = new GroupBox { Text = "Bandwidth limits (0 = unlimited)" };
        var maxDownLabel = new Label { Text = "Max download (KB/s):" };
        _maxDownload = new NumericUpDown { Maximum = 1_000_000, Value = Clamp(client.Settings.MaxDownloadKBps, 0, 1_000_000) };
        var maxUpLabel = new Label { Text = "Max upload (KB/s):" };
        _maxUpload = new NumericUpDown { Maximum = 1_000_000, Value = Clamp(client.Settings.MaxUploadKBps, 0, 1_000_000) };
        bandwidthGroup.Controls.Add(maxDownLabel);
        bandwidthGroup.Controls.Add(_maxDownload);
        bandwidthGroup.Controls.Add(maxUpLabel);
        bandwidthGroup.Controls.Add(_maxUpload);

        var portsGroup = new GroupBox { Text = "Network ports" };
        var listenLabel = new Label { Text = "Listen port:" };
        _listenPort = new NumericUpDown { Minimum = 1024, Maximum = 65535, Value = ClampPort(client.Settings.ListenPort) };
        var dhtLabel = new Label { Text = "DHT port:" };
        _dhtPort = new NumericUpDown { Minimum = 1024, Maximum = 65535, Value = ClampPort(client.Settings.DhtPort) };
        var crawlerLabel = new Label { Text = "Crawler port:" };
        _crawlerPort = new NumericUpDown { Minimum = 1024, Maximum = 65535, Value = ClampPort(client.Settings.CrawlerPort) };
        portsGroup.Controls.Add(listenLabel);
        portsGroup.Controls.Add(_listenPort);
        portsGroup.Controls.Add(dhtLabel);
        portsGroup.Controls.Add(_dhtPort);
        portsGroup.Controls.Add(crawlerLabel);
        portsGroup.Controls.Add(_crawlerPort);

        var trackersGroup = new GroupBox { Text = "Trackers" };
        var trackersHelp = new Label
        {
            Text = "One announce URL per line (udp://, http:// or https://). Lines starting with # are ignored. Empty = DHT only.",
        };
        string trackerText;
        lock (client.Settings.SyncRoot) trackerText = TrackerList.ToText(client.Settings.Trackers);
        _trackers = new TextBox
        {
            Multiline = true,
            Font = new Font("Consolas", 9f, bold: false, italic: false),
            Text = trackerText,
        };
        _trackersForLookups = new CheckBox { Height = 24, Checked = client.Settings.UseTrackersForLookups };
        _seederCounts = new CheckBox { Height = 24, Checked = client.Settings.ScrapeSeederCounts };
        var resetTrackers = new Button { Text = "Reset to defaults" };
        resetTrackers.Click += (_, _) => _trackers.Text = TrackerList.ToText(TrackerList.Defaults);
        trackersGroup.Controls.Add(trackersHelp);
        trackersGroup.Controls.Add(_trackers);
        trackersGroup.Controls.Add(_trackersForLookups);
        trackersGroup.Controls.Add(_seederCounts);
        trackersGroup.Controls.Add(resetTrackers);

        var hint = new Label { Text = "Ports and bandwidth apply on the next start. Tracker edits apply to anything added afterwards." };

        var save = new Button { Text = "Save Settings" };
        save.Click += async (_, _) => await SaveAsync();

        Controls.Add(downloadsGroup);
        Controls.Add(bandwidthGroup);
        Controls.Add(portsGroup);
        Controls.Add(trackersGroup);
        Controls.Add(hint);
        Controls.Add(save);

        static void At(Control control, int left, int top, int width, int height = 0)
        {
            control.Left = left;
            control.Top = top;
            control.Width = width;
            if (height > 0) control.Height = height;
        }

        void Arrange()
        {
            AutoScrollPosition = new System.Drawing.Point(0, 0); // the positions below are from the top
            var width = Width;
            var compact = Responsive.SizeFor(width) == LayoutSize.Compact;
            var group = Math.Min(700, width - 24 - (compact ? Responsive.ScrollBarWidth : 0));
            var inner = group - 24;

            _trackersForLookups.Text = compact ? "Ask trackers for peers in lookups" : "Also ask a few trackers for peers when looking up search results";
            _seederCounts.Text = compact ? "Show seeder counts (asks trackers)" : "Show seeder counts (asks trackers about the torrents in your index)";

            if (!compact)
            {
                At(downloadsGroup, 12, 12, group, 70);
                At(_downloadsPath, 12, 28, group - 200);
                At(browse, group - 180, 26, 100, 26);

                At(bandwidthGroup, 12, 90, group, 66);
                At(maxDownLabel, 12, 30, 160);
                At(_maxDownload, 180, 28, 100);
                At(maxUpLabel, 300, 30, 150);
                At(_maxUpload, 460, 28, 100);

                At(portsGroup, 12, 164, group, 66);
                At(listenLabel, 12, 30, 80);
                At(_listenPort, 96, 28, 90);
                At(dhtLabel, 206, 30, 70);
                At(_dhtPort, 280, 28, 90);
                At(crawlerLabel, 390, 30, 90);
                At(_crawlerPort, 484, 28, 90);

                At(trackersGroup, 12, 238, group, 231);
                At(trackersHelp, 12, 22, inner, 18);
                At(_trackers, 12, 44, inner, 108);
                At(_trackersForLookups, 12, 164, inner - 150, 24);
                At(_seederCounts, 12, 192, inner, 24);
                At(resetTrackers, group - 140, 162, 128, 26);

                At(hint, 12, 477, group, 20);
                At(save, 12, 503, 120, 30);
                return;
            }

            // A phone: everything in one column, taller rows, the page scrolls.
            At(downloadsGroup, 12, 8, group, 108);
            At(_downloadsPath, 12, 28, inner);
            At(browse, 12, 62, 120, 36);

            At(bandwidthGroup, 12, 124, group, 104);
            At(maxDownLabel, 12, 32, 170);
            At(_maxDownload, 190, 28, 100);
            At(maxUpLabel, 12, 70, 170);
            At(_maxUpload, 190, 66, 100);

            At(portsGroup, 12, 236, group, 142);
            At(listenLabel, 12, 32, 170);
            At(_listenPort, 190, 28, 100);
            At(dhtLabel, 12, 70, 170);
            At(_dhtPort, 190, 66, 100);
            At(crawlerLabel, 12, 108, 170);
            At(_crawlerPort, 190, 104, 100);

            At(trackersGroup, 12, 386, group, 316);
            At(trackersHelp, 12, 22, inner, 56);
            At(_trackers, 12, 84, inner, 120);
            At(_trackersForLookups, 12, 212, inner, 28);
            At(_seederCounts, 12, 242, inner, 28);
            At(resetTrackers, 12, 274, 160, 34);

            At(hint, 12, 710, group, 52);
            At(save, 12, 766, group, 40);
        }

        this.OnWidthChange(Arrange);
    }

    // A hand-edited settings.json can hold values outside what the controls accept, and assigning
    // one to a NumericUpDown throws - which would stop the whole window from opening.
    private static int Clamp(int value, int min, int max) => Math.Clamp(value, min, max);

    private static int ClampPort(int port) => Math.Clamp(port, 1024, 65535);

    private async void ChangeDownloadsFolder()
    {
        if (_client.IsRemote)
        {
            // The folder picker shows this machine's disks; the service saves to its own.
            using var prompt = new PromptDialog(
                "Downloads folder", "Full path of the folder to save downloads in, on the machine running the service:", _downloadsPath.Text,
                Ask.Fitting(this, 460, 160));
            if (await Ask.DialogAsync(this, prompt) == DialogResult.OK && !string.IsNullOrWhiteSpace(prompt.Value)) _downloadsPath.Text = prompt.Value.Trim();
            return;
        }

        using var dialog = new FolderBrowserDialog { Description = "Choose where downloaded files are saved", SelectedPath = _client.Settings.DownloadsDirectory };
        var result = FindForm() is Form owner ? await dialog.ShowDialogAsync(owner) : await dialog.ShowDialogAsync();
        if (result == DialogResult.OK && !string.IsNullOrWhiteSpace(dialog.SelectedPath))
            _downloadsPath.Text = dialog.SelectedPath;
    }

    internal async Task SaveAsync()
    {
        // Check the tracker list first, so a typo is pointed out instead of silently dropped.
        var trackers = TrackerList.Parse(_trackers.Text);
        if (trackers.Rejected.Count > 0)
        {
            var shown = string.Join(Environment.NewLine, trackers.Rejected.Take(5).Select(r => $"  {r.Line}  ({r.Reason})"));
            var more = trackers.Rejected.Count > 5 ? $"{Environment.NewLine}  ...and {trackers.Rejected.Count - 5} more" : "";
            await Ask.MessageAsync(this, $"These tracker lines can't be used, so nothing was saved:{Environment.NewLine}{shown}{more}", "P2PShare");
            return;
        }

        lock (_client.Settings.SyncRoot)
        {
            _client.Settings.Trackers = trackers.Valid.ToList();
            _client.Settings.UseTrackersForLookups = _trackersForLookups.Checked;
            _client.Settings.ScrapeSeederCounts = _seederCounts.Checked;
        }

        _client.Settings.DownloadsDirectory = _downloadsPath.Text;
        _client.Settings.MaxDownloadKBps = (int)_maxDownload.Value;
        _client.Settings.MaxUploadKBps = (int)_maxUpload.Value;
        _client.Settings.ListenPort = (int)_listenPort.Value;
        _client.Settings.DhtPort = (int)_dhtPort.Value;
        _client.Settings.CrawlerPort = (int)_crawlerPort.Value;
        try
        {
            await _client.SaveSettingsAsync();
            await Ask.MessageAsync(this, "Settings saved.", "P2PShare");
        }
        catch (Exception ex)
        {
            await Ask.MessageAsync(this, $"Couldn't save the settings:\n{ex.Message}", "P2PShare");
        }
    }
}
