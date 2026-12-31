using Majorsilence.Forms;
using Majorsilence.Forms.Drawing;
using P2PShare.Core;
using P2PShare.Core.Api;
using P2PShare.Core.Settings;
using P2PShare.Desktop.Dialogs;
using Timer = Majorsilence.Forms.Timer;

namespace P2PShare.Desktop.Tabs;

public sealed partial class NetworkTab : UserControl
{
    // The log is a plain text box; without a cap a long-running crawler would grow it forever.
    private const int MaxLogLines = 500;
    private const int MaxPendingLogLines = 2000;

    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _pendingLog = new();
    private readonly IShareClient _client;
    private readonly Label _crawlerNodesLabel;
    private readonly Label _queriesLabel;
    private readonly Label _uniqueHashesLabel;
    private readonly Label _lookupsLabel;
    private readonly Label _samplingLabel;
    private readonly Label _engineDhtLabel;
    private readonly Label _indexLabel;
    private readonly NumericUpDown _maxTorrents;
    private readonly NumericUpDown _maxAgeDays;
    private readonly Notice _notice = new();
    private bool _busy;
    private readonly TextBox _log;
    private readonly MeshView _mesh = new();
    private Task<MeshSnapshot>? _pendingMesh;
    private readonly Queue<string> _logLines = new();
    private readonly Timer _refreshTimer;
    private readonly Action<int> _arrange;
    private readonly DateTime _openedUtc = DateTime.UtcNow; // the tab is built at start-up

    public NetworkTab(IShareClient client)
    {
        _client = client;

        var statsPanel = new Panel { Dock = DockStyle.Top, Height = 258, AutoScroll = true };

        var explanation = new Label
        {
            Text = "This app has no central server. The crawler below is its own small DHT node, watching the " +
                   "public mainline BitTorrent network and learning what torrents are circulating right now.",
        };

        _crawlerNodesLabel = new Label { Text = "Crawler DHT nodes known: 0" };
        _queriesLabel = new Label { Text = "DHT queries observed: 0" };
        _uniqueHashesLabel = new Label { Text = "Unique info-hashes observed: 0" };
        _lookupsLabel = new Label { Text = "Metadata lookups: 0 tried, 0 resolved, 0 waiting" };
        _samplingLabel = new Label { Text = "Sampling nodes for info-hashes: 0 asked, 0 answered, 0 received" };
        _engineDhtLabel = new Label { Text = "Download engine DHT: starting..." };

        _indexLabel = new Label { Text = "Search index: ..." };

        // The limits are saved when "Prune now" is pressed; the periodic pruning uses what was saved.
        var keepLabel = new Label { Text = "Keep at most" };
        _maxTorrents = new NumericUpDown
        {
            Maximum = 100_000_000,
            Value = Math.Clamp(client.Settings.IndexMaxTorrents, 0, 100_000_000),
        };
        var torrentsLabel = new Label { Text = "torrents (0 = no limit)," };
        var ageLabel = new Label { Text = "and drop ones not seen for" };
        _maxAgeDays = new NumericUpDown
        {
            Maximum = AppSettings.MaxIndexMaxAgeDays,
            Value = Math.Clamp(client.Settings.IndexMaxAgeDays, 0, AppSettings.MaxIndexMaxAgeDays),
        };
        var daysLabel = new Label { Text = "days (0 = never)" };
        var pruneNow = new Button { Text = "Prune now" };
        pruneNow.Click += async (_, _) => await PruneNowAsync();
        var shrink = new Button { Text = "Shrink file" };
        shrink.Click += async (_, _) => await ShrinkFileAsync();

        statsPanel.Controls.Add(explanation);
        statsPanel.Controls.Add(_indexLabel);
        statsPanel.Controls.Add(keepLabel);
        statsPanel.Controls.Add(_maxTorrents);
        statsPanel.Controls.Add(torrentsLabel);
        statsPanel.Controls.Add(ageLabel);
        statsPanel.Controls.Add(_maxAgeDays);
        statsPanel.Controls.Add(daysLabel);
        statsPanel.Controls.Add(pruneNow);
        statsPanel.Controls.Add(shrink);
        statsPanel.Controls.Add(_crawlerNodesLabel);
        statsPanel.Controls.Add(_queriesLabel);
        statsPanel.Controls.Add(_uniqueHashesLabel);
        statsPanel.Controls.Add(_lookupsLabel);
        statsPanel.Controls.Add(_samplingLabel);
        statsPanel.Controls.Add(_engineDhtLabel);

        var logLabel = new Label { Dock = DockStyle.Bottom, Height = 20, Text = "Activity log:" };

        _log = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
        };
        _log.StyleClasses.Add("console");
        _log.StyleClasses.Add("mono");

