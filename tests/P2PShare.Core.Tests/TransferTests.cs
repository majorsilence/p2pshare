using System.Diagnostics;
using MonoTorrent;
using MonoTorrent.Client;
using MonoTorrent.PieceWriter;
using P2PShare.Core.Engine;
using P2PShare.Core.Settings;
using ReusableTasks;

namespace P2PShare.Core.Tests;

/// <summary>
/// Real transfers between two offline services on loopback, one sharing and one downloading. They
/// find each other through a <see cref="FakeUdpTracker"/>, the only tracker either lists, so nothing
/// reaches the DHT, a real tracker or the router. Each scenario is its own class so they run side by side.
/// </summary>
internal static class Loopback
{
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    /// <summary>Settings for one side, with its own data folder, listing only the loopback tracker.</summary>
    public static AppSettings Settings(TempDir dir, string name, FakeUdpTracker tracker)
    {
        var home = dir.File(name);
        var settings = AppSettings.Load(home);
        settings.DownloadsDirectory = Path.Combine(home, "downloads");
        settings.ListenPort = Net.FreeTcpPort();
        settings.CrawlerPort = 0;
        settings.Trackers = new List<string> { tracker.Url };
        return settings;
    }

    public static async Task<P2PShareService> StartAsync(AppSettings settings)
    {
        var service = new P2PShareService(settings, enableNetwork: false);
        await service.StartAsync();
        return service;
    }

    public static string WriteFile(string path, int length, int seed)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    /// <summary>Shares a file or folder and waits until the seeder is in the tracker's swarm.</summary>
    public static async Task<string> ShareAsync(P2PShareService seeder, FakeUdpTracker tracker, string path)
    {
        Assert.True(await seeder.AddSharedPathAsync(path));
        var hash = seeder.Engine.GetSnapshots().Single(s => s.Name == Path.GetFileName(path)).InfoHashHex;
        Assert.True(await Net.WaitUntilAsync(() => tracker.SwarmOf(hash).Count > 0, Patience), "the seeder never announced");
        return hash;
    }

    public static TransferSnapshot? Find(P2PShareService service, string hash) =>
        service.Engine.GetSnapshots().FirstOrDefault(s => s.InfoHashHex.Equals(hash, StringComparison.OrdinalIgnoreCase));

    public static async Task<TransferSnapshot> WaitForAsync(
        P2PShareService service, string hash, Func<TransferSnapshot, bool> condition, string failure)
    {
        TransferSnapshot? last = null;
        var reached = await Net.WaitUntilAsync(() => (last = Find(service, hash)) is { } s && condition(s), Patience);
        Assert.True(reached, $"{failure} (last seen: {last?.ToString() ?? "no transfer"})");
        return last!;
    }

    public static bool IsComplete(TransferSnapshot s) => s.ProgressPercent >= 100 && s.State == TorrentState.Seeding;

    /// <summary>The .torrent the app makes when it shares <paramref name="file"/>, made by a throwaway engine.</summary>
    public static async Task<string> MakeTorrentAsync(TempDir dir, string file)
    {
        var made = dir.File("made");
        await using (var maker = new TorrentEngine(new EngineOptions(
            dir.File("maker-downloads"), dir.File("maker-cache"), Net.FreeTcpPort(), 0, 0, 0, EnableNetworkDiscovery: false)))
        {
            await maker.ShareAsync(file, made);
        }
        return Directory.GetFiles(made, "*.torrent").Single();
    }

    public static void AssertSameBytes(string expected, string actual) =>
        Assert.True(File.ReadAllBytes(expected).AsSpan().SequenceEqual(ReadShared(actual)), $"{actual} is not the same as {expected}");

    // The engine may still have the file open for writing (MonoTorrent 3.9.0-alpha did, just after
    // finishing), which File.ReadAllBytes's sharing mode refuses.
    private static byte[] ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }
}

