using System.Buffers.Binary;
using MonoTorrent.BEncoding;

namespace P2PShare.Core.Engine;

/// <summary>
/// The DHT nodes MonoTorrent's own DHT knew when last saved, so the next start can ask them instead of
/// bootstrapping from the public routers. The file holds compact node entries (20-byte id, IPv4 address,
/// port: 26 bytes each) back to back, which is the form <c>DhtEngine.Add</c> takes.
/// <para>
/// Why not MonoTorrent's own <c>AutoSaveLoadDhtCache</c> (3.0.2): it saves only in
/// <c>ClientEngine.StopAsync</c>, which saves only once every torrent is stopped, and metadata lookups
/// are torrents of their own that run all the time, so it never got there (and with no downloads or
/// shares, shutdown never called it at all). And what it saves (<c>SaveNodesAsync</c>: a bencoded list)
/// is not what it loads (<c>StartAsync(bytes)</c> reads the bytes as one string of 26-byte entries), so a
/// saved file would have come back as made-up nodes.
/// </para>
/// </summary>
internal static class DhtNodeCache
{
    public const string FileName = "dht-nodes.dat";
    public const int CompactNodeLength = 26;

    /// <summary>More than a full routing table holds; a bigger file is not one this class wrote.</summary>
    public const int MaxNodes = 2_000;

    /// <summary>
    /// The nodes in what <c>DhtEngine.SaveNodesAsync</c> returned (a bencoded list of 26-byte strings),
    /// back to back, leaving out entries that can't be asked (port 0, address 0.0.0.0).
    /// </summary>
    public static byte[] FromSaved(ReadOnlySpan<byte> saved)
    {
        if (saved.IsEmpty) return Array.Empty<byte>();

        BEncodedValue value;
        try { value = BEncodedValue.Decode(saved); }
        catch (Exception ex) when (ex is BEncodingException or ArgumentException or InvalidOperationException) { return Array.Empty<byte>(); }

        using var nodes = new MemoryStream();
        var count = 0;
        void Take(ReadOnlySpan<byte> entry)
        {
            if (count >= MaxNodes || !Usable(entry)) return;
            nodes.Write(entry);
            count++;
        }

        switch (value)
        {
            case BEncodedList list:
                foreach (var item in list)
                {
                    if (item is BEncodedString { Span.Length: CompactNodeLength } entry) Take(entry.Span);
                }
                break;
            case BEncodedString flat when flat.Span.Length % CompactNodeLength == 0:
                for (var i = 0; i < flat.Span.Length; i += CompactNodeLength) Take(flat.Span.Slice(i, CompactNodeLength));
                break;
        }
        return nodes.ToArray();
    }

    /// <summary>The saved nodes, or null when there is no file or it isn't one this class wrote.</summary>
    public static byte[]? Read(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length == 0 || info.Length % CompactNodeLength != 0 || info.Length > MaxNodes * CompactNodeLength)
                return null;
            return File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Replaces the file, atomically: a crash mid-write leaves the previous one.</summary>
    public static void Write(string path, byte[] nodes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllBytes(temp, nodes);
        File.Move(temp, path, overwrite: true);
    }

    private static bool Usable(ReadOnlySpan<byte> entry) =>
        BinaryPrimitives.ReadUInt16BigEndian(entry.Slice(24, 2)) != 0 && BinaryPrimitives.ReadUInt32BigEndian(entry.Slice(20, 4)) != 0;
}