        Controls.Add(_log);
        Controls.Add(_mesh);
        Controls.Add(logLabel);
        Controls.Add(statsPanel);

        var stats = new[] { _crawlerNodesLabel, _queriesLabel, _uniqueHashesLabel, _lookupsLabel, _samplingLabel, _engineDhtLabel };
        _arrange = width =>
        {
            statsPanel.AutoScrollPosition = new System.Drawing.Point(0, 0);
            static void At(Control control, int left, int top, int width, int height = 0)
            {
                control.Left = left;
                control.Top = top;
                control.Width = width;
                if (height > 0) control.Height = height;
            }

            // Beside the log where there is room; on a phone, with the figures it scrolls with.
            var compact = Responsive.SizeFor(width) == LayoutSize.Compact;
            var home = compact ? (Control)statsPanel : this;
            if (_mesh.Parent != home)
            {
                _mesh.Parent?.Controls.Remove(_mesh);
                _mesh.Dock = compact ? DockStyle.None : DockStyle.Right;
                home.Controls.Add(_mesh);
                // Docked before the log takes the rest, and after the label and the figures.
                if (!compact) home.Controls.SetChildIndex(_mesh, home.Controls.IndexOf(_log) + 1);
            }

            if (!compact)
            {
                _mesh.Width = Math.Clamp(width * 45 / 100, 280, 620);
                At(explanation, 10, 8, Math.Min(960, width - 20), 36);
                for (var i = 0; i < stats.Length; i++) At(stats[i], 10, 48 + 24 * i, Math.Min(780, width - 20), 20);
                At(_indexLabel, 10, 196, width - 20, width < 960 ? 36 : 20);
                var row = _indexLabel.Top + _indexLabel.Height + 10;
                At(keepLabel, 10, row + 4, 90);
                At(_maxTorrents, 104, row, 100);
                At(torrentsLabel, 212, row + 4, 150);
                // One line where it fits (a laptop), two on a tablet.
                var wrap = width < 940;
                if (wrap) row += 34;
                var x = wrap ? 10 : 366;
                At(ageLabel, x, row + 4, 178);
                At(_maxAgeDays, x + 182, row, 70);
                At(daysLabel, x + 258, row + 4, 112);
                At(pruneNow, x + 374, row - 2, 90, 28);
                At(shrink, x + 470, row - 2, 100, 28);
                statsPanel.Height = row + 36;
            }
            else
            {
                var inner = width - 20 - Responsive.ScrollBarWidth;
                At(explanation, 10, 6, inner, 74);
                var y = 84;
                foreach (var label in stats)
                {
                    // The two long counters wrap; the rest are one line.
                    var height = label == _lookupsLabel || label == _samplingLabel ? 36 : 20;
                    At(label, 10, y, inner, height);
                    y += height + 4;
                }
                At(_mesh, 10, y, inner, 300);
                y += 308;
                At(_indexLabel, 10, y, inner, 56);
                y += 62;
                At(keepLabel, 10, y + 4, 100);
                At(_maxTorrents, 116, y, 120);
                y += 34;
                At(torrentsLabel, 10, y, inner, 20);
                y += 28;
                At(ageLabel, 10, y + 4, 180);
                At(_maxAgeDays, 194, y, 70);
                y += 34;
                At(daysLabel, 10, y, inner, 20);
                y += 26;
                At(pruneNow, 10, y, (inner - 8) / 2, 36);
                At(shrink, 18 + (inner - 8) / 2, y, (inner - 8) / 2, 36);
                // The figures scroll within their part of the screen; the log keeps the rest.
                statsPanel.Height = Math.Min(y + 44, Math.Max(200, Height * 3 / 5));
            }
        };
        this.OnWidthChange(() => _arrange(Width));