public class LoopbackDownloadTests
{
    [Fact]
    public async Task A_shared_folder_downloads_byte_for_byte_survives_remove_and_re_add_and_comes_back_after_a_restart()
    {
        using var dir = new TempDir();
        await using var tracker = new FakeUdpTracker();
        var folder = dir.File("Holiday photos");
        var beach = Loopback.WriteFile(Path.Combine(folder, "beach.jpg"), 300_001, seed: 1);
        var hills = Loopback.WriteFile(Path.Combine(folder, "day 2", "hills.jpg"), 250_000, seed: 2);
        var settings = Loopback.Settings(dir, "downloader", tracker);
        var got = Path.Combine(settings.DownloadsDirectory, "Holiday photos");
        string hash;

        await using (var seeder = await Loopback.StartAsync(Loopback.Settings(dir, "seeder", tracker)))
        {
            hash = await Loopback.ShareAsync(seeder, tracker, folder);
            await using var downloader = await Loopback.StartAsync(settings);
            await downloader.AddDownloadAsync(hash.ToLowerInvariant()); // a bare info-hash, as pasted into the window

            // The magnet link carries no metadata: the name and file list come from the seeder (BEP 9).
            var done = await Loopback.WaitForAsync(downloader, hash, Loopback.IsComplete, "the download never finished");
            Assert.Equal("Holiday photos", done.Name);
            Assert.Equal(550_001, done.TotalSize);
            Assert.Equal(Path.GetFullPath(got), Path.GetFullPath(done.Folder));
            Loopback.AssertSameBytes(beach, Path.Combine(got, "beach.jpg"));
            Loopback.AssertSameBytes(hills, Path.Combine(got, "day 2", "hills.jpg"));

            // Removing forgets the transfer but leaves what was downloaded...
            await downloader.RemoveTransferAsync(hash);
            Assert.Empty(downloader.Engine.GetSnapshots());
            Assert.Empty(downloader.Settings.Downloads);
            Loopback.AssertSameBytes(beach, Path.Combine(got, "beach.jpg"));

            // ...and leaves MonoTorrent able to take the same torrent again, which it refuses while it holds it.
            await downloader.AddDownloadAsync(hash);
            await Loopback.WaitForAsync(downloader, hash, Loopback.IsComplete, "the download added again never completed");
        } // the downloader shuts down, then the seeder

        // With the seeder gone, the restarted downloader still knows what the magnet link is (from the
        // metadata it saved) and that it is complete.
        await using var restarted = await Loopback.StartAsync(AppSettings.Load(settings.AppDataDirectory));
        var back = await Loopback.WaitForAsync(restarted, hash, Loopback.IsComplete, "the finished download did not come back complete");
        Assert.Equal("Holiday photos", back.Name);
        Loopback.AssertSameBytes(hills, Path.Combine(got, "day 2", "hills.jpg"));
    }
}

public class PauseAndResumeTests
{
    // MonoTorrent 3.9.0-alpha.unstable.rev0000 fails this when other transfers run at the same time:
    // a resumed download says it is complete while blocks of zeros are still on disk (see CLAUDE.md).
    // Three pairs run side by side to give it that chance.
    [Fact]
    public async Task Paused_downloads_take_nothing_until_resumed_and_then_finish_intact() =>
        await Task.WhenAll(Enumerable.Range(1, 3).Select(PauseThenResumeAsync));

    private static async Task PauseThenResumeAsync(int pair)
    {
        using var dir = new TempDir();
        await using var tracker = new FakeUdpTracker();
        var file = Loopback.WriteFile(dir.File("paused.bin"), 1_000_000, seed: 10 + pair);
        var torrent = await Loopback.MakeTorrentAsync(dir, file);

        // Added and paused before anyone has the torrent...
        var settings = Loopback.Settings(dir, "downloader", tracker);
        await using var downloader = await Loopback.StartAsync(settings);
        var hash = (await downloader.AddDownloadAsync(torrent)).InfoHashHex;
        await Loopback.WaitForAsync(downloader, hash, s => s.State == TorrentState.Downloading, "the download never started");
        await downloader.Engine.PauseAsync(hash);
        await Loopback.WaitForAsync(downloader, hash, s => s.State == TorrentState.Paused, "the download never paused");

        // ...then a seeder turns up. While paused, nothing is taken from it.
        await using var seeder = await Loopback.StartAsync(Loopback.Settings(dir, "seeder", tracker));
        Assert.Equal(hash, await Loopback.ShareAsync(seeder, tracker, file), ignoreCase: true);
        await Task.Delay(TimeSpan.FromSeconds(5)); // more than two of the tracker's announce intervals
        var paused = Loopback.Find(downloader, hash)!;
        Assert.Equal(TorrentState.Paused, paused.State);
        Assert.Equal(0, paused.ProgressPercent);

        await downloader.Engine.ResumeAsync(hash);
        await Loopback.WaitForAsync(downloader, hash, Loopback.IsComplete, "the download never finished after resuming");
        Loopback.AssertSameBytes(file, Path.Combine(settings.DownloadsDirectory, "paused.bin"));
    }
}

