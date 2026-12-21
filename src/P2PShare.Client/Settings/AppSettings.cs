using System.Text.Json;
using System.Text.Json.Serialization;
using P2PShare.Core.Net;

namespace P2PShare.Core.Settings;

/// <summary>A download the user added, remembered so it can be resumed after a restart.</summary>
public sealed class SavedDownload
{
    public string InfoHashHex { get; set; } = "";

    /// <summary>A magnet URI, or the path of a .torrent file the app keeps its own copy of.</summary>
    public string Source { get; set; } = "";
}

/// <summary>How the window and search view were left, restored at the next start.</summary>
public sealed class UiState
{
    public int WindowWidth { get; set; } = 1000;
    public int WindowHeight { get; set; } = 680;
    public bool Maximized { get; set; }
    public int SelectedTab { get; set; }

    /// <summary>A category name, or empty for all of them.</summary>
    public string SearchCategory { get; set; } = "";

    /// <summary>Public DHT traffic includes plenty of adult material; left out unless asked for.</summary>
    public bool HideAdult { get; set; } = true;

    /// <summary>Only what looks openly licensed or public domain.</summary>
    public bool OpenOnly { get; set; }

    public string SearchSort { get; set; } = "Default";
    public bool SearchSortDescending { get; set; } = true;

    /// <summary>"System" (follow the operating system or the browser), "Light" or "Dark".</summary>
    public string ColorScheme { get; set; } = "System";
}

public sealed class AppSettings
{
    /// <summary>Set this environment variable to keep all app data somewhere other than <c>~/.p2pshare</c>.</summary>
    public const string HomeEnvironmentVariable = "P2PSHARE_HOME";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public string AppDataDirectory { get; set; } = DefaultAppDataDirectory();
    public string DownloadsDirectory { get; set; } = DefaultDownloadsDirectory();
    public int ListenPort { get; set; } = 51413;
    public int DhtPort { get; set; } = 51414;
    public int CrawlerPort { get; set; } = 6969;
    public int MaxDownloadKBps { get; set; } = 0;
    public int MaxUploadKBps { get; set; } = 0;
    public string Theme { get; set; } = "Y2K Green";
    public List<string> SharedPaths { get; set; } = new();
    public List<SavedDownload> Downloads { get; set; } = new();

    /// <summary>
    /// Announce URLs added to downloads and to torrents this app creates. Starts as the built-in
    /// list; the user can edit it, and an empty list means "DHT only".
    /// </summary>
    public List<string> Trackers { get; set; } = TrackerList.Defaults.ToList();

    /// <summary>Also let the background search lookups ask a few of the trackers for peers.</summary>
    public bool UseTrackersForLookups { get; set; } = true;

    /// <summary>Periodically ask the trackers how many seeders each indexed torrent has.</summary>
    public bool ScrapeSeederCounts { get; set; } = true;

    public UiState Ui { get; set; } = new();

    // Search-index lookups: how hard the app works to resolve the info-hashes the crawler finds.
    // Not on the Settings tab; edit settings.json. They apply at the next start, and out-of-range
    // values are clamped (see P2PShareService), so a bad hand edit can't wedge the app.

    /// <summary>Metadata lookups running at once.</summary>
    public int LookupWorkers { get; set; } = DefaultLookupWorkers;

    /// <summary>How long one lookup may take before it is given up on.</summary>
    public int LookupTimeoutSeconds { get; set; } = DefaultLookupTimeoutSeconds;

    /// <summary>
    /// Connections the engine may be opening at once, and open in total. They are the engine's
    /// limits, so downloads share them with the lookups; the lookups are what needs them raised.
    /// </summary>
    public int MaxHalfOpenConnections { get; set; } = DefaultMaxHalfOpenConnections;
    public int MaxConnections { get; set; } = DefaultMaxConnections;

    // How big the search index may get. It is only a local cache of what the crawler saw on the
    // public network, so old rows are expendable; downloads and shares are never removed from it.
    // Edited on the Network tab; out-of-range values from a hand edit are cleaned up when used.