        // Replays what was logged before this tab existed (e.g. startup problems), then follows live.
        _client.SubscribeToActivity(OnActivity);

        _refreshTimer = new Timer { Interval = 1000 };
        _refreshTimer.Tick += (_, _) => RefreshStats();
        _refreshTimer.Start();
    }

    /// <summary>The lookup counters, with the success rate and, once it means something, the hourly pace.</summary>
    internal static string DescribeLookups(long tried, long found, int waiting, TimeSpan running)
    {
        var rate = tried > 0 ? $" ({found * 100.0 / tried:0}%)" : "";
        var pace = running >= TimeSpan.FromMinutes(5) ? $" - about {found / running.TotalHours:N0} an hour" : "";
        return $"Metadata lookups: {tried:N0} tried, {found:N0} resolved{rate}, {waiting:N0} waiting{pace}";
    }

    /// <summary>The line above the index controls: how big the index is, its limits, and the last prune.</summary>
    internal static string DescribeIndex(int torrents, long fileBytes, int maxTorrents, int maxAgeDays, PruneSummary? last)
    {
        var size = maxTorrents <= 0 ? "no size limit" : $"{Math.Max(maxTorrents, AppSettings.MinIndexMaxTorrents):N0} torrents at most";
        var age = maxAgeDays <= 0 ? "no age limit" : $"{maxAgeDays:N0} day(s) since last seen at most";
        var pruned = last is null ? "nothing pruned yet this session" : $"last prune {last.TimeLocal:HH:mm} removed {last.Removed:N0}";
        return $"Search index: {torrents:N0} torrents, {TorrentText.FormatSize(fileBytes)} on disk. Limits: {size}, {age}; {pruned}.";
    }

    private async Task<int> SaveLimitsAsync()
    {
        // A limit of a few torrents is almost surely a typo; show what will really be used.
        var max = (int)_maxTorrents.Value;
        if (max > 0 && max < AppSettings.MinIndexMaxTorrents)
        {
            max = AppSettings.MinIndexMaxTorrents;
            _maxTorrents.Value = max;
        }

        lock (_client.Settings.SyncRoot)
        {
            _client.Settings.IndexMaxTorrents = max;
            _client.Settings.IndexMaxAgeDays = (int)_maxAgeDays.Value;
        }
        await _client.SaveSettingsAsync();
        return max;
    }

    // Test hooks: the controls, the line above them, and the two actions as awaitable tasks.
    internal NumericUpDown MaxTorrentsBox => _maxTorrents;
    internal NumericUpDown MaxAgeBox => _maxAgeDays;
    internal string IndexText => _indexLabel.Text;

    internal async Task PruneNowAsync()
    {
        if (_busy) return;
        _busy = true;
        try
        {
            await SaveLimitsAsync();
            _notice.Show("Pruning...");
            var summary = await _client.PruneIndexAsync();
            _notice.Show(summary.Removed == 0
                ? "Nothing to remove: the index is within its limits."
                : $"Removed {summary.Removed:N0} torrents, {summary.Remaining:N0} left. The file only gets smaller after \"Shrink file\".");
        }
        catch (Exception ex)
        {
            await Ask.MessageAsync(this, $"Couldn't prune the index:\n{ex.Message}", "P2PShare");
        }
        finally
        {
            _busy = false;
        }
    }

    internal async Task ShrinkFileAsync()
    {
        if (_busy) return;
        _busy = true;
        try
        {
            _notice.Show("Shrinking the database file; searching waits until it is done...");
            var (before, after) = await _client.CompactIndexAsync();
            _notice.Show($"Database file: {TorrentText.FormatSize(before)} before, {TorrentText.FormatSize(after)} now.");
        }
        catch (Exception ex)
        {
            await Ask.MessageAsync(
                this, $"Couldn't shrink the file:\n{ex.Message}\n\nIt needs free disk space about the size of the database.", "P2PShare");
        }
        finally
        {
            _busy = false;
        }
    }

    // Entries arrive on background threads, and some (the replayed history) before this control's
    // window exists, so they are only queued here. The refresh timer, which runs on the UI thread,
    // moves them into the text box. That keeps control access single-threaded without depending on
    // being able to post to a window that may not be created yet.
    private void OnActivity(ActivityEntry entry)
    {
        _pendingLog.Enqueue($"[{entry.TimeLocal:HH:mm:ss}] {entry.Message}");
        while (_pendingLog.Count > MaxPendingLogLines && _pendingLog.TryDequeue(out _)) { }
    }

    /// <summary>Moves queued activity into the log box. Called by the refresh timer on the UI thread.</summary>
    internal void FlushLog()
    {
        while (_pendingLog.TryDequeue(out var line)) AppendLogLine(line);
    }

    private void AppendLogLine(string line)
    {
        _logLines.Enqueue(line);
        if (_logLines.Count > MaxLogLines)
        {
            while (_logLines.Count > MaxLogLines * 3 / 4) _logLines.Dequeue();
            _log.Text = string.Join(Environment.NewLine, _logLines) + Environment.NewLine;
        }
        else
        {
            _log.AppendText(line + Environment.NewLine);
        }
    }

    internal MeshView Mesh => _mesh;
    internal bool AskedForMesh => _pendingMesh is not null;

    /// <summary>
    /// Shows the answer to the last question and asks the next one. Like the search tab, the timer picks the
    /// answer up, so nothing waits on the network here; nothing is asked while another tab is in front.
    /// </summary>
    internal void RefreshMesh()
    {
        if (_pendingMesh is { IsCompleted: true } done)
        {
            _pendingMesh = null;
            if (done.IsCompletedSuccessfully) _mesh.Show(done.Result);
            else _mesh.ShowProblem(done.Exception?.InnerException?.Message ?? "The mesh could not be read.");
        }
        if (_pendingMesh is null && _mesh.Visible) _pendingMesh = _client.GetMeshAsync();
    }

    internal void RefreshStats()
    {
        FlushLog();
        RefreshMesh();
        var status = _client.Status;
        var crawler = status.Crawler;
        _crawlerNodesLabel.Text = _client.Problem is { } problem
            ? $"Not connected to the service: {problem} (showing the last figures received)"
            : crawler.IsRunning
                ? $"Crawler DHT nodes known: {crawler.NodeCount}"
                : "Crawler: not running (see the activity log below)";
        _queriesLabel.Text = $"DHT queries observed: {crawler.QueriesObserved}";
        _uniqueHashesLabel.Text = $"Unique info-hashes observed: {crawler.UniqueInfoHashesObserved}";
        _lookupsLabel.Text = DescribeLookups(
            status.LookupsAttempted, status.LookupsResolved, status.LookupsQueued, DateTime.UtcNow - _openedUtc);
        _samplingLabel.Text =
            $"Sampling nodes for info-hashes: {crawler.SampleQueriesSent} asked, " +
            $"{crawler.SampleReplies} answered, {crawler.SampledInfoHashes} received";
        _engineDhtLabel.Text = $"Download engine DHT: {status.DhtState}, {status.DhtNodeCount} node(s)";

        int max, days;
        lock (_client.Settings.SyncRoot) (max, days) = (_client.Settings.IndexMaxTorrents, _client.Settings.IndexMaxAgeDays);
        var index = _notice.Or(DescribeIndex(status.IndexedTorrents, status.IndexFileBytes, max, days, status.LastPrune));
        if (_indexLabel.Text != index) _indexLabel.Text = index;
    }
}
