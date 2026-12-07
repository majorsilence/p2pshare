using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using P2PShare.Core;
using P2PShare.Core.Api;
using P2PShare.Service.Web;

namespace P2PShare.Service;

/// <summary>Builds the web host around a running <see cref="P2PShareService"/>. Tests use it with their own service and port.</summary>
internal static class ServiceHost
{
    /// <param name="web">Browser logins and the web interface, or null for the API with the token alone.</param>
    public static WebApplication Build(
        string[] urls, P2PShareService service, string token, WebAccessOptions? web = null, Action<IServiceProvider>? onStarted = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ApplicationName = "P2PShare.Service" });
        builder.WebHost.UseUrls(urls);
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            // The largest thing a client sends is a .torrent file.
            kestrel.Limits.MaxRequestBodySize = ServiceApi.MaxTorrentFileBytes + 64 * 1024;
        });

        // A window connected to the service polls it every second; a log line for each request
        // would bury everything else in the journal.
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);

        // Run as a systemd or Windows service when started by one; both are no-ops from a console.
        builder.Host.UseSystemd();
        builder.Host.UseWindowsService(options => options.ServiceName = "P2PShare");

        if (web is not null)
        {
            // Behind a reverse proxy the client's address and the page's real host come in X-Forwarded-*
            // headers; they are believed only from a proxy on this machine (the default) or one the
            // owner named, so a direct caller can't claim to be someone else to dodge the login limits.
            builder.Services.Configure<ForwardedHeadersOptions>(options =>
            {
                options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
                options.ForwardLimit = 1;
                foreach (var proxy in web.TrustedProxies) options.KnownProxies.Add(proxy);
            });
        }

        var app = builder.Build();
        if (web is not null) app.UseForwardedHeaders();

        // Server errors are logged in full and answered with a plain message: details of the
        // machine are not for a client.
        app.UseExceptionHandler(handler => handler.Run(async context =>
        {
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            await context.Response.WriteAsJsonAsync(new ApiError("The service hit a problem; its log has the details."), ApiJson.Options);
        }));

        var activity = new ActivityLog();
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("P2PShare");
        service.SubscribeToActivity(entry =>
        {
            activity.Add(entry);
            // One "Indexed ..." line per torrent is over a thousand an hour; clients still get them
            // from the activity log, but the system log only has them when debugging is asked for.
            var level = entry.Message.StartsWith("Indexed \"", StringComparison.Ordinal) ? LogLevel.Debug : LogLevel.Information;
            logger.Log(level, "{Message}", entry.Message);
        });

        WebAccess? access = web is null ? null : new WebAccess(web, logger);
        ServiceApi.Map(app, service, token, activity, access);
        if (access is not null) app.Lifetime.ApplicationStarted.Register(access.LogStartup);

        if (onStarted is not null)
            app.Lifetime.ApplicationStarted.Register(() => onStarted(app.Services));
        return app;
    }
}
