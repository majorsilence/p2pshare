using P2PShare.Core;
using P2PShare.Core.Api;
using P2PShare.Core.Settings;

namespace P2PShare.Desktop;

/// <summary>How the window was asked to start: with its own engine, or connected to a service.</summary>
internal sealed record StartupOptions(Uri? Connect, string? Token, bool ForceLocal, bool AllowInsecure)
{
    public const string ServerEnvironmentVariable = "P2PSHARE_SERVER";

    public const string Usage =
        "Usage: P2PShare.Desktop [--connect URL] [--token TOKEN | --token-file PATH] [--local] [--allow-insecure]\n\n" +
        "  --connect URL      use the service at URL instead of running the engine in this window\n" +
        "                     (or set P2PSHARE_SERVER)\n" +
        "  --token TOKEN      the service's token (or set P2PSHARE_TOKEN; --token-file keeps it out of the process list)\n" +
        "  --token-file PATH  read the token from a file\n" +
        "  --local            run the engine in this window even if a service is running here\n" +
        "  --allow-insecure   allow a plain http address on another machine (the token then crosses the network unprotected)";

    /// <exception cref="ArgumentException">An option is unknown or has no value; the message says what to fix.</exception>
    public static StartupOptions Parse(IReadOnlyList<string> args, Func<string, string?> environment)
    {
        string? connect = environment(ServerEnvironmentVariable);
        string? token = environment(ServiceDiscovery.TokenEnvironmentVariable);
        bool local = false, insecure = false;

        for (var i = 0; i < args.Count; i++)
        {
            string Value()
            {
                if (i + 1 >= args.Count) throw new ArgumentException($"{args[i]} needs a value.\n\n{Usage}");
                return args[++i];
            }

            switch (args[i])
            {
                case "--connect": connect = Value(); break;
                case "--token": token = Value(); break;
                case "--token-file":
                    var path = Value();
                    try { token = File.ReadAllText(path).Trim(); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        throw new ArgumentException($"Couldn't read the token file {path}: {ex.Message}");
                    }
                    break;
                case "--local": local = true; break;
                case "--allow-insecure": insecure = true; break;
                case "--help" or "-h" or "-?": throw new ArgumentException(Usage);
                default: throw new ArgumentException($"Unknown option {args[i]}.\n\n{Usage}");
            }
        }

        if (local && !string.IsNullOrWhiteSpace(connect))
            throw new ArgumentException("--local and --connect can't be used together.");

        Uri? address = null;
        if (!string.IsNullOrWhiteSpace(connect) && !Uri.TryCreate(connect.Trim(), UriKind.Absolute, out address))
            throw new ArgumentException($"{connect} is not a web address (try http://127.0.0.1:6980).");

        return new StartupOptions(address, string.IsNullOrWhiteSpace(token) ? null : token.Trim(), local, insecure);
    }
}

/// <summary>What the window is running on: a client, and whatever must be let go of when it closes.</summary>
internal sealed class Session : IAsyncDisposable
{
    private readonly InstanceLock? _lock;

    public Session(IShareClient client, InstanceLock? instanceLock = null)
    {
        Client = client;
        _lock = instanceLock;
    }

    public IShareClient Client { get; }

    public async ValueTask DisposeAsync()
    {
        try { await Client.DisposeAsync().ConfigureAwait(false); }
        finally { _lock?.Dispose(); }
    }
}

internal static class Startup
{
    /// <summary>
    /// Picks where the engine runs. An address given on the command line is used or reported as
    /// failing, never quietly replaced by a local engine. Otherwise a service already running on
    /// this machine is used; failing that the window runs its own engine, if nothing else is
    /// using the data folder.
    /// </summary>
    /// <exception cref="ShareClientException">The service named on the command line can't be used.</exception>
    /// <exception cref="InvalidOperationException">Another process holds the data folder and can't be connected to.</exception>
    /// <param name="enableNetwork">False only in tests: the engine then keeps off the public DHT and the router.</param>
    public static async Task<Session> OpenAsync(StartupOptions options, string dataDirectory, bool enableNetwork = true)
    {
        if (options.Connect is { } address)
        {
            if (options.Token is not { } token)
                throw new ShareClientException($"Connecting to {address} needs a token: use --token, --token-file or P2PSHARE_TOKEN.");
            return new Session(await RemoteClient.ConnectAsync(address, token, options.AllowInsecure).ConfigureAwait(false));
        }

        string? serviceProblem = null;
        if (!options.ForceLocal && ServiceDiscovery.FindLocal(dataDirectory) is { } found)
        {
            try
            {
                return new Session(await RemoteClient.ConnectAsync(found.Address, found.Token, allowInsecure: false).ConfigureAwait(false));
            }
            catch (ShareClientException ex)
            {
                serviceProblem = $"A P2PShare service seems to be running on this computer ({found.Address}) but can't be used: {ex.Message}";
            }
        }

        var instanceLock = InstanceLock.TryAcquire(dataDirectory);
        if (instanceLock is null)
        {
            throw new InvalidOperationException(
                (serviceProblem is null ? "" : serviceProblem + "\n\n") +
                $"Another P2PShare is already using {dataDirectory}. Close it, or use P2PSHARE_HOME to give this one its own folder.");
        }

        var service = new P2PShareService(AppSettings.Load(dataDirectory), enableNetwork);
        _ = service.StartAsync();
        return new Session(new LocalClient(service, ownsService: true), instanceLock);
    }
}
