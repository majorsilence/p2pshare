using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using P2PShare.Core;
using P2PShare.Core.Api;
using P2PShare.Core.Settings;
using P2PShare.Service;
using P2PShare.Service.Web;

// The engine without a window: crawls the DHT, keeps the search index, runs downloads and shares,
// and offers all of it to P2PShare.Desktop (or anything else with the token) over HTTP.

ServiceOptions options;
try
{
    options = ServiceOptions.Parse(args, Environment.GetEnvironmentVariable);
}
catch (ArgumentException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 2;
}

var dataDirectory = AppSettings.DefaultAppDataDirectory();

// Managing the web logins touches nothing but users.json: no token, no instance lock, so it works
// while the service runs (which then picks the change up by itself).
if (options.User is { } userCommand)
    return UserCommands.Run(userCommand, new UserStore(dataDirectory), Console.Out, Console.Error, UserCommands.ConsoleReader(Console.Error));

string token;
try
{
    token = ServiceDiscovery.LoadOrCreateToken(dataDirectory);
}
catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
{
    Console.Error.WriteLine($"Can't set up the token: {ex.Message}");
    return 2;
}

if (options.PrintToken)
{
    Console.WriteLine(token);
    return 0;
}

// One engine per data folder: a window already running here, or a second service, would fight
// this one over the database and the ports.
using var instanceLock = InstanceLock.TryAcquire(dataDirectory);
if (instanceLock is null)
{
    Console.Error.WriteLine($"Another P2PShare is already using {dataDirectory}. Stop it first, or set P2PSHARE_HOME to use another folder.");
    return 3;
}

await using var service = new P2PShareService(AppSettings.Load(dataDirectory));
var web = options.NoWeb
    ? null
    : new WebAccessOptions
    {
        Users = new UserStore(dataDirectory),
        // Kept in the data folder, so a restart or an upgrade doesn't sign every browser out.
        SessionFile = Path.Combine(dataDirectory, SessionStore.FileName),
        WebRoot = options.WebRoot ?? Path.Combine(AppContext.BaseDirectory, "web"),
        TrustedProxies = options.TrustedProxies ?? Array.Empty<System.Net.IPAddress>(),
    };
var app = ServiceHost.Build(options.Urls, service, token, web, services =>
{
    // Written once the port is really open, with the address that was actually bound.
    var address = services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses.FirstOrDefault();
    if (address is not null) ServiceDiscovery.WriteMarker(dataDirectory, address.Replace("[::]", "127.0.0.1").Replace("0.0.0.0", "127.0.0.1"));
});

try
{
    // The API is up straight away; resuming shares (which hashes files) carries on behind it.
    _ = service.StartAsync();
    await app.RunAsync();
    return 0;
}
finally
{
    ServiceDiscovery.RemoveMarker(dataDirectory);
}

// Lets the tests start the host in-process.
public partial class Program;
