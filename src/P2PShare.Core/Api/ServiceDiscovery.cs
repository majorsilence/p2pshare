using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace P2PShare.Core.Api;

/// <summary>What a running service leaves in its data folder so a window on the same machine can find it.</summary>
public sealed record ServiceMarker(string Url, int ProcessId);

/// <summary>
/// Holds a data folder for one process at a time. Two engines on one folder would fight over the
/// database, the DHT cache and the ports, so the window and the service both take this first.
/// </summary>
public sealed class InstanceLock : IDisposable
{
    private readonly FileStream _file;

    private InstanceLock(FileStream file) => _file = file;

    /// <summary>The lock, or null when another process already has this folder.</summary>
    public static InstanceLock? TryAcquire(string dataDirectory)
    {
        Directory.CreateDirectory(dataDirectory);
        try
        {
            var file = new FileStream(
                Path.Combine(dataDirectory, ServiceDiscovery.LockFileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return new InstanceLock(file);
        }
        catch (IOException)
        {
            return null;
        }
    }

    public void Dispose() => _file.Dispose();
}

/// <summary>
/// The service's token and where to find a running one. The token is a password: whoever has it
/// can start downloads, share files and change settings, so it is kept readable by the owner only
/// and only ever sent in a request header.
/// </summary>
public static class ServiceDiscovery
{
    public const string LockFileName = "instance.lock";
    public const string TokenFileName = "service-token";
    public const string MarkerFileName = "service.json";

    /// <summary>Set this to give the service a token of your own (for example from a secrets store) instead of the generated one.</summary>
    public const string TokenEnvironmentVariable = "P2PSHARE_TOKEN";

    /// <summary>Tokens shorter than this are refused, so a weak one can't be set by accident.</summary>
    public const int MinTokenLength = 16;

    /// <summary>The service's token: from the environment if set, else the saved one, else a new random one that is saved.</summary>
    public static string LoadOrCreateToken(string dataDirectory)
    {
        var fromEnvironment = Environment.GetEnvironmentVariable(TokenEnvironmentVariable)?.Trim();
        if (!string.IsNullOrEmpty(fromEnvironment))
        {
            if (fromEnvironment.Length < MinTokenLength)
                throw new InvalidOperationException($"{TokenEnvironmentVariable} must be at least {MinTokenLength} characters.");
            return fromEnvironment;
        }

        Directory.CreateDirectory(dataDirectory);
        var path = Path.Combine(dataDirectory, TokenFileName);
        if (File.Exists(path))
        {
            var saved = File.ReadAllText(path).Trim();
            if (saved.Length >= MinTokenLength) return saved;
        }

        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        WriteOwnerOnly(path, token);
        return token;
    }

    public static void WriteMarker(string dataDirectory, string url)
    {
        Directory.CreateDirectory(dataDirectory);
        File.WriteAllText(
            Path.Combine(dataDirectory, MarkerFileName),
            JsonSerializer.Serialize(new ServiceMarker(url, Environment.ProcessId), ApiJson.Options));
    }

    public static void RemoveMarker(string dataDirectory)
    {
        try { File.Delete(Path.Combine(dataDirectory, MarkerFileName)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// The address and token of a service running on this machine from this data folder, or null.
    /// A marker left behind by a service that died is ignored.
    /// </summary>
    public static (Uri Address, string Token)? FindLocal(string dataDirectory)
    {
        try
        {
            var markerPath = Path.Combine(dataDirectory, MarkerFileName);
            if (!File.Exists(markerPath)) return null;

            var marker = JsonSerializer.Deserialize<ServiceMarker>(File.ReadAllText(markerPath), ApiJson.Options);
            if (marker is null || !Uri.TryCreate(marker.Url, UriKind.Absolute, out var address) || !address.IsLoopback) return null;
            if (!IsRunning(marker.ProcessId)) return null;

            var token = LoadOrCreateToken(dataDirectory);
            return (address, token);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static bool IsRunning(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static void WriteOwnerOnly(string path, string content)
    {
        // Created empty and restricted first, so the token is never in a file others can read.
        using (File.Create(path)) { }
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.WriteAllText(path, content);
    }
}
