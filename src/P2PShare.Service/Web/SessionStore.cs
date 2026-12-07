using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace P2PShare.Service.Web;

/// <summary>One logged-in browser: who, and the secret that must accompany any change it asks for.</summary>
internal sealed record WebSession(string User, string Csrf, DateTimeOffset Created, DateTimeOffset LastSeen);

/// <summary>
/// Logged-in browsers, in memory. The cookie holds a random token; only its SHA-256 is kept here,
/// so a memory dump or a log of this table doesn't hand out sessions. A session ends after
/// <see cref="Idle"/> without use or <see cref="Absolute"/> after login, and with a restart.
/// </summary>
internal sealed class SessionStore
{
    public static readonly TimeSpan DefaultIdle = TimeSpan.FromHours(12);
    public static readonly TimeSpan DefaultAbsolute = TimeSpan.FromDays(7);
    public const int DefaultMaxSessions = 2_000;

    private readonly TimeProvider _clock;
    private readonly int _max;
    private readonly ConcurrentDictionary<string, WebSession> _sessions = new();

    public SessionStore(TimeProvider? clock = null, TimeSpan? idle = null, TimeSpan? absolute = null, int maxSessions = DefaultMaxSessions)
    {
        _clock = clock ?? TimeProvider.System;
        Idle = idle ?? DefaultIdle;
        Absolute = absolute ?? DefaultAbsolute;
        _max = maxSessions;
    }

    public TimeSpan Idle { get; }

    public TimeSpan Absolute { get; }

    public int Count => _sessions.Count;

    /// <summary>Starts a session for <paramref name="user"/>. The token goes into the cookie and is not kept.</summary>
    public (string Token, WebSession Session) Create(string user)
    {
        PurgeExpired();
        // A flood of logins can't grow this without limit: the oldest session makes room.
        while (_sessions.Count >= _max)
        {
            var oldest = _sessions.OrderBy(s => s.Value.LastSeen).Select(s => s.Key).FirstOrDefault();
            if (oldest is null || !_sessions.TryRemove(oldest, out _)) break;
        }

        var token = Base64Url(RandomNumberGenerator.GetBytes(32));
        var now = _clock.GetUtcNow();
        var session = new WebSession(user, Base64Url(RandomNumberGenerator.GetBytes(32)), now, now);
        _sessions[Key(token)] = session;
        return (token, session);
    }

    /// <summary>The session behind a cookie value, with its idle time reset, or null when there is none or it has expired.</summary>
    public WebSession? Validate(string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 128) return null;

        var key = Key(token);
        if (!_sessions.TryGetValue(key, out var session)) return null;

        var now = _clock.GetUtcNow();
        if (now - session.LastSeen > Idle || now - session.Created > Absolute)
        {
            _sessions.TryRemove(key, out _);
            return null;
        }

        var seen = session with { LastSeen = now };
        _sessions[key] = seen;
        return seen;
    }

    public void Revoke(string? token)
    {
        if (!string.IsNullOrEmpty(token) && token.Length <= 128) _sessions.TryRemove(Key(token), out _);
    }

    /// <summary>Ends every session of one user, for when the person is removed or their password changes.</summary>
    public void RevokeUser(string user)
    {
        foreach (var pair in _sessions)
        {
            if (string.Equals(pair.Value.User, user, StringComparison.Ordinal)) _sessions.TryRemove(pair.Key, out _);
        }
    }

    private void PurgeExpired()
    {
        var now = _clock.GetUtcNow();
        foreach (var pair in _sessions)
        {
            if (now - pair.Value.LastSeen > Idle || now - pair.Value.Created > Absolute) _sessions.TryRemove(pair.Key, out _);
        }
    }

    private static string Key(string token) => Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
