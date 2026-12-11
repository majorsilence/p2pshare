using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using P2PShare.Core;
using P2PShare.Core.Api;
using P2PShare.Core.Settings;
using P2PShare.Service;
using P2PShare.Service.Web;

namespace P2PShare.Service.Tests;

/// <summary>A clock the tests move by hand, so sessions and lock-outs can expire without waiting.</summary>
internal sealed class FakeClock : TimeProvider
{
    private DateTimeOffset _now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>
/// A real service on a loopback port, with the engine switched to offline mode, for a client to talk
/// to. Nothing here reaches the public DHT, a tracker or the router.
/// </summary>
internal sealed class RunningService : IAsyncDisposable
{
    public const string Token = "test-token-0123456789abcdef";

    private WebApplication _app;
    private readonly List<IAsyncDisposable> _clients = new();

    private RunningService(string directory, P2PShareService service, WebApplication app, Uri address)
    {
        Directory = directory;
        Service = service;
        _app = app;
        Address = address;
    }

    public string Directory { get; }

    /// <summary>The web logins, when the service was started with the web interface on. Hashes are cheap here (1,000 rounds), so tests are quick.</summary>
    public UserStore Users { get; private set; } = null!;

    public FakeClock Clock { get; } = new();

    /// <summary>Where this service looks for the web interface's files.</summary>
    public string WebRoot => Path.Combine(Directory, "web");

    private WebAccessOptions? _web;

    public P2PShareService Service { get; }

    public Uri Address { get; private set; }

    public string File(string name) => Path.Combine(Directory, name);

    public static async Task<RunningService> StartAsync(bool startEngine = false, bool web = false)
    {
        var directory = Path.Combine(Path.GetTempPath(), "p2pshare-service-tests", Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(directory);

        var settings = AppSettings.Load(directory);
        settings.DownloadsDirectory = Path.Combine(directory, "downloads");
        settings.ListenPort = FreePort();
        settings.CrawlerPort = 0;
        settings.Trackers = new List<string>(); // the default list is the public trackers
        var service = new P2PShareService(settings, enableNetwork: false);
        if (startEngine) await service.StartAsync();

        var running = new RunningService(directory, service, null!, null!);
        if (web) running._web = running.MakeWebOptions(new LoginThrottle(running.Clock));

        running._app = ServiceHost.Build(new[] { "http://127.0.0.1:0" }, service, Token, running._web);
        await running._app.StartAsync();
        running.Address = new Uri(running._app.Urls.First());
        return running;
    }

    /// <summary>The web side as a newly started service process makes it: its own user and session stores, reading the data folder.</summary>
    private WebAccessOptions MakeWebOptions(LoginThrottle throttle)
    {
        Users = new UserStore(Directory, iterations: 1_000);
        Sessions = new SessionStore(Clock, file: File(SessionStore.FileName), log: SessionLog.Add);
        return new WebAccessOptions
        {
            Users = Users,
            WebRoot = WebRoot,
            Clock = Clock,
            Sessions = Sessions,
            Throttle = throttle,
        };
    }

    /// <summary>The signed-in browsers, kept in the data folder as the real service keeps them.</summary>
    public SessionStore Sessions { get; private set; } = null!;

    /// <summary>What the session store had to say (a file it couldn't read or write).</summary>
    public List<string> SessionLog { get; } = new();

    /// <summary>
    /// Stops the web side and starts it again on the same address, with fresh user and session stores
    /// that know only what the data folder holds, as a restarted or upgraded service would. (The engine
    /// carries on; it is the web side that has to remember who was signed in.)
    /// </summary>
    public async Task RestartAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        // A restart forgets failed logins too: they are kept in memory only.
        _web = MakeWebOptions(new LoginThrottle(Clock));
        _app = ServiceHost.Build(new[] { Address.GetLeftPart(UriPartial.Authority) }, Service, Token, _web);
        await _app.StartAsync();
    }

    public async Task<RemoteClient> ConnectAsync(string? token = null) =>
        Track(await RemoteClient.ConnectAsync(Address, token ?? Token, uiStatePath: File("client-ui.json")));

    private RemoteClient Track(RemoteClient client)
    {
        _clients.Add(client);
        return client;
    }

    /// <summary>Stops answering, as a service that has gone away would.</summary>
    public async Task StopListeningAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    /// <summary>Starts answering again on the same address, as a restarted service would.</summary>
    public async Task ResumeListeningAsync()
    {
        _app = ServiceHost.Build(new[] { Address.GetLeftPart(UriPartial.Authority) }, Service, Token, _web);
        await _app.StartAsync();
    }

    public static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try { return ((IPEndPoint)listener.LocalEndpoint).Port; }
        finally { listener.Stop(); }
    }

    public static async Task<bool> EventuallyAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(15));
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            await Task.Delay(50);
        }
        return condition();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var client in _clients) await client.DisposeAsync();
        try { await _app.StopAsync(); } catch (ObjectDisposedException) { }
        try { await _app.DisposeAsync(); } catch (ObjectDisposedException) { }
        await Service.DisposeAsync();
        try { System.IO.Directory.Delete(Directory, recursive: true); }
        catch { /* a straggling file handle must not fail the run */ }
    }
}
