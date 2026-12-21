using System.Drawing;
using Majorsilence.Forms;
using P2PShare.Core;
using P2PShare.Core.Api;
using P2PShare.Core.Search;
using P2PShare.Desktop.Dialogs;
using Timer = Majorsilence.Forms.Timer;

namespace P2PShare.Desktop.Tabs;

public sealed partial class SearchTab : UserControl
{
    private const int ResultLimit = 300;
    private const string AllCategories = "All categories";
    private static readonly TimeSpan TypingPause = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan AutoRefreshInterval = TimeSpan.FromSeconds(4);

    private static readonly (string Title, int Width, SearchSort Sort)[] ColumnSpecs =
    {
        ("Name", 380, SearchSort.Name),
        ("Category", 80, SearchSort.Category),
        ("Size", 85, SearchSort.Size),
        ("Seeds", 60, SearchSort.Seeders),
        ("Leechers", 70, SearchSort.Leechers),
        ("Files", 50, SearchSort.Files),
        ("Seen", 50, SearchSort.Seen),
        ("First seen", 130, SearchSort.FirstSeen),
    };

    private sealed record Request(string Query, ContentCategory? Category, bool HideAdult, bool OpenOnly, SearchSort Sort, bool Descending);

    private sealed record Outcome(Request Request, IReadOnlyList<SearchResult> Results, string? Error);

    private readonly IShareClient _client;
    private readonly ComboBox _category;
    private readonly CheckBox _hideAdult;
    private readonly CheckBox _openOnly;
    private readonly Label _statusLabel;
    private readonly Timer _timer;
    private readonly Notice _notice = new();
    private readonly Panel _topPanel;
    private readonly ToolItem[] _tools;

    // Searches run off the UI thread, so a large index never freezes the window. The UI timer picks
    // up the finished one; only one runs at a time.
    private Task<Outcome>? _pending;
    private Request? _shown;
    private string _shownRows = "";
    private int _shownCount;
    private string? _error;
    private DateTime? _typingDue;
    private DateTime _nextRefresh;
    private SearchSort _sort = SearchSort.Default;
    private bool _descending = true;

    internal TextBox QueryBox { get; }
    internal ListView Results { get; }
    internal string StatusText => _statusLabel.Text;

