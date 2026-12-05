using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using P2PShare.Core;
using P2PShare.Core.Api;
using P2PShare.Core.Settings;
using P2PShare.Service;

namespace P2PShare.Service.Tests;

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

    public P2PShareService Service { get; }

    public Uri Address { get; private set; }

    public string File(string name) => Path.Combine(Directory, name);

    public static async Task<RunningService> StartAsync(bool startEngine = false)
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

        var app = ServiceHost.Build(new[] { "http://127.0.0.1:0" }, service, Token);
        await app.StartAsync();
        return new RunningService(directory, service, app, new Uri(app.Urls.First()));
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
        _app = ServiceHost.Build(new[] { Address.GetLeftPart(UriPartial.Authority) }, Service, Token);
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
