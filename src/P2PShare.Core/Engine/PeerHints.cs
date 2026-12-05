using System.Net;
using System.Net.Sockets;

namespace P2PShare.Core.Engine;

/// <summary>
/// Peers known to have a torrent before its lookup starts: the senders of <c>announce_peer</c>
/// queries the crawler received with a token it had handed out (so the address is really theirs).
/// A lookup that starts with one of these doesn't have to find a peer through MonoTorrent's DHT.
/// Thread-safe, kept for a short while and capped, because the network decides how many arrive.
/// </summary>
public sealed class PeerHints
{
    /// <summary>The most peers kept for one torrent; the newest win.</summary>
    public const int MaxPeersPerTorrent = 8;

    public const int DefaultCapacity = 20_000;
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromMinutes(30);

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();
    private readonly int _capacity;
    private readonly TimeSpan _lifetime;
    private readonly Func<DateTime> _clock;

    private sealed class Entry
    {
        public readonly List<(IPEndPoint Peer, DateTime Added)> Peers = new();
        public DateTime LastAdded;
    }

    public PeerHints(int capacity = DefaultCapacity, TimeSpan? lifetime = null, Func<DateTime>? clock = null)
    {
        if (capacity < 1) throw new ArgumentOutOfRangeException(nameof(capacity));
        _capacity = capacity;
        _lifetime = lifetime ?? DefaultLifetime;
        _clock = clock ?? (() => DateTime.UtcNow);
    }

    /// <summary>Torrents with hints held, including any that have expired but not yet been cleared.</summary>
    public int Count
    {
        get { lock (_lock) return _entries.Count; }
    }

    /// <summary>Remembers that <paramref name="peer"/> has the torrent. False if the address can't be a real peer.</summary>
    public bool Add(string infoHashHex, IPEndPoint peer)
    {
        if (!IsUsable(peer)) return false;

        var now = _clock();
        lock (_lock)
        {
            if (!_entries.TryGetValue(infoHashHex, out var entry))
            {
                entry = new Entry();
                _entries[infoHashHex] = entry;
            }

            entry.Peers.RemoveAll(p => p.Peer.Equals(peer) || now - p.Added >= _lifetime);
            entry.Peers.Add((peer, now));
            if (entry.Peers.Count > MaxPeersPerTorrent) entry.Peers.RemoveAt(0);
            entry.LastAdded = now;

            if (_entries.Count > _capacity) Evict(now);
        }
        return true;
    }

    /// <summary>The torrent's unexpired hints, newest last; empty when there are none.</summary>
    public IReadOnlyList<IPEndPoint> Get(string infoHashHex)
    {
        var now = _clock();
        lock (_lock)
        {
            if (!_entries.TryGetValue(infoHashHex, out var entry)) return Array.Empty<IPEndPoint>();

            var fresh = entry.Peers.Where(p => now - p.Added < _lifetime).Select(p => p.Peer).ToArray();
            if (fresh.Length == 0) _entries.Remove(infoHashHex);
            return fresh;
        }
    }

    /// <summary>Forgets a torrent's hints, for when it has been looked up and they are no longer needed.</summary>
    public void Remove(string infoHashHex)
    {
        lock (_lock) _entries.Remove(infoHashHex);
    }

    private void Evict(DateTime now)
    {
        // Expired torrents first; then the ones that have gone longest without a new hint, down to
        // 90% of capacity so the next eviction is not immediately due.
        var expired = _entries.Where(kv => now - kv.Value.LastAdded >= _lifetime).Select(kv => kv.Key).ToList();
        foreach (var key in expired) _entries.Remove(key);
        if (_entries.Count <= _capacity) return;

        var target = (int)(_capacity * 0.9);
        var oldest = _entries.OrderBy(kv => kv.Value.LastAdded).Take(_entries.Count - target).Select(kv => kv.Key).ToList();
        foreach (var key in oldest) _entries.Remove(key);
    }

    /// <summary>
    /// An IPv4 address and port that a real remote peer could have: not port 0, and not an
    /// unspecified, loopback, link-local, multicast or broadcast address. Private (LAN) addresses
    /// are allowed, since a peer on the same network is a real one.
    /// </summary>
    internal static bool IsUsable(IPEndPoint peer)
    {
        if (peer.Port is <= 0 or > 65535) return false;
        if (peer.Address.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = peer.Address.GetAddressBytes();
        if (b[0] == 0 || b[0] == 127 || b[0] >= 224) return false;
        if (b[0] == 169 && b[1] == 254) return false;
        return true;
    }
}