    /// <summary>Most torrents kept; 0 means no limit. Values below <see cref="MinIndexMaxTorrents"/> count as that.</summary>
    public int IndexMaxTorrents { get; set; } = DefaultIndexMaxTorrents;

    /// <summary>Torrents not seen for this many days are removed; 0 means never.</summary>
    public int IndexMaxAgeDays { get; set; }

    // About 4 KB a row on disk (measured: 66,000 rows, 280 MB), so this is roughly 2 GB.
    public const int DefaultIndexMaxTorrents = 500_000;

    /// <summary>A typo such as "5" must not empty the index, so a limit is never lower than this.</summary>
    public const int MinIndexMaxTorrents = 1000;

    public const int MaxIndexMaxAgeDays = 36_500;

    // Measured on a home connection (README, "How fast the index grows"): successful lookups
    // mostly finish within a few seconds, so a short timeout frees workers for more tries, and the
    // half-open limit is what caps how many tries can be under way. This is about 2.3 times the
    // old 32 / 25 s / 64 with a modest number of connections and no spin in a 30-minute run;
    // 64 / 12 s / 128 is faster still (about 3 times) but spun once in two 30-minute runs.
    public const int DefaultLookupWorkers = 48;
    public const int DefaultLookupTimeoutSeconds = 12;
    public const int DefaultMaxHalfOpenConnections = 96;
    public const int DefaultMaxConnections = 400;

    /// <summary>
    /// More workers than this is not accepted: with 128 lookups at once MonoTorrent's single DHT
    /// thread twice went to 100% of a core after about six minutes (memory climbing, shutdown never
    /// finishing), and it did so once with 64 as well. Fewer is safer; see the README.
    /// </summary>
    public const int MaxLookupWorkers = 64;

    /// <summary>
    /// Held while the lists above are mutated or serialized, so a background thread adding a
    /// download can't corrupt a save that the UI thread triggers at the same moment.
    /// </summary>
    [JsonIgnore]
    public object SyncRoot { get; } = new();

    [JsonIgnore]
    public string SettingsFilePath => Path.Combine(AppDataDirectory, "settings.json");

    public static string DefaultAppDataDirectory()
    {
        var overridePath = Environment.GetEnvironmentVariable(HomeEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(overridePath)) return overridePath;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".p2pshare");
    }

    public static string DefaultDownloadsDirectory() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "P2PShare Downloads");

    public static AppSettings Load() => Load(DefaultAppDataDirectory());

    public static AppSettings Load(string appDataDirectory)
    {
        var path = Path.Combine(appDataDirectory, "settings.json");
        if (File.Exists(path))
        {
            try
            {
                var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path));
                if (loaded is not null)
                {
                    // The file may have been copied from elsewhere; wherever we found it is home.
                    loaded.AppDataDirectory = appDataDirectory;
                    loaded.SharedPaths ??= new();
                    loaded.Downloads ??= new();
                    loaded.Ui ??= new();
                    // A settings.json from an older version has no list at all (the built-in one
                    // applies), whereas an empty list is a deliberate "no trackers". Hand edits are
                    // cleaned up the same way the Settings tab cleans them.
                    loaded.Trackers = loaded.Trackers is null
                        ? TrackerList.Defaults.ToList()
                        : TrackerList.Parse(string.Join("\n", loaded.Trackers)).Valid.ToList();
                    return loaded;
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                // Don't silently throw away a hand-edited or half-written file: keep a copy so the
                // user can recover it, then fall through to defaults.
                TryBackUpCorruptFile(path);
            }
        }
        return new AppSettings { AppDataDirectory = appDataDirectory };
    }

    public void Save()
    {
        lock (SyncRoot)
        {
            Directory.CreateDirectory(AppDataDirectory);
            var json = JsonSerializer.Serialize(this, JsonOptions);

            // Write to a temp file and swap it in, so a crash mid-write can't leave a truncated
            // settings.json (which Load would then discard).
            var tempPath = SettingsFilePath + ".tmp";
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, SettingsFilePath, overwrite: true);
        }
    }

    private static void TryBackUpCorruptFile(string path)
    {
        try { File.Copy(path, path + ".corrupt", overwrite: true); }
        catch { /* best effort */ }
    }
}
