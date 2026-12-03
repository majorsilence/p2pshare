using Majorsilence.Forms;
using Majorsilence.Forms.Drawing;
using P2PShare.Core;
using P2PShare.Core.Api;
using P2PShare.Core.Settings;
using Timer = Majorsilence.Forms.Timer;

namespace P2PShare.Desktop.Tabs;

public sealed class NetworkTab : UserControl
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
    private readonly Queue<string> _logLines = new();
    private readonly Timer _refreshTimer;
    private readonly DateTime _openedUtc = DateTime.UtcNow; // the tab is built at start-up

    public NetworkTab(P2PShareService service) : this(new LocalClient(service)) { }

    public NetworkTab(IShareClient client)
    {
        _client = client;
        BackColor = Theme.PanelBackground;

        var statsPanel = new Panel { Dock = DockStyle.Top, Height = 258 };

        var explanation = new Label
        {
            Left = 10,
            Top = 8,
            Width = 960,
            Height = 36,
            Text = "This app has no central server. The crawler below is its own small DHT node, watching the " +
                   "public mainline BitTorrent network and learning what torrents are circulating right now.",
        };

        _crawlerNodesLabel = MakeStatLabel("Crawler DHT nodes known: 0", 10, 48);
        _queriesLabel = MakeStatLabel("DHT queries observed: 0", 10, 72);
        _uniqueHashesLabel = MakeStatLabel("Unique info-hashes observed: 0", 10, 96);
        _lookupsLabel = MakeStatLabel("Metadata lookups: 0 tried, 0 resolved, 0 waiting", 10, 120);
        _samplingLabel = MakeStatLabel("Sampling nodes for info-hashes: 0 asked, 0 answered, 0 received", 10, 144);
        _engineDhtLabel = MakeStatLabel("Download engine DHT: starting...", 10, 168);

        _indexLabel = new Label { Left = 10, Top = 196, Width = 960, Text = "Search index: ..." };

        // The limits are saved when "Prune now" is pressed; the periodic pruning uses what was saved.
        var keepLabel = new Label { Left = 10, Top = 226, Width = 90, Text = "Keep at most" };
        _maxTorrents = new NumericUpDown
        {
            Left = 104, Top = 222, Width = 100, Maximum = 100_000_000,
            Value = Math.Clamp(client.Settings.IndexMaxTorrents, 0, 100_000_000),
        };
        var torrentsLabel = new Label { Left = 212, Top = 226, Width = 330, Text = "torrents (0 = no limit), and drop ones not seen for" };
        _maxAgeDays = new NumericUpDown
        {
            Left = 548, Top = 222, Width = 70, Maximum = AppSettings.MaxIndexMaxAgeDays,
            Value = Math.Clamp(client.Settings.IndexMaxAgeDays, 0, AppSettings.MaxIndexMaxAgeDays),
        };
        var daysLabel = new Label { Left = 624, Top = 226, Width = 110, Text = "days (0 = never)" };
        var pruneNow = new Button { Left = 740, Top = 220, Width = 90, Height = 26, Text = "Prune now" };
        pruneNow.Click += async (_, _) => await PruneNowAsync();
        var shrink = new Button { Left = 836, Top = 220, Width = 100, Height = 26, Text = "Shrink file" };
        shrink.Click += async (_, _) => await ShrinkFileAsync();

        statsPanel.Controls.Add(explanation);
        statsPanel.Controls.Add(_indexLabel);
        statsPanel.Controls.Add(keepLabel);
        statsPanel.Controls.Add(_maxTorrents);
        statsPanel.Controls.Add(torrentsLabel);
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
            BackColor = Theme.ConsoleBackground,
            ForeColor = Theme.ConsoleText,
            Font = new Font("Consolas", 9f, bold: false, italic: false),
        };

        Controls.Add(_log);
        Controls.Add(logLabel);
        Controls.Add(statsPanel);

        // Replays what was logged before this tab existed (e.g. startup problems), then follows live.
        _client.SubscribeToActivity(OnActivity);

        _refreshTimer = new Timer { Interval = 1000 };
        _refreshTimer.Tick += (_, _) => RefreshStats();
        _refreshTimer.Start();
    }

    private static Label MakeStatLabel(string text, int left, int top) =>
        new() { Left = left, Top = top, Width = 780, Text = text };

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
        return $"Search index: {torrents:N0} torrents, {P2PShareService.FormatSize(fileBytes)} on disk. Limits: {size}, {age}; {pruned}.";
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
            MessageBox.Show($"Couldn't prune the index:\n{ex.Message}", "P2PShare");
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
            _notice.Show($"Database file: {P2PShareService.FormatSize(before)} before, {P2PShareService.FormatSize(after)} now.");
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Couldn't shrink the file:\n{ex.Message}\n\nIt needs free disk space about the size of the database.", "P2PShare");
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

    internal void RefreshStats()
    {
        FlushLog();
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