    public SearchTab(IShareClient client)
    {
        _client = client;
        var ui = client.Ui;

        _topPanel = new Panel { Dock = DockStyle.Top, Height = 80 };

        QueryBox = new TextBox
        {
            PlaceholderText = "Search the swarm (e.g. a title, a band name, a distro)...",
        };
        QueryBox.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter) SearchNow();
            else if (e.KeyCode == Keys.Escape) { QueryBox.Text = ""; SearchNow(); }
            else if (e.KeyCode == Keys.F5) SearchNow();
        };

        var clearButton = new Button { Text = "Clear" };
        clearButton.Click += (_, _) => { QueryBox.Text = ""; SearchNow(); };

        _category = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        _category.Items.Add(AllCategories);
        foreach (var name in Enum.GetNames<ContentCategory>()) _category.Items.Add(name);
        _category.SelectedIndex = Enum.TryParse<ContentCategory>(ui.SearchCategory, out var saved) && Enum.IsDefined(saved)
            ? 1 + Array.IndexOf(Enum.GetNames<ContentCategory>(), saved.ToString())
            : 0;

        _hideAdult = new CheckBox { Height = 24, Text = "Hide adult", Checked = ui.HideAdult };
        _openOnly = new CheckBox { Height = 24, Text = "Open licensed only", Checked = ui.OpenOnly };

        var download = new Button { Text = "Download" };
        download.StyleClasses.Add("primary");
        download.Click += (_, _) => DownloadSelected();
        var showFiles = new Button { Text = "Show files..." };
        showFiles.Click += (_, _) => ShowFiles();
        var copyMagnet = new Button { Text = "Copy magnet link" };
        copyMagnet.Click += (_, _) => CopySelected(r => r.Magnet, "Magnet link");
        var refresh = new Button { Text = "Refresh" };
        refresh.Click += (_, _) => SearchNow();

        _tools = new[]
        {
            new ToolItem(QueryBox, 420) { Span = 5 },
            new ToolItem(clearButton, 70) { Span = 1 },
            new ToolItem(_category, 150) { Span = 3 },
            new ToolItem(_hideAdult, 110) { Span = 3 },
            new ToolItem(_openOnly, 160) { Span = 6 },
            new ToolItem(download, 110) { NewRow = true },
            new ToolItem(showFiles, 110),
            new ToolItem(copyMagnet, 140),
            new ToolItem(refresh, 90) { HideWhenCompact = true }, // it refreshes by itself
        };
        foreach (var item in _tools) _topPanel.Controls.Add(item.Control);

        _statusLabel = new Label
        {
            Dock = DockStyle.Bottom,
            Height = 24,
            TextAlign = ContentAlignment.MiddleLeft,
            Text = "Loading the index...",
        };
        _statusLabel.StyleClasses.Add("status");

        Results = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            GridLines = true,
            MultiSelect = false,
        };
        foreach (var (title, width, _) in ColumnSpecs) Results.Columns.Add(title, width);

        if (Enum.TryParse<SearchSort>(ui.SearchSort, out var sort) && Enum.IsDefined(sort))
        {
            _sort = sort;
            _descending = ui.SearchSortDescending;
        }
        UpdateHeaders();

        var context = new ContextMenuStrip();
        context.Items.Add(new ToolStripMenuItem("Download", null, (_, _) => DownloadSelected()));
        context.Items.Add(new ToolStripMenuItem("Show files...", null, (_, _) => ShowFiles()));
        context.Items.Add(new ToolStripMenuItem("Copy magnet link", null, (_, _) => CopySelected(r => r.Magnet, "Magnet link")));
        context.Items.Add(new ToolStripMenuItem("Copy name", null, (_, _) => CopySelected(r => r.Name, "Name")));
        context.Items.Add(new ToolStripMenuItem("Copy info-hash", null, (_, _) => CopySelected(r => r.InfoHashHex, "Info-hash")));
        Results.ContextMenuStrip = context;
        Results.ItemDoubleClicked += (_, _) => DownloadSelected();
        Results.ColumnClick += (_, e) => SortByColumn(e.Column);
        Results.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter) DownloadSelected();
            else if (e.KeyCode == Keys.F5) SearchNow();
        };

        Controls.Add(Results);
        Controls.Add(_statusLabel);
        Controls.Add(_topPanel);
        this.OnWidthChange(Arrange);

        // Hooked up only now, so that building the controls above doesn't run a half-made search.
        QueryBox.TextChanged += (_, _) => _typingDue = DateTime.UtcNow + TypingPause;
        _category.SelectedIndexChanged += (_, _) => FiltersChanged();
        _hideAdult.CheckedChanged += (_, _) => FiltersChanged();
        _openOnly.CheckedChanged += (_, _) => FiltersChanged();

        _timer = new Timer { Interval = 100 };
        _timer.Tick += (_, _) => Tick();
        _timer.Start();

        StartSearch();
    }

    private void Arrange()
    {
        var size = Responsive.SizeFor(Width);
        _topPanel.Height = Toolbar.Arrange(_tools, Width, size == LayoutSize.Compact, top: 10);
        _statusLabel.Height = size == LayoutSize.Compact ? 36 : 24; // room to wrap

        // Name takes what is left: a phone gets it, the size and the seeders.
        ListColumns.Fit(Results, Width, size switch
        {
            LayoutSize.Compact => new[] { 0, 0, 72, 52, 0, 0, 0, 0 },
            LayoutSize.Medium => new[] { 0, 80, 85, 60, 70, 0, 0, 0 },
            _ => new[] { 0, 80, 85, 60, 70, 50, 50, 130 },
        });
    }

    /// <summary>Moves the keyboard to the search box, selecting what is there so typing replaces it.</summary>
    public void FocusQuery()
    {
        QueryBox.Focus();
        QueryBox.SelectAll();
    }

    private ContentCategory? SelectedCategory =>
        Enum.TryParse<ContentCategory>(_category.SelectedItem?.ToString(), out var chosen) ? chosen : null;

    private Request CurrentRequest() =>
        new(QueryBox.Text.Trim(), SelectedCategory, _hideAdult.Checked, _openOnly.Checked, _sort, _descending);

    private bool ScrolledDown => Results.TopItem is { Index: > 0 };

    private void StartSearch()
    {
        if (_pending is not null) return; // Tick starts the next one if this one turns out stale

        var request = CurrentRequest();
        var client = _client;
        _nextRefresh = DateTime.UtcNow + AutoRefreshInterval;
        _pending = Task.Run(async () =>
        {
            try
            {
                var found = await client.SearchAsync(request.Query, ResultLimit, request.Category,
                    request.HideAdult, request.Sort, request.Descending, request.OpenOnly).ConfigureAwait(false);
                return new Outcome(request, found, null);
            }
            catch (Exception ex)
            {
                return new Outcome(request, Array.Empty<SearchResult>(), ex.Message);
            }
        });
    }

    private void SearchNow()
    {
        _typingDue = null;
        StartSearch();
    }

    private void FiltersChanged()
    {
        RememberView();
        SearchNow();
    }

    /// <summary>Everything the tab does over time. Runs on the UI thread.</summary>
    internal void Tick()
    {
        var now = DateTime.UtcNow;

        if (_pending is { IsCompleted: true })
        {
#pragma warning disable MFB002 // it has completed, so reading the result waits for nothing
            var outcome = _pending.Result;
#pragma warning restore MFB002
            _pending = null;
            // Something changed while it ran (a filter, the sort): ask again rather than show it.
            if (outcome.Request != CurrentRequest() && _typingDue is null) StartSearch();
            else Apply(outcome);
        }

        if (_typingDue is { } due)
        {
            if (now >= due) SearchNow();
        }
        else if (now >= _nextRefresh && Visible && !ScrolledDown)
        {
            // New torrents are indexed on background threads; this brings them into view. It holds
            // off while the user is scrolled down, so the rows don't slide away underneath them.
            StartSearch();
        }

        UpdateStatus();
    }

    private void Apply(Outcome outcome)
    {
        _error = outcome.Error;
        if (outcome.Error is not null) return;

        bool newRequest = outcome.Request != _shown;
        var rows = string.Join(';', outcome.Results.Select(r =>
            $"{r.InfoHashHex},{r.Seeders},{r.Leechers},{r.SeenCount},{r.Category}"));

        // Rebuilding an unchanged list would only make it flicker.
        if (newRequest || rows != _shownRows)
        {
            Results.Repopulate(outcome.Results, r => r.InfoHashHex, MakeRow);
            if (newRequest && Results.Items.Count > 0) Results.TopItem = Results.Items[0];
        }

        _shown = outcome.Request;
        _shownRows = rows;
        _shownCount = outcome.Results.Count;
    }

    private static ListViewItem MakeRow(SearchResult r)
    {
        var row = new ListViewItem(r.Name);
        row.SubItems.Add(r.Category.ToString());
        row.SubItems.Add(TorrentText.FormatSize(r.TotalSize));
        // "-" = no tracker has answered yet; 0 = trackers know of nobody.
        row.SubItems.Add(r.Seeders?.ToString() ?? "-");
        row.SubItems.Add(r.Leechers?.ToString() ?? "-");
        row.SubItems.Add(r.FileCount.ToString());
        row.SubItems.Add(r.SeenCount.ToString());
        row.SubItems.Add(r.FirstSeenUtc.ToLocalTime().ToString("g"));
        return row;
    }

    private void UpdateStatus()
    {
        var text = _notice.Or(Summary());
        if (_statusLabel.Text != text) _statusLabel.Text = text;
    }

    private string Summary()
    {
        if (_error is not null) return $"Search failed: {_error}";
        if (_shown is null) return "Loading the index...";

        var total = _client.Status.IndexedTorrents;
        if (total == 0) return "Nothing indexed yet - torrents appear here as the DHT crawler finds them.";

        var full = _shownCount >= ResultLimit;
        string text;
        if (_shown.Query.Length > 0)
            text = $"{_shownCount:N0}{(full ? "+" : "")} match(es) for \"{_shown.Query}\" out of {total:N0} indexed.";
        else
            text = full
                ? $"{total:N0} torrents indexed; showing {ResultLimit}."
                : $"{total:N0} torrent(s) indexed; showing {_shownCount:N0}.";

        return ScrolledDown ? text + " Updates pause while you're scrolled down (F5 refreshes)." : text;
    }

    /// <summary>First click sorts a column its natural way, the next reverses it, the third goes back to the default order.</summary>
    internal void SortByColumn(int column)
    {
        if (column < 0 || column >= ColumnSpecs.Length) return;

        var sort = ColumnSpecs[column].Sort;
        var natural = sort is not (SearchSort.Name or SearchSort.Category); // numbers and dates: biggest first

        if (_sort != sort) (_sort, _descending) = (sort, natural);
        else if (_descending == natural) _descending = !natural;
        else (_sort, _descending) = (SearchSort.Default, true);

        UpdateHeaders();
        FiltersChanged();
    }

    private void UpdateHeaders()
    {
        for (int i = 0; i < ColumnSpecs.Length; i++)
        {
            var (title, _, sort) = ColumnSpecs[i];
            Results.Columns[i].Text = sort == _sort ? $"{title} {(_descending ? "▼" : "▲")}" : title;
        }
        Results.Invalidate();
    }

    private void RememberView()
    {
        lock (_client.Settings.SyncRoot)
        {
            var ui = _client.Ui;
            ui.SearchCategory = SelectedCategory?.ToString() ?? "";
            ui.HideAdult = _hideAdult.Checked;
            ui.OpenOnly = _openOnly.Checked;
            ui.SearchSort = _sort.ToString();
            ui.SearchSortDescending = _descending;
        }
    }

    private SearchResult? SelectedResult()
    {
        if (Results.SelectedItem?.Tag is SearchResult result) return result;
        _notice.Show("Select a result first.");
        UpdateStatus();
        return null;
    }

    private async void DownloadSelected()
    {
        if (SelectedResult() is { } result) await DownloadAsync(result);
    }

    internal async Task DownloadAsync(SearchResult result)
    {
        try
        {
            bool already = _client.Transfers
                .Any(s => s.InfoHashHex.Equals(result.InfoHashHex, StringComparison.OrdinalIgnoreCase));
            await _client.AddDownloadAsync(result.Magnet);
            _notice.Show($"{(already ? "Already in Downloads" : "Added to Downloads")}: {result.Name}");
        }
        catch (Exception ex)
        {
            await Ask.MessageAsync(this, $"Couldn't start that download:\n{ex.Message}", "P2PShare");
        }
    }

    private async void ShowFiles()
    {
        if (SelectedResult() is not { } result) return;

        IReadOnlyList<IndexedFile> files;
        try { files = await _client.GetFilesAsync(result.InfoHashHex); }
        catch (Exception ex)
        {
            await Ask.MessageAsync(this, $"Couldn't get the file list:\n{ex.Message}", "P2PShare");
            return;
        }

        using var dialog = new FilesDialog(result, files, Ask.Fitting(this, 680, 420));
        if (await Ask.DialogAsync(this, dialog) == DialogResult.OK) await DownloadAsync(result);
    }

    private async void CopySelected(Func<SearchResult, string> pick, string what)
    {
        if (SelectedResult() is { } result && await Shell.CopyAsync(this, pick(result), what))
        {
            _notice.Show($"{what} copied.");
            UpdateStatus();
        }
    }
}
