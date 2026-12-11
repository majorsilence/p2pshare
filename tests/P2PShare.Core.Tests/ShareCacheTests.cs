using MonoTorrent;
using MonoTorrent.Client;
using MonoTorrent.PieceWriter;
using P2PShare.Core.Engine;
using P2PShare.Core.Settings;
using ReusableTasks;

namespace P2PShare.Core.Tests;

/// <summary>
/// A share's .torrent kept between runs: seeded again without reading its files when nothing changed,
/// and built again whenever anything did, so an out-of-date torrent is never served.
/// </summary>
public class ShareCacheTests
{
    /// <summary>The engine's disk, counting what is read through it (building a torrent and checking one both read every byte).</summary>
    private sealed class CountingDisk : IPieceWriter
    {
        private readonly IPieceWriter _inner;
        private long _read;

        public CountingDisk(IPieceWriter inner) => _inner = inner;

        public long BytesRead => Interlocked.Read(ref _read);

        public async ReusableTask<int> ReadAsync(ITorrentManagerFile file, long offset, Memory<byte> buffer)
        {
            var count = await _inner.ReadAsync(file, offset, buffer);
            Interlocked.Add(ref _read, count);
            return count;
        }

        public ReusableTask CloseAsync(ITorrentManagerFile file) => _inner.CloseAsync(file);
        public ReusableTask FlushAsync(ITorrentManagerFile file) => _inner.FlushAsync(file);
        public ReusableTask<bool> ExistsAsync(ITorrentManagerFile file) => _inner.ExistsAsync(file);
        public ReusableTask MoveAsync(ITorrentManagerFile file, string fullPath, bool overwrite) => _inner.MoveAsync(file, fullPath, overwrite);
        public ReusableTask SetMaximumOpenFilesAsync(int maximumOpenFiles) => _inner.SetMaximumOpenFilesAsync(maximumOpenFiles);
        public ReusableTask WriteAsync(ITorrentManagerFile file, long offset, ReadOnlyMemory<byte> buffer) => _inner.WriteAsync(file, offset, buffer);
        public int OpenFiles => _inner.OpenFiles;
        public int MaximumOpenFiles => _inner.MaximumOpenFiles;
        public void Dispose() => _inner.Dispose();
    }

    /// <summary>One run of the engine on a data folder that outlives it.</summary>
    private sealed class Run : IAsyncDisposable
    {
        private readonly List<CountingDisk> _disks = new();

        public Run(TempDir dir)
        {
            Engine = new TorrentEngine(
                new EngineOptions(dir.File("downloads"), dir.File("cache"), Net.FreeTcpPort(), 0, 0, 0, EnableNetworkDiscovery: false),
                Factories.Default.WithPieceWriterCreator(max =>
                {
                    var disk = new CountingDisk(new DiskWriter(max));
                    lock (_disks) _disks.Add(disk);
                    return disk;
                }),
                shutdownGrace: null);
            CacheDirectory = dir.File("shares");
            TorrentDirectory = dir.File("made");
        }

        public TorrentEngine Engine { get; }

        public string CacheDirectory { get; }

        public string TorrentDirectory { get; }

        public long BytesRead
        {
            get { lock (_disks) return _disks.Sum(d => d.BytesRead); }
        }

        public async Task<(TransferSnapshot Snapshot, bool Reused)> ShareAsync(string path, IReadOnlyList<string>? trackers = null)
        {
            var (started, reused) = await Engine.ShareWithCacheAsync(path, TorrentDirectory, trackers, CacheDirectory);
            TransferSnapshot Now() => Engine.GetSnapshots().Single(s => s.InfoHashHex == started.InfoHashHex);
            Assert.True(await Net.WaitUntilAsync(() => Now().State == TorrentState.Seeding, TimeSpan.FromSeconds(30)), "the share never got to seeding");
            return (Now(), reused);
        }

        public ValueTask DisposeAsync() => Engine.DisposeAsync();
    }

    private static string MakeFolder(TempDir dir)
    {
        var folder = dir.File("Holiday photos");
        Directory.CreateDirectory(Path.Combine(folder, "day two"));
        Loopback.WriteFile(Path.Combine(folder, "one.jpg"), 180_000, seed: 1);
        Loopback.WriteFile(Path.Combine(folder, "two.jpg"), 70_000, seed: 2);
        Loopback.WriteFile(Path.Combine(folder, "day two", "three.jpg"), 260_000, seed: 3);
        return folder;
    }

