using Microsoft.AspNetCore.Server.Kestrel.Core;
using P2PShare.Core;
using P2PShare.Core.Api;

namespace P2PShare.Service;

/// <summary>Builds the web host around a running <see cref="P2PShareService"/>. Tests use it with their own service and port.</summary>
internal static class ServiceHost
{
    public static WebApplication Build(string[] urls, P2PShareService service, string token, Action<IServiceProvider>? onStarted = null)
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

        var app = builder.Build();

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

        ServiceApi.Map(app, service, token, activity);

        if (onStarted is not null)
            app.Lifetime.ApplicationStarted.Register(() => onStarted(app.Services));
        return app;
    }
}
