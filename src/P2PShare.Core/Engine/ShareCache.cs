using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MonoTorrent;
using MonoTorrent.BEncoding;

namespace P2PShare.Core.Engine;

/// <summary>
/// The .torrent of each shared file or folder, and the size and last-write time of every file it was
/// built from, so the next start can seed it again without reading every byte to rebuild it. One JSON
/// file per share in the data folder (<c>torrents/shares</c>), written atomically.
/// <para>
/// A share is reused only when the files on disk are exactly the ones it was built from: the same
/// paths, sizes and last-write times, and nothing missing or added. Anything else rebuilds it, so a
/// changed file is never served from an out-of-date torrent. (A change that keeps both the size and the
/// last-write time, which takes deliberate effort, is the one thing this can't see.)
/// </para>
/// </summary>
internal sealed class ShareCache
{
    private const int FileVersion = 1;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly string _directory;

    public ShareCache(string directory) => _directory = directory;

    /// <summary>One file of a share as it was when the torrent was built.</summary>
    public sealed record FileStamp(string Path, long Length, long LastWriteUtcTicks);

    private sealed record Entry(int Version, string Source, string InfoHash, List<FileStamp> Files, string Torrent, DateTime Built);

    /// <summary>
    /// The files a share is made of as they are now, in the order the comparison uses. Taken before the
    /// torrent is built and again after: if they differ, a file changed while it was read.
    /// </summary>
    public static List<FileStamp> Stamp(IEnumerable<FileMapping> files) =>
        files.Select(f =>
            {
                var info = new FileInfo(f.Source);
                return new FileStamp(f.Destination, info.Exists ? info.Length : -1, info.Exists ? info.LastWriteTimeUtc.Ticks : 0);
            })
            .OrderBy(f => f.Path, StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// The torrent built from <paramref name="source"/> last time, if it was built from exactly the
    /// files in <paramref name="now"/>; otherwise null, and the share has to be built again.
    /// </summary>
    public BEncodedDictionary? TryGet(string source, string torrentName, IReadOnlyList<FileStamp> now)
    {
        var entry = Read(source);
        if (entry is null || entry.Files.Count != now.Count) return null;
        for (var i = 0; i < now.Count; i++)
        {
            if (entry.Files[i] != now[i]) return null;
        }

        try
        {
            var dictionary = BEncodedValue.Decode<BEncodedDictionary>(Convert.FromBase64String(entry.Torrent));
            var torrent = Torrent.Load(dictionary);
            // The file is ours, but a damaged or edited one must not get as far as being seeded.
            if (!string.Equals(torrent.InfoHashes.V1OrV2.ToHex(), entry.InfoHash, StringComparison.OrdinalIgnoreCase)
                || torrent.Name != torrentName
                || torrent.Files.Count != now.Count
                || torrent.Size != now.Sum(f => f.Length)
                || !torrent.Files.Select(f => f.Length).Order().SequenceEqual(now.Select(f => f.Length).Order()))
                return null;
            return dictionary;
        }
        catch (Exception ex) when (ex is FormatException or BEncodingException or ArgumentException or InvalidOperationException or TorrentException)
        {
            return null;
        }
    }

    /// <summary>Remembers the torrent built from <paramref name="source"/> (without trackers, which are added each time).</summary>
    /// <returns>The info-hash the share had before, if it was a different one.</returns>
    public string? Save(string source, string infoHash, IReadOnlyList<FileStamp> files, BEncodedDictionary torrent)
    {
        var previous = Read(source)?.InfoHash;
        var entry = new Entry(FileVersion, Normalize(source), infoHash, files.ToList(), Convert.ToBase64String(torrent.Encode()), DateTime.UtcNow);

        Directory.CreateDirectory(_directory);
        var path = PathFor(source);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(entry, Json));
        File.Move(temp, path, overwrite: true);
        return previous is not null && !string.Equals(previous, infoHash, StringComparison.OrdinalIgnoreCase) ? previous : null;
    }

    /// <summary>Forgets a share (it stopped being shared).</summary>
    /// <returns>The info-hash it had, or null if nothing was kept for it.</returns>
    public string? Remove(string source)
    {
        var previous = Read(source)?.InfoHash;
        try { File.Delete(PathFor(source)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return previous;
    }

    private Entry? Read(string source)
    {
        var path = PathFor(source);
        try
        {
            if (!File.Exists(path)) return null;
            var entry = JsonSerializer.Deserialize<Entry>(File.ReadAllText(path), Json);
            // The name is a hash of the path; the path inside says whose it really is.
            if (entry is null || entry.Version != FileVersion || entry.Files is null || entry.Torrent is null || entry.InfoHash is null
                || !string.Equals(entry.Source, Normalize(source), PathComparison))
                return null;
            return entry;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return null;
        }
    }

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private string PathFor(string source)
    {
        var key = Normalize(source);
        if (PathComparison == StringComparison.OrdinalIgnoreCase) key = key.ToUpperInvariant();
        return Path.Combine(_directory, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant() + ".json");
    }
}