    /// <summary>A share made and seeded once, then shut down cleanly (which leaves MonoTorrent's resume data).</summary>
    private static async Task<string> ShareOnceAsync(TempDir dir, string path, IReadOnlyList<string>? trackers = null)
    {
        await using var first = new Run(dir);
        var (snapshot, reused) = await first.ShareAsync(path, trackers);
        Assert.False(reused);
        Assert.Equal(1, first.Engine.SharesBuilt);
        Assert.True(first.BytesRead > 0);
        return snapshot.InfoHashHex;
    }

    [Fact]
    public async Task An_unchanged_share_is_seeded_again_without_reading_a_byte_of_it()
    {
        using var dir = new TempDir();
        var folder = MakeFolder(dir);
        var hash = await ShareOnceAsync(dir, folder);

        await using var second = new Run(dir);
        var (snapshot, reused) = await second.ShareAsync(folder);

        Assert.True(reused);
        Assert.Equal(hash, snapshot.InfoHashHex);
        Assert.Equal(0, second.Engine.SharesBuilt);
        Assert.Equal(0, second.BytesRead); // no rebuild and no hash check: seeding straight from the resume data
        Assert.True(snapshot.IsSeedOnly);
        Assert.Equal("Holiday photos", snapshot.Name);
    }

    [Fact]
    public async Task A_single_file_share_is_kept_the_same_way()
    {
        using var dir = new TempDir();
        var file = Loopback.WriteFile(dir.File("talk.mp4"), 300_000, seed: 9);
        var hash = await ShareOnceAsync(dir, file);

        await using var second = new Run(dir);
        var (snapshot, reused) = await second.ShareAsync(file);

        Assert.True(reused);
        Assert.Equal(hash, snapshot.InfoHashHex);
        Assert.Equal(0, second.BytesRead);
    }

    [Fact]
    public async Task A_changed_file_is_never_served_from_the_old_torrent()
    {
        using var dir = new TempDir();
        var folder = MakeFolder(dir);
        var hash = await ShareOnceAsync(dir, folder);
        var oldResume = Directory.GetFiles(dir.File("cache"), "*.fresume", SearchOption.AllDirectories);
        Assert.Single(oldResume);

        // Same size, new contents: an edit in place.
        var changed = Path.Combine(folder, "two.jpg");
        var bytes = File.ReadAllBytes(changed);
        bytes[1234] ^= 0xFF;
        File.WriteAllBytes(changed, bytes);
        File.SetLastWriteTimeUtc(changed, File.GetLastWriteTimeUtc(changed).AddSeconds(5));

        await using var second = new Run(dir);
        var (snapshot, reused) = await second.ShareAsync(folder);

        Assert.False(reused);
        Assert.NotEqual(hash, snapshot.InfoHashHex);
        Assert.Equal(1, second.Engine.SharesBuilt);
        Assert.Equal(100, snapshot.ProgressPercent); // the new torrent's pieces match what is on disk now
        Assert.False(File.Exists(oldResume[0]), "the old torrent's resume data should be gone");
    }

    [Fact]
    public async Task A_file_only_touched_is_read_again_too()
    {
        using var dir = new TempDir();
        var folder = MakeFolder(dir);
        var hash = await ShareOnceAsync(dir, folder);
        var touched = Path.Combine(folder, "one.jpg");
        File.SetLastWriteTimeUtc(touched, File.GetLastWriteTimeUtc(touched).AddMinutes(1));

        await using var second = new Run(dir);
        var (snapshot, reused) = await second.ShareAsync(folder);

        Assert.False(reused);
        Assert.Equal(hash, snapshot.InfoHashHex); // the same bytes make the same torrent
        Assert.Equal(1, second.Engine.SharesBuilt);
    }

    [Fact]
    public async Task A_missing_or_an_added_file_rebuilds_the_share()
    {
        using var dir = new TempDir();
        var folder = MakeFolder(dir);
        var hash = await ShareOnceAsync(dir, folder);

        File.Delete(Path.Combine(folder, "day two", "three.jpg"));
        string afterDelete;
        await using (var second = new Run(dir))
        {
            var (snapshot, reused) = await second.ShareAsync(folder);
            Assert.False(reused);
            Assert.NotEqual(hash, snapshot.InfoHashHex);
            Assert.Equal(250_000, snapshot.TotalSize);
            afterDelete = snapshot.InfoHashHex;
        }

        Loopback.WriteFile(Path.Combine(folder, "four.jpg"), 40_000, seed: 4);
        await using (var third = new Run(dir))
        {
            var (snapshot, reused) = await third.ShareAsync(folder);
            Assert.False(reused);
            Assert.NotEqual(afterDelete, snapshot.InfoHashHex);
            Assert.Equal(290_000, snapshot.TotalSize);
        }

        // And with nothing changed since, the latest one is kept.
        await using var fourth = new Run(dir);
        Assert.True((await fourth.ShareAsync(folder)).Reused);
        Assert.Equal(0, fourth.BytesRead);
    }

