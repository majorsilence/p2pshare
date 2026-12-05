using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace P2PShare.Core.Net;

/// <summary>
/// A UDP tracker (BEP 15) on 127.0.0.1 that only this process talks to. A metadata lookup
/// (MonoTorrent's <c>DownloadMetadataAsync</c>) can't be handed peers directly, but it announces to
/// the trackers in its magnet link; a lookup that has peer hints lists this tracker, and its
/// announce is answered with those peers. Only loopback senders are answered, and only for a
/// torrent currently on offer.
/// </summary>
public sealed class HintTracker : IAsyncDisposable
{
    private const long ProtocolId = 0x41727101980;
    private const int ActionConnect = 0;
    private const int ActionAnnounce = 1;
    private const int ConnectRequestLength = 16;
    private const int AnnounceRequestLength = 98;

    // A lookup lasts seconds, so asking it to come back in half an hour means it never does.
    private const int AnnounceIntervalSeconds = 1800;

    /// <summary>The most peers given out for one torrent.</summary>
    public const int MaxPeers = 32;

    private readonly UdpClient _udp = new(new IPEndPoint(IPAddress.Loopback, 0));
    private readonly long _connectionId = BitConverter.ToInt64(RandomNumberGenerator.GetBytes(8));
    private readonly ConcurrentDictionary<string, IPEndPoint[]> _offers = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private long _announcesAnswered;

    public HintTracker() => _loop = Task.Run(RunAsync);

    public int Port => ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;

    /// <summary>The announce URL to put in a lookup's magnet link.</summary>
    public string Url => $"udp://127.0.0.1:{Port}/announce";

    /// <summary>Announces answered with at least one peer.</summary>
    public long AnnouncesAnswered => Interlocked.Read(ref _announcesAnswered);

    /// <summary>
    /// Answers announces for <paramref name="infoHashHex"/> with <paramref name="peers"/> (IPv4 only)
    /// until the returned handle is disposed.
    /// </summary>
    public IDisposable Offer(string infoHashHex, IEnumerable<IPEndPoint> peers)
    {
        var list = peers.Where(p => p.AddressFamily == AddressFamily.InterNetwork).Distinct().Take(MaxPeers).ToArray();
        _offers[infoHashHex] = list;
        return new Withdrawal(this, infoHashHex, list);
    }

    private sealed class Withdrawal(HintTracker tracker, string key, IPEndPoint[] offered) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            // Only take back what this offer put there, in case a newer offer replaced it.
            if (Interlocked.Exchange(ref _done, 1) == 0)
                tracker._offers.TryRemove(new KeyValuePair<string, IPEndPoint[]>(key, offered));
        }
    }

    private async Task RunAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            UdpReceiveResult request;
            try
            {
                request = await _udp.ReceiveAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { continue; } // Windows reports an earlier send's ICMP "port unreachable" here

            if (!IPAddress.IsLoopback(request.RemoteEndPoint.Address)) continue;
            if (Answer(request.Buffer) is not { } reply) continue;

            try { await _udp.SendAsync(reply, request.RemoteEndPoint).ConfigureAwait(false); }
            catch (SocketException) { }
            catch (ObjectDisposedException) { return; }
        }
    }

    /// <summary>The reply to one datagram, or null when it gets none.</summary>
    internal byte[]? Answer(ReadOnlySpan<byte> request)
    {
        if (request.Length < ConnectRequestLength) return null;

        var action = BinaryPrimitives.ReadInt32BigEndian(request[8..]);
        var transaction = BinaryPrimitives.ReadInt32BigEndian(request[12..]);

        if (action == ActionConnect && BinaryPrimitives.ReadInt64BigEndian(request) == ProtocolId)
        {
            var reply = new byte[16];
            BinaryPrimitives.WriteInt32BigEndian(reply, ActionConnect);
            BinaryPrimitives.WriteInt32BigEndian(reply.AsSpan(4), transaction);
            BinaryPrimitives.WriteInt64BigEndian(reply.AsSpan(8), _connectionId);
            return reply;
        }

        if (action == ActionAnnounce && request.Length >= AnnounceRequestLength
            && BinaryPrimitives.ReadInt64BigEndian(request) == _connectionId)
        {
            var hash = Convert.ToHexString(request.Slice(16, 20));
            var peers = _offers.TryGetValue(hash, out var offered) ? offered : Array.Empty<IPEndPoint>();
            var wanted = BinaryPrimitives.ReadInt32BigEndian(request[92..]);
            var count = wanted > 0 ? Math.Min(wanted, peers.Length) : peers.Length;

            var reply = new byte[20 + 6 * count];
            BinaryPrimitives.WriteInt32BigEndian(reply, ActionAnnounce);
            BinaryPrimitives.WriteInt32BigEndian(reply.AsSpan(4), transaction);
            BinaryPrimitives.WriteInt32BigEndian(reply.AsSpan(8), AnnounceIntervalSeconds);
            BinaryPrimitives.WriteInt32BigEndian(reply.AsSpan(12), 0);     // leechers
            BinaryPrimitives.WriteInt32BigEndian(reply.AsSpan(16), count); // seeders
            for (int i = 0; i < count; i++)
            {
                peers[i].Address.TryWriteBytes(reply.AsSpan(20 + 6 * i, 4), out _);
                BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(24 + 6 * i), (ushort)peers[i].Port);
            }
            if (count > 0) Interlocked.Increment(ref _announcesAnswered);
            return reply;
        }

        return null;
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { await _loop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
        catch (Exception) { }
        _udp.Dispose();
        _cts.Dispose();
    }
}
