using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace P2PShare.Service.Web;

/// <summary>
/// One logged-in browser: who, the secret that must accompany any change it asks for, and the user's
/// <see cref="UserStore.Stamp"/> when it signed in (the session ends when that changes).
/// </summary>
internal sealed record WebSession(string User, string Csrf, DateTimeOffset Created, DateTimeOffset LastSeen, string Stamp = "");

/// <summary>
/// Logged-in browsers. The cookie holds a random token; only its SHA-256 is kept here, so a memory dump,
/// a log of this table or the file it is saved to doesn't hand out sessions. The CSRF secret is worked
/// out from the token each time (an HMAC keyed with it), so it is never stored either.
/// <para>
/// With a <c>file</c>, the table is also kept in the data folder (<see cref="FileName"/>, owner-only on
/// Linux and macOS), written whole and atomically on every sign-in and sign-out and read back at start,
/// so a restart or an upgrade doesn't sign every browser out. A session ends after <see cref="Idle"/>
/// without use, <see cref="Absolute"/> after login, on sign-out, and, through its stamp, when the user's
/// password changes or the user is removed.
/// </para>
/// </summary>
internal sealed class SessionStore
{
    public const string FileName = "web-sessions.json";
    public static readonly TimeSpan DefaultIdle = TimeSpan.FromHours(12);
    public static readonly TimeSpan DefaultAbsolute = TimeSpan.FromDays(7);
    public const int DefaultMaxSessions = 2_000;

    /// <summary>
    /// How stale the saved "last used" time of a session may get before it is written again. Saving it on
    /// every request (once a second per browser) would be a write a second for nothing; after a restart a
    /// session may just end this much sooner than it would have.
    /// </summary>
    public static readonly TimeSpan LastSeenSaveInterval = TimeSpan.FromMinutes(10);

    private const int FileVersion = 1;
    private static readonly byte[] CsrfLabel = Encoding.UTF8.GetBytes("p2pshare-csrf");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly TimeProvider _clock;
    private readonly int _max;
    private readonly string? _path;
    private readonly Action<string>? _log;
    private readonly ConcurrentDictionary<string, Entry> _sessions = new(StringComparer.Ordinal);
    private readonly object _saveLock = new();
    private bool _saveFailing;

    /// <summary>A session as kept: no token and no CSRF secret.</summary>
    private sealed record Entry(string User, string Stamp, DateTimeOffset Created, DateTimeOffset LastSeen, DateTimeOffset SavedLastSeen);

    private sealed record SavedSession(string Key, string User, string Stamp, DateTimeOffset Created, DateTimeOffset LastSeen);

    private sealed record SessionFile(int Version, List<SavedSession> Sessions);

    /// <param name="file">Where the sessions are kept between runs, or null to keep them in memory only.</param>
    /// <param name="log">Told when the file can't be read or written (sign-ins carry on in memory).</param>
    public SessionStore(
        TimeProvider? clock = null, TimeSpan? idle = null, TimeSpan? absolute = null, int maxSessions = DefaultMaxSessions,
        string? file = null, Action<string>? log = null)
    {
        _clock = clock ?? TimeProvider.System;
        Idle = idle ?? DefaultIdle;
        Absolute = absolute ?? DefaultAbsolute;
        _max = maxSessions;
        _path = file;
        _log = log;
        Load();
    }

    public TimeSpan Idle { get; }

    public TimeSpan Absolute { get; }

    public int Count => _sessions.Count;

    /// <summary>Starts a session for <paramref name="user"/>. The token goes into the cookie and is not kept.</summary>
    /// <param name="stamp">The user's <see cref="UserStore.Stamp"/> now; the session ends when it changes.</param>
    public (string Token, WebSession Session) Create(string user, string stamp = "")
    {
        PurgeExpired(save: false);
        // A flood of logins can't grow this without limit: the oldest session makes room.
        while (_sessions.Count >= _max)
        {
            var oldest = _sessions.OrderBy(s => s.Value.LastSeen).Select(s => s.Key).FirstOrDefault();
            if (oldest is null || !_sessions.TryRemove(oldest, out _)) break;
        }

        var token = Base64Url(RandomNumberGenerator.GetBytes(32));
        var now = _clock.GetUtcNow();
        _sessions[Key(token)] = new Entry(user, stamp, now, now, now);
        Save();
        return (token, new WebSession(user, Csrf(token), now, now, stamp));
    }

    /// <summary>The session behind a cookie value, with its idle time reset, or null when there is none or it has expired.</summary>
    public WebSession? Validate(string? token)
    {
        if (!IsPlausible(token)) return null;

        var key = Key(token!);
        if (!_sessions.TryGetValue(key, out var entry)) return null;

        var now = _clock.GetUtcNow();
        if (Expired(entry, now))
        {
            if (_sessions.TryRemove(key, out _)) Save();
            return null;
        }

        var due = now - entry.SavedLastSeen >= LastSeenSaveInterval;
        var seen = entry with { LastSeen = now, SavedLastSeen = due ? now : entry.SavedLastSeen };
        // Only over the entry this call read: a sign-out that got in between must not be undone.
        if (!_sessions.TryUpdate(key, seen, entry))
        {
            if (!_sessions.TryGetValue(key, out var current)) return null;
            seen = current;
            due = false;
        }
        if (due) Save();
        return new WebSession(seen.User, Csrf(token!), seen.Created, seen.LastSeen, seen.Stamp);
    }