public class RestartTests
{
    [Fact]
    public async Task A_half_finished_download_keeps_its_progress_through_a_restart_and_then_finishes()
    {
        using var dir = new TempDir();
        await using var tracker = new FakeUdpTracker();
        var file = Loopback.WriteFile(dir.File("big.bin"), 2_000_000, seed: 4);
        var torrent = await Loopback.MakeTorrentAsync(dir, file);
        var settings = Loopback.Settings(dir, "downloader", tracker);

        // Half of it is on disk already, as if an earlier session had got that far, and nobody has the rest.
        var partial = Path.Combine(settings.DownloadsDirectory, "big.bin");
        Directory.CreateDirectory(settings.DownloadsDirectory);
        File.WriteAllBytes(partial, File.ReadAllBytes(file).AsSpan(0, 1_000_000).ToArray());
        string hash;
        double before;
        await using (var downloader = await Loopback.StartAsync(settings))
        {
            hash = (await downloader.AddDownloadAsync(torrent)).InfoHashHex;
            before = (await Loopback.WaitForAsync(downloader, hash,
                s => s.State == TorrentState.Downloading && s.ProgressPercent > 0, "the pieces on disk were not found")).ProgressPercent;
            Assert.InRange(before, 40, 60);
        }

        // Shutting down saved how far it had got, so the next start need not check the pieces again.
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(settings.AppDataDirectory, "cache"), "*.fresume", SearchOption.AllDirectories));

        await using var restarted = await Loopback.StartAsync(AppSettings.Load(settings.AppDataDirectory));
        var resumed = await Loopback.WaitForAsync(restarted, hash, s => s.State == TorrentState.Downloading, "the download did not come back");
        Assert.Equal(before, resumed.ProgressPercent);

        // A seeder turns up and the download finishes.
        await using var seeder = await Loopback.StartAsync(Loopback.Settings(dir, "seeder", tracker));
        await Loopback.ShareAsync(seeder, tracker, file);
        await Loopback.WaitForAsync(restarted, hash, Loopback.IsComplete, "the download never finished after the restart");
        Loopback.AssertSameBytes(file, partial);
    }
}

public class BoundedShutdownTests
{
    /// <summary>A disk that works until told to stall, then never finishes closing or flushing a file.</summary>
    private sealed class StallingDisk : IPieceWriter
    {
        private readonly IPieceWriter _inner;
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _stalls;
        private volatile bool _stall;

        public StallingDisk(IPieceWriter inner) => _inner = inner;

        public void StallFromNowOn() => _stall = true;

        public void Release() => _release.TrySetResult();

        /// <summary>Calls that have stalled so far.</summary>
        public int Stalls => Volatile.Read(ref _stalls);

        private async ReusableTask StallIfToldAsync()
        {
            if (!_stall) return;
            Interlocked.Increment(ref _stalls);
            await _release.Task;
        }

        public async ReusableTask CloseAsync(ITorrentManagerFile file)
        {
            await StallIfToldAsync();
            await _inner.CloseAsync(file);
        }

        public async ReusableTask FlushAsync(ITorrentManagerFile file)
        {
            await StallIfToldAsync();
            await _inner.FlushAsync(file);
        }

        // MonoTorrent 3.9 adds CreateAsync, GetLengthAsync and SetLengthAsync to this interface.
        public ReusableTask<bool> ExistsAsync(ITorrentManagerFile file) => _inner.ExistsAsync(file);
        public ReusableTask MoveAsync(ITorrentManagerFile file, string fullPath, bool overwrite) => _inner.MoveAsync(file, fullPath, overwrite);
        public ReusableTask<int> ReadAsync(ITorrentManagerFile file, long offset, Memory<byte> buffer) => _inner.ReadAsync(file, offset, buffer);
        public ReusableTask SetMaximumOpenFilesAsync(int maximumOpenFiles) => _inner.SetMaximumOpenFilesAsync(maximumOpenFiles);
        public ReusableTask WriteAsync(ITorrentManagerFile file, long offset, ReadOnlyMemory<byte> buffer) => _inner.WriteAsync(file, offset, buffer);
        public int OpenFiles => _inner.OpenFiles;
        public int MaximumOpenFiles => _inner.MaximumOpenFiles;
        public void Dispose() => _inner.Dispose();
    }

    [Fact]
    public async Task Shutdown_gives_up_on_a_torrent_whose_disk_never_answers()
    {
        using var dir = new TempDir();
        var file = Loopback.WriteFile(dir.File("stuck.bin"), 100_000, seed: 5);
        // The engine and the torrent creator each get a disk from the factories: stall them all.
        var disks = new System.Collections.Concurrent.ConcurrentBag<StallingDisk>();
        var factories = Factories.Default.WithPieceWriterCreator(max =>
        {
            var disk = new StallingDisk(new DiskWriter(max));
            disks.Add(disk);
            return disk;
        });
        var engine = new TorrentEngine(
            new EngineOptions(dir.File("downloads"), dir.File("cache"), Net.FreeTcpPort(), 0, 0, 0, EnableNetworkDiscovery: false),
            factories, shutdownGrace: TimeSpan.FromSeconds(1));
        try
        {
            await engine.ShareAsync(file, dir.File("made"));
            Assert.True(await Net.WaitUntilAsync(
                () => engine.GetSnapshots().Single().State == TorrentState.Seeding, TimeSpan.FromSeconds(30)));

            // From here on MonoTorrent can't close the file, so stopping the torrent never finishes.
            foreach (var disk in disks) disk.StallFromNowOn();
            var clock = Stopwatch.StartNew();
            await engine.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));

            Assert.True(disks.Sum(d => d.Stalls) > 0, "shutdown never touched the disk, so this proves nothing");
            Assert.InRange(clock.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(5)); // two 1 s limits, and slack
        }
        finally
        {
            foreach (var disk in disks) disk.Release(); // let MonoTorrent's abandoned stop run to its end
        }
    }
}
