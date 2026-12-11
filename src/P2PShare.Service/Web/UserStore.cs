using System.Text.Json;

namespace P2PShare.Service.Web;

/// <summary>
/// The people who may log in to the web interface: <c>users.json</c> in the data folder, with a
/// salted password hash for each and nothing else secret. The service reads the file again whenever
/// it changes, so <c>--add-user</c> works while the service runs.
/// </summary>
internal sealed class UserStore
{
    public const string FileName = "users.json";
    public const int MinPasswordLength = 10;
    public const int MaxPasswordLength = 256;
    public const int MaxNameLength = 64;

    private sealed record UserRecord(string Name, string Hash, DateTime Created);

    private sealed record UserFile(List<UserRecord> Users);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string _path;
    private readonly int _iterations;
    private readonly object _lock = new();
    private Dictionary<string, UserRecord> _users = new();
    private (DateTime Written, long Length)? _loaded;
    private string? _dummyHash;

    public UserStore(string dataDirectory, int iterations = PasswordHasher.DefaultIterations)
    {
        _path = Path.Combine(dataDirectory, FileName);
        _iterations = iterations;
    }

    /// <summary>The form a name is kept and compared in: trimmed and lower-case.</summary>
    public static string Normalize(string? name) => (name ?? "").Trim().ToLowerInvariant();

    /// <summary>Letters, digits and . _ @ - only, so a name is safe to log and to put in a file.</summary>
    public static bool IsValidName(string normalized) =>
        normalized.Length is >= 1 and <= MaxNameLength
        && normalized.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '.' or '_' or '@' or '-');

    /// <summary>Why a password can't be used, or null when it can.</summary>
    public static string? CheckPassword(string? password, string normalizedName)
    {
        if (string.IsNullOrEmpty(password) || password.Length < MinPasswordLength)
            return $"The password must be at least {MinPasswordLength} characters.";
        if (password.Length > MaxPasswordLength) return $"The password can be at most {MaxPasswordLength} characters.";
        if (string.Equals(password, normalizedName, StringComparison.OrdinalIgnoreCase))
            return "The password can't be the same as the user name.";
        return null;
    }

    public IReadOnlyList<string> Names()
    {
        lock (_lock)
        {
            Refresh();
            return _users.Keys.Order(StringComparer.Ordinal).ToList();
        }
    }

    public int Count
    {
        get
        {
            lock (_lock)
            {
                Refresh();
                return _users.Count;
            }
        }
    }

    public bool Exists(string name)
    {
        lock (_lock)
        {
            Refresh();
            return _users.ContainsKey(Normalize(name));
        }
    }

    /// <summary>
    /// Changes whenever the user's password does (each hash has its own salt, so even setting the same
    /// password again changes it), and is null once the user is gone. A session records it at sign-in
    /// and ends when it no longer matches, which is how <c>--set-password</c> and <c>--remove-user</c>,
    /// run beside the service, reach sessions it has kept since before a restart. Derived from the
    /// stored hash and safe to keep next to the sessions: it says nothing about the password.
    /// </summary>
    public string? Stamp(string name)
    {
        string hash;
        lock (_lock)
        {
            Refresh();
            if (!_users.TryGetValue(Normalize(name), out var record)) return null;
            hash = record.Hash;
        }
        return Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("p2pshare-session-stamp\n" + hash)));
    }

    /// <exception cref="ArgumentException">The name or password can't be used, or the name is taken; the message is for the person typing.</exception>
    public void Add(string name, string password)
    {
        var normalized = Normalize(name);
        CheckName(normalized);
        if (CheckPassword(password, normalized) is { } problem) throw new ArgumentException(problem);

        var hash = PasswordHasher.Hash(password, _iterations);
        lock (_lock)
        {
            Refresh();
            if (_users.ContainsKey(normalized)) throw new ArgumentException($"There is already a user called {normalized}.");
            _users[normalized] = new UserRecord(normalized, hash, DateTime.UtcNow);
            Save();
        }
    }

    /// <exception cref="ArgumentException">There is no such user or the password can't be used.</exception>
    public void SetPassword(string name, string password)
    {
        var normalized = Normalize(name);
        if (CheckPassword(password, normalized) is { } problem) throw new ArgumentException(problem);

        var hash = PasswordHasher.Hash(password, _iterations);
        lock (_lock)
        {
            Refresh();
            if (!_users.TryGetValue(normalized, out var existing)) throw new ArgumentException($"There is no user called {normalized}.");
            _users[normalized] = existing with { Hash = hash };
            Save();
        }
    }

    public bool Remove(string name)
    {
        lock (_lock)
        {
            Refresh();
            if (!_users.Remove(Normalize(name))) return false;
            Save();
            return true;
        }
    }

    /// <summary>
    /// True when the name and password belong together. An unknown name still costs a full hash
    /// check, so how long this takes doesn't say whether the user exists.
    /// </summary>
    public bool Verify(string name, string password)
    {
        string hash;
        bool known;
        lock (_lock)
        {
            Refresh();
            known = _users.TryGetValue(Normalize(name), out var record);
            hash = record?.Hash ?? (_dummyHash ??= PasswordHasher.Hash("not-a-real-password", _iterations));
        }

        var matches = PasswordHasher.Verify(password, hash);
        return known && matches;
    }

    private static void CheckName(string normalized)
    {
        if (!IsValidName(normalized))
        {
            throw new ArgumentException(
                $"A user name is 1 to {MaxNameLength} letters, digits and . _ @ - (capitals count as lower case).");
        }
    }

    /// <summary>Reads the file again if someone else changed it. Hold the lock.</summary>
    private void Refresh()
    {
        (DateTime, long)? now = null;
        try
        {
            var info = new FileInfo(_path);
            if (info.Exists) now = (info.LastWriteTimeUtc, info.Length);
        }
        catch (IOException) { }

        if (now == _loaded && _loaded is not null) return;
        if (now is null)
        {
            _users = new Dictionary<string, UserRecord>();
            _loaded = null;
            return;
        }

        try
        {
            var file = JsonSerializer.Deserialize<UserFile>(File.ReadAllText(_path), Json);
            _users = (file?.Users ?? new List<UserRecord>())
                .Where(u => IsValidName(Normalize(u.Name)) && !string.IsNullOrEmpty(u.Hash))
                .GroupBy(u => Normalize(u.Name))
                .ToDictionary(g => g.Key, g => g.First() with { Name = g.Key });
            _loaded = now;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // A file that can't be read gives nobody access; keep what was loaded, if anything, and try again next time.
            if (_loaded is null) _users = new Dictionary<string, UserRecord>();
        }
    }

    private void Save()
    {
        var directory = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(directory);
        var json = JsonSerializer.Serialize(new UserFile(_users.Values.OrderBy(u => u.Name, StringComparer.Ordinal).ToList()), Json);

        var temp = _path + ".tmp";
        // Created empty and restricted first, so the hashes are never in a file others can read.
        using (File.Create(temp)) { }
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.WriteAllText(temp, json);
        File.Move(temp, _path, overwrite: true);

        var info = new FileInfo(_path);
        _loaded = (info.LastWriteTimeUtc, info.Length);
    }
}