    public void Revoke(string? token)
    {
        if (IsPlausible(token) && _sessions.TryRemove(Key(token!), out _)) Save();
    }

    /// <summary>
    /// Ends every session of one user, for when the person is removed or their password changes; with
    /// <paramref name="keepToken"/>, all but that one (the browser that changed the password).
    /// </summary>
    /// <returns>How many sessions were ended.</returns>
    public int RevokeUser(string user, string? keepToken = null)
    {
        var keep = IsPlausible(keepToken) ? Key(keepToken!) : null;
        var ended = 0;
        foreach (var pair in _sessions)
        {
            if (pair.Key == keep || !string.Equals(pair.Value.User, user, StringComparison.Ordinal)) continue;
            if (_sessions.TryRemove(pair.Key, out _)) ended++;
        }
        if (ended > 0) Save();
        return ended;
    }

    /// <summary>Gives a session the user's new stamp, so it outlives the password change it made itself.</summary>
    public void Restamp(string? token, string stamp)
    {
        if (!IsPlausible(token)) return;
        var key = Key(token!);
        while (_sessions.TryGetValue(key, out var entry))
        {
            if (_sessions.TryUpdate(key, entry with { Stamp = stamp }, entry))
            {
                Save();
                return;
            }
        }
    }

    private bool Expired(Entry entry, DateTimeOffset now) =>
        now - entry.LastSeen > Idle || now - entry.Created > Absolute
        // A clock set back by more than a session lives: don't trust what was saved before it.
        || entry.Created - now > Absolute;

    private void PurgeExpired(bool save)
    {
        var now = _clock.GetUtcNow();
        var removed = false;
        foreach (var pair in _sessions)
        {
            if (Expired(pair.Value, now) && _sessions.TryRemove(pair.Key, out _)) removed = true;
        }
        if (removed && save) Save();
    }

    // ---- the file ---------------------------------------------------------------------------

    private void Load()
    {
        if (_path is null || !File.Exists(_path)) return;

        try
        {
            var file = JsonSerializer.Deserialize<SessionFile>(File.ReadAllText(_path), Json);
            var now = _clock.GetUtcNow();
            foreach (var saved in file?.Sessions ?? new List<SavedSession>())
            {
                // Only what this class could have written: anything else is dropped, never half-trusted.
                if (saved is null || !IsKey(saved.Key) || saved.User is null || !UserStore.IsValidName(saved.User) || saved.Stamp is null) continue;
                var entry = new Entry(saved.User, saved.Stamp, saved.Created, saved.LastSeen, saved.LastSeen);
                if (saved.LastSeen < saved.Created || Expired(entry, now)) continue;
                _sessions[saved.Key] = entry;
            }

            while (_sessions.Count > _max)
            {
                var oldest = _sessions.OrderBy(s => s.Value.LastSeen).Select(s => s.Key).First();
                _sessions.TryRemove(oldest, out _);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            // Everyone signs in again; that is all a damaged file costs.
            _sessions.Clear();
            _log?.Invoke($"Could not read the saved web sessions ({ex.Message}); browsers will have to sign in again.");
        }
    }

    /// <summary>Writes the whole table, atomically. A failure is logged once and sign-ins carry on in memory.</summary>
    private void Save()
    {
        if (_path is null) return;

        lock (_saveLock)
        {
            var sessions = _sessions
                .Select(pair => new SavedSession(pair.Key, pair.Value.User, pair.Value.Stamp, pair.Value.Created, pair.Value.LastSeen))
                .OrderBy(s => s.Created)
                .ToList();
            var temp = _path + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                // Created empty and restricted first, as users.json is: only the service's user reads it.
                using (File.Create(temp)) { }
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                File.WriteAllText(temp, JsonSerializer.Serialize(new SessionFile(FileVersion, sessions), Json));
                File.Move(temp, _path, overwrite: true);
                if (_saveFailing) _log?.Invoke("The web sessions are being saved again.");
                _saveFailing = false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (!_saveFailing) _log?.Invoke($"Could not save the web sessions ({ex.Message}); a restart will sign browsers out.");
                _saveFailing = true;
            }
        }
    }

    // ---- small pieces ---------------------------------------------------------------------------

    private static bool IsPlausible(string? token) => !string.IsNullOrEmpty(token) && token.Length <= 128;

    private static bool IsKey(string? key)
    {
        if (key is null || key.Length != 44) return false;
        Span<byte> bytes = stackalloc byte[33];
        return Convert.TryFromBase64String(key, bytes, out var written) && written == 32;
    }

    private static string Key(string token) => Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    /// <summary>The session's CSRF secret: only someone holding the cookie's token can work it out.</summary>
    private static string Csrf(string token) => Base64Url(HMACSHA256.HashData(Encoding.UTF8.GetBytes(token), CsrfLabel));

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
