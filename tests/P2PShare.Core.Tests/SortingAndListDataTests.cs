using Microsoft.Data.Sqlite;
using P2PShare.Core.Engine;
using P2PShare.Core.Net;
using P2PShare.Core.Search;
using P2PShare.Core.Settings;

namespace P2PShare.Core.Tests;

/// <summary>What the result list needs from the index: sorting, totals, file lists, remembered view.</summary>
public class SortingAndListDataTests
{
    private static string Hash(int n) => n.ToString("x40");

    private static void Add(SearchIndex index, int n, string name, long size = 100, params (string Path, long Length)[] files) =>
        index.UpsertResolved(new FetchedMetadata(Hash(n), name, size, files.Length > 0 ? files : new[] { ("a.mkv", size) }));

    private static string[] Names(IReadOnlyList<SearchResult> results) => results.Select(r => r.Name).ToArray();

    [Fact]
    public void Sorting_covers_the_whole_index_not_just_the_newest_rows()
    {
        using var dir = new TempDir();
        using var index = new SearchIndex(dir.File("search.db"));
        Add(index, 1, "ocean huge", 9_000);   // the oldest entry
        Add(index, 2, "ocean small", 10);
        Add(index, 3, "ocean big", 5_000);
        Add(index, 4, "ocean tiny", 1);

        Assert.Equal(new[] { "ocean huge", "ocean big" }, Names(index.Search("", limit: 2, sort: SearchSort.Size)));
        Assert.Equal(new[] { "ocean tiny", "ocean small" }, Names(index.Search("", limit: 2, sort: SearchSort.Size, descending: false)));
        // The same with a query, which goes through the full-text path.
        Assert.Equal(new[] { "ocean huge", "ocean big" }, Names(index.Search("ocean", limit: 2, sort: SearchSort.Size)));
    }

    [Fact]
    public void Names_sort_without_regard_to_case()
    {
        using var dir = new TempDir();
        using var index = new SearchIndex(dir.File("search.db"));
        Add(index, 1, "cherry");
        Add(index, 2, "Banana");
        Add(index, 3, "apple");

        Assert.Equal(new[] { "apple", "Banana", "cherry" }, Names(index.Search("", sort: SearchSort.Name, descending: false)));
    }

    [Fact]
    public void Unchecked_seeder_counts_stay_at_the_bottom_either_way_round()
    {
        using var dir = new TempDir();
        using var index = new SearchIndex(dir.File("search.db"));
        Add(index, 1, "few");
        Add(index, 2, "unchecked");
        Add(index, 3, "many");
        index.RecordScrape(new Dictionary<string, ScrapeCounts> { [Hash(1)] = new(1, 0, 0), [Hash(3)] = new(50, 0, 0) });

        Assert.Equal(new[] { "many", "few", "unchecked" }, Names(index.Search("", sort: SearchSort.Seeders)));
        Assert.Equal(new[] { "few", "many", "unchecked" }, Names(index.Search("", sort: SearchSort.Seeders, descending: false)));
    }

    [Fact]
    public void Every_sort_order_is_valid_sql()
    {
        using var dir = new TempDir();
        using var index = new SearchIndex(dir.File("search.db"));
        Add(index, 1, "ocean");

        foreach (var sort in Enum.GetValues<SearchSort>())
        {
            Assert.Single(index.Search("", sort: sort));
            Assert.Single(index.Search("ocean", sort: sort, descending: false, excludeAdult: true));
        }
    }

    [Fact]
    public void The_total_counts_new_torrents_only_and_survives_a_reopen()
    {
        using var dir = new TempDir();
        var path = dir.File("search.db");
        using (var index = new SearchIndex(path))
        {
            Assert.Equal(0, index.TotalIndexed());
            Add(index, 1, "one");
            Add(index, 2, "two");
            Add(index, 1, "one again");
            Assert.Equal(2, index.TotalIndexed());
        }

        using var reopened = new SearchIndex(path);
        Assert.Equal(2, reopened.TotalIndexed());
    }

    [Fact]
    public void The_default_list_is_read_through_an_index()
    {
        using var dir = new TempDir();
        var path = dir.File("search.db");
        using (var index = new SearchIndex(path)) Add(index, 1, "one");

        using var raw = new SqliteConnection($"Data Source={path};Pooling=False");
        raw.Open();
        using var cmd = raw.CreateCommand();
        cmd.CommandText = "EXPLAIN QUERY PLAN SELECT * FROM torrents t ORDER BY t.last_seen_utc DESC LIMIT 300";
        using var reader = cmd.ExecuteReader();
        var plan = new List<string>();
        while (reader.Read()) plan.Add(reader.GetString(3));

        Assert.Contains(plan, line => line.Contains("torrents_last_seen", StringComparison.Ordinal));
        Assert.DoesNotContain(plan, line => line.Contains("TEMP B-TREE", StringComparison.Ordinal));
    }

    [Fact]
    public void File_lists_come_back_with_hostile_characters_removed()
    {
        using var dir = new TempDir();
        using var index = new SearchIndex(dir.File("search.db"));
        Add(index, 1, "pack", 30, ("docs/read‮me.txt", 10), ("movie\n.mkv", 20));

        var files = index.GetFiles(Hash(1).ToUpperInvariant());

        Assert.Equal(new[] { "docs/readme.txt", "movie .mkv" }, files.Select(f => f.Path));
        Assert.Equal(new long[] { 10, 20 }, files.Select(f => f.Length));
        Assert.Empty(index.GetFiles(Hash(99)));
    }

    [Fact]
    public void The_view_is_remembered_and_older_settings_files_get_defaults()
    {
        using var dir = new TempDir();
        File.WriteAllText(dir.File("settings.json"), """{ "ListenPort": 5000, "Ui": null }""");

        var settings = AppSettings.Load(dir.Path);
        Assert.True(settings.Ui.HideAdult);
        Assert.Equal(1000, settings.Ui.WindowWidth);

        settings.Ui.HideAdult = false;
        settings.Ui.SearchCategory = "Music";
        settings.Ui.SearchSort = "Size";
        settings.Ui.SelectedTab = 3;
        settings.Save();

        var again = AppSettings.Load(dir.Path);
        Assert.False(again.Ui.HideAdult);
        Assert.Equal("Music", again.Ui.SearchCategory);
        Assert.Equal("Size", again.Ui.SearchSort);
        Assert.Equal(3, again.Ui.SelectedTab);
        Assert.Equal(5000, again.ListenPort);
    }
}