    [Fact]
    public async Task A_kept_torrent_is_given_the_tracker_list_as_it_is_now()
    {
        using var dir = new TempDir();
        var file = Loopback.WriteFile(dir.File("notes.txt"), 20_000, seed: 6);
        // Loopback addresses nothing listens on: a test must not announce anywhere real.
        await ShareOnceAsync(dir, file, new[] { "http://127.0.0.1:9/announce" });

        await using var second = new Run(dir);
        var (snapshot, reused) = await second.ShareAsync(file, new[] { "udp://127.0.0.1:9/announce" });

        Assert.True(reused);
        Assert.Equal(new[] { "udp://127.0.0.1:9/announce" }, second.Engine.GetTrackerUrls(snapshot.InfoHashHex));
        var written = Torrent.Load(Path.Combine(second.TorrentDirectory, "notes.txt.torrent"));
        Assert.Equal("udp://127.0.0.1:9/announce", written.AnnounceUrls.SelectMany(t => t).Single());
    }

    [Fact]
    public async Task A_damaged_or_edited_cache_entry_is_rebuilt_not_trusted()
    {
        using var dir = new TempDir();
        var folder = MakeFolder(dir);
        await ShareOnceAsync(dir, folder);
        var entry = Assert.Single(Directory.GetFiles(dir.File("shares"), "*.json"));

        foreach (var damage in new Func<string, string>[]
        {
            text => text[..(text.Length / 2)],                                                  // cut short
            text => text.Replace("\"infoHash\":\"", "\"infoHash\":\"00", StringComparison.Ordinal), // another torrent's hash
            text => text.Replace("\"version\":1", "\"version\":99", StringComparison.Ordinal),
        })
        {
            var good = File.ReadAllText(entry);
            File.WriteAllText(entry, damage(good));
            await using (var run = new Run(dir))
            {
                Assert.False((await run.ShareAsync(folder)).Reused);
                Assert.Equal(1, run.Engine.SharesBuilt);
            }
            Assert.True((await Reuses(dir, folder)), "a rebuilt share should be kept again");
        }
    }

    private static async Task<bool> Reuses(TempDir dir, string path)
    {
        await using var run = new Run(dir);
        return (await run.ShareAsync(path)).Reused;
    }

    // ---- through the service --------------------------------------------------------------

    [Fact]
    public async Task The_service_resumes_a_share_without_reading_it_and_forgets_it_when_sharing_stops()
    {
        using var dir = new TempDir();
        var folder = MakeFolder(dir);
        AppSettings Settings()
        {
            var settings = AppSettings.Load(dir.File("home"));
            settings.DownloadsDirectory = dir.File("downloads");
            settings.ListenPort = Net.FreeTcpPort();
            settings.CrawlerPort = 0;
            settings.Trackers = new List<string>();
            return settings;
        }

        await using (var service = new P2PShareService(Settings(), enableNetwork: false))
        {
            await service.StartAsync();
            Assert.True(await service.AddSharedPathAsync(folder));
            Assert.True(await Net.WaitUntilAsync(() => service.Engine.GetSnapshots().Single().State == TorrentState.Seeding, TimeSpan.FromSeconds(30)));
        }
        Assert.Single(Directory.GetFiles(Path.Combine(dir.File("home"), "torrents", "shares"), "*.json"));

        await using (var restarted = new P2PShareService(Settings(), enableNetwork: false))
        {
            var log = new List<string>();
            restarted.SubscribeToActivity(entry => { lock (log) log.Add(entry.Message); });
            await restarted.StartAsync();
            Assert.True(await Net.WaitUntilAsync(() => restarted.Engine.GetSnapshots().SingleOrDefault()?.State == TorrentState.Seeding, TimeSpan.FromSeconds(30)));
            Assert.Equal(0, restarted.Engine.SharesBuilt);
            lock (log) Assert.Contains($"Resumed seeding: {folder}", log);

            await restarted.RemoveTransferAsync(restarted.Engine.GetSnapshots().Single().InfoHashHex);
        }
        Assert.Empty(Directory.GetFiles(Path.Combine(dir.File("home"), "torrents", "shares"), "*.json"));
    }
}
