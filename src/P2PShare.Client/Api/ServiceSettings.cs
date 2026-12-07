using P2PShare.Core.Net;
using P2PShare.Core.Settings;

namespace P2PShare.Core.Api;

/// <summary>
/// The settings a client may read and change on a service. Deliberately a short list: where the
/// service keeps its data, what it shares and what it downloads are not for a client to rewrite.
/// </summary>
public sealed class ServiceSettings
{
    public string DownloadsDirectory { get; set; } = "";
    public int ListenPort { get; set; }
    public int DhtPort { get; set; }
    public int CrawlerPort { get; set; }
    public int MaxDownloadKBps { get; set; }
    public int MaxUploadKBps { get; set; }
    public List<string> Trackers { get; set; } = new();
    public bool UseTrackersForLookups { get; set; }
    public bool ScrapeSeederCounts { get; set; }
    public int IndexMaxTorrents { get; set; }
    public int IndexMaxAgeDays { get; set; }

    public static ServiceSettings From(AppSettings settings)
    {
        lock (settings.SyncRoot)
        {
            return new ServiceSettings
            {
                DownloadsDirectory = settings.DownloadsDirectory,
                ListenPort = settings.ListenPort,
                DhtPort = settings.DhtPort,
                CrawlerPort = settings.CrawlerPort,
                MaxDownloadKBps = settings.MaxDownloadKBps,
                MaxUploadKBps = settings.MaxUploadKBps,
                Trackers = settings.Trackers.ToList(),
                UseTrackersForLookups = settings.UseTrackersForLookups,
                ScrapeSeederCounts = settings.ScrapeSeederCounts,
                IndexMaxTorrents = settings.IndexMaxTorrents,
                IndexMaxAgeDays = settings.IndexMaxAgeDays,
            };
        }
    }

    /// <summary>Copies these values into <paramref name="settings"/> after checking them.</summary>
    /// <exception cref="ArgumentException">A value is not one the app can use; nothing was changed.</exception>
    public void ApplyTo(AppSettings settings)
    {
        if (string.IsNullOrWhiteSpace(DownloadsDirectory) || !Path.IsPathFullyQualified(DownloadsDirectory))
            throw new ArgumentException("The downloads folder must be a full path.");
        foreach (var (name, port) in new[] { ("Listen", ListenPort), ("DHT", DhtPort), ("Crawler", CrawlerPort) })
        {
            if (port is not 0 && port is < 1024 or > 65535)
                throw new ArgumentException($"{name} port must be between 1024 and 65535.");
        }
        if (MaxDownloadKBps is < 0 or > 1_000_000 || MaxUploadKBps is < 0 or > 1_000_000)
            throw new ArgumentException("Bandwidth limits must be between 0 and 1,000,000 KB/s.");
        if (IndexMaxTorrents is < 0 or > 100_000_000)
            throw new ArgumentException("The index size limit must be between 0 and 100,000,000.");
        if (IndexMaxAgeDays is < 0 or > AppSettings.MaxIndexMaxAgeDays)
            throw new ArgumentException($"The index age limit must be between 0 and {AppSettings.MaxIndexMaxAgeDays:N0} days.");

        var trackers = TrackerList.Parse(string.Join("\n", Trackers ?? new List<string>()));
        if (trackers.Rejected.Count > 0)
        {
            var first = trackers.Rejected[0];
            throw new ArgumentException($"A tracker line can't be used: {first.Line} ({first.Reason}).");
        }

        Trackers = trackers.Valid.ToList();
        CopyTo(settings);
    }

    /// <summary>
    /// Copies these values without checking them. For a client's copy of a service's settings: the
    /// service has already checked them, and a path from a Linux service is not "fully qualified"
    /// to a Windows client.
    /// </summary>
    public void CopyTo(AppSettings settings)
    {
        lock (settings.SyncRoot)
        {
            settings.DownloadsDirectory = DownloadsDirectory;
            settings.ListenPort = ListenPort;
            settings.DhtPort = DhtPort;
            settings.CrawlerPort = CrawlerPort;
            settings.MaxDownloadKBps = MaxDownloadKBps;
            settings.MaxUploadKBps = MaxUploadKBps;
            settings.Trackers = (Trackers ?? new List<string>()).ToList();
            settings.UseTrackersForLookups = UseTrackersForLookups;
            settings.ScrapeSeederCounts = ScrapeSeederCounts;
            settings.IndexMaxTorrents = IndexMaxTorrents;
            settings.IndexMaxAgeDays = IndexMaxAgeDays;
        }
    }
}
