using System.Net;

namespace P2PShare.Service.Web;

/// <summary>
/// Slows down password guessing. Failed logins are counted per user name and per client address
/// over a sliding window; once either has had too many, every login for it is refused (even with
/// the right password) until the oldest failure has aged out. Unknown names are counted exactly like
/// known ones, so a lock-out doesn't say who has an account.
/// </summary>
internal sealed class LoginThrottle
{
    public const int DefaultUserLimit = 5;
    public const int DefaultAddressLimit = 20;
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromMinutes(15);
    private const int MaxKeys = 50_000;

    private readonly TimeProvider _clock;
    private readonly int _userLimit;
    private readonly int _addressLimit;
    private readonly TimeSpan _window;
    private readonly object _lock = new();
    private readonly Dictionary<string, Queue<DateTimeOffset>> _failures = new(StringComparer.Ordinal);

    public LoginThrottle(
        TimeProvider? clock = null, int userLimit = DefaultUserLimit, int addressLimit = DefaultAddressLimit, TimeSpan? window = null)
    {
        _clock = clock ?? TimeProvider.System;
        _userLimit = userLimit;
        _addressLimit = addressLimit;
        _window = window ?? DefaultWindow;
    }

    /// <summary>How long to wait before this address may try this user name again, or null when it may try now.</summary>
    public TimeSpan? RetryAfter(IPAddress? address, string user)
    {
        lock (_lock)
        {
            var now = _clock.GetUtcNow();
            var wait = Wait("u:" + Key(user), _userLimit, now);
            var other = Wait("a:" + AddressKey(address), _addressLimit, now);
            if (other is { } o && (wait is not { } w || o > w)) wait = o;
            return wait;
        }
    }

    public void Failed(IPAddress? address, string user)
    {
        lock (_lock)
        {
            var now = _clock.GetUtcNow();
            Record("u:" + Key(user), _userLimit, now);
            Record("a:" + AddressKey(address), _addressLimit, now);
        }
    }

    /// <summary>A good login forgives that user name's earlier failures; the address keeps its count.</summary>
    public void Succeeded(string user)
    {
        lock (_lock) _failures.Remove("u:" + Key(user));
    }

    private TimeSpan? Wait(string key, int limit, DateTimeOffset now)
    {
        if (!_failures.TryGetValue(key, out var queue)) return null;
        while (queue.Count > 0 && now - queue.Peek() >= _window) queue.Dequeue();
        if (queue.Count == 0)
        {
            _failures.Remove(key);
            return null;
        }
        return queue.Count >= limit ? queue.Peek() + _window - now : null;
    }

    private void Record(string key, int limit, DateTimeOffset now)
    {
        if (!_failures.TryGetValue(key, out var queue))
        {
            if (_failures.Count >= MaxKeys) Purge(now);
            _failures[key] = queue = new Queue<DateTimeOffset>();
        }
        queue.Enqueue(now);
        // Only as many as the limit are ever needed to decide.
        while (queue.Count > limit) queue.Dequeue();
    }

    private void Purge(DateTimeOffset now)
    {
        foreach (var key in _failures.Where(p => p.Value.Count == 0 || now - p.Value.Peek() >= _window).Select(p => p.Key).ToList())
            _failures.Remove(key);
        if (_failures.Count >= MaxKeys)
        {
            // Under a flood from more places than this holds, the oldest entries go first.
            foreach (var key in _failures.OrderBy(p => p.Value.Peek()).Take(MaxKeys / 10).Select(p => p.Key).ToList())
                _failures.Remove(key);
        }
    }

    private static string Key(string user)
    {
        var normalized = UserStore.Normalize(user);
        return normalized.Length > UserStore.MaxNameLength ? normalized[..UserStore.MaxNameLength] : normalized;
    }

    /// <summary>An IPv6 address stands for its whole /64, which is what one customer gets, so changing the last 64 bits is no escape.</summary>
    private static string AddressKey(IPAddress? address)
    {
        if (address is null) return "unknown";
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6) return address.ToString();
        return Convert.ToHexString(address.GetAddressBytes().AsSpan(0, 8));
    }
}
