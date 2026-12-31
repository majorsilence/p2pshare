using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using MonoTorrent;
using P2PShare.Core;
using P2PShare.Core.Api;
using P2PShare.Core.Search;
using P2PShare.Service.Web;

namespace P2PShare.Service;

/// <summary>The service's activity log with a position for each line, so a client can ask for what is new.</summary>
internal sealed class ActivityLog
{
    private const int Capacity = 300;
    private readonly object _lock = new();
    private readonly List<ActivityEntry> _entries = new();
    private long _dropped;

    public void Add(ActivityEntry entry)
    {
        lock (_lock)
        {
            _entries.Add(entry);
            if (_entries.Count > Capacity)
            {
                _entries.RemoveAt(0);
                _dropped++;
            }
        }
    }

    /// <summary>The lines from position <paramref name="after"/> on (or the oldest still kept), and the position to ask from next time.</summary>
    public ActivityPage Page(long after)
    {
        lock (_lock)
        {
            var next = _dropped + _entries.Count;
            var start = (int)Math.Clamp(after - _dropped, 0, _entries.Count);
            return new ActivityPage(next, _entries.GetRange(start, _entries.Count - start));
        }
    }
}

/// <summary>
/// The service's HTTP API: what <see cref="RemoteClient"/> calls. Everything under /api needs the
/// token, and the token is the only thing that stands between the network and "share any file on
/// this machine", so nothing is served without it.
/// </summary>
internal static partial class ServiceApi
{
    public const int MaxTorrentFileBytes = 5 * 1024 * 1024;
    private const int MaxSearchLimit = 1000;

    [GeneratedRegex("^[0-9a-fA-F]{40}([0-9a-fA-F]{24})?$")]
    private static partial Regex InfoHashPattern();

    [GeneratedRegex("^[A-Za-z2-7]{32}$")]
    private static partial Regex Base32Pattern();

    public static bool TokenMatches(string? presented, string expected)
    {
        if (string.IsNullOrEmpty(presented)) return false;
        // Hashed first so the comparison takes the same time whatever the length of what was sent.
        return CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(presented)), SHA256.HashData(Encoding.UTF8.GetBytes(expected)));
    }

    /// <param name="web">
    /// The browser side (login, sessions, the interface's files), or null to serve nothing but /api
    /// and accept nothing but the token.
    /// </param>
    public static void Map(WebApplication app, P2PShareService service, string token, ActivityLog activity, WebAccess? web = null)
    {
        app.Use(async (context, next) =>
        {
            if (web is not null) WebAccess.ApplyCommonHeaders(context);

            if (!context.Request.Path.StartsWithSegments("/api"))
            {
                // The narrow exception: the sign-in page, /auth and, once signed in, the interface's files.
                if (web is null || !await web.TryHandleAsync(context))
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            // Two ways in: the service's token in a header (the window, scripts), which is never sent
            // by a browser by itself; or a session cookie from signing in, which is, and so also
            // has to prove a change came from the page (see WebAccess.AuthorizeApi).
            var header = context.Request.Headers.Authorization.ToString();
            if (header.Length > 0)
            {
                var presented = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header[7..].Trim() : null;
                if (TokenMatches(presented, token))
                {
                    await next();
                    return;
                }
            }
            else if (web is not null)
            {
                switch (web.AuthorizeApi(context))
                {
                    case ApiAccess.Granted:
                        await next();
                        return;
                    case ApiAccess.ForgedRequest:
                        context.Response.StatusCode = StatusCodes.Status403Forbidden;
                        await context.Response.WriteAsJsonAsync(new ApiError("That request did not come from the page."), ApiJson.Options);
                        return;
                }
            }

            await Task.Delay(250); // a guess costs a quarter of a second
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsJsonAsync(
                new ApiError(web is null ? "A valid token is needed." : "Sign in, or send a valid token."), ApiJson.Options);
        });

        var api = app.MapGroup("/api");

        api.MapGet("overview", () => new Overview(service.GetStatus(), service.Engine.GetSnapshots()));

        api.MapGet("mesh", () => Results.Json(service.Crawler.GetMesh(), ApiJson.Options));

        api.MapGet("activity", (long? after) => activity.Page(after ?? 0));

        api.MapGet("search", async (string? q, int? limit, string? category, bool? hideAdult, string? sort, bool? desc, bool? openOnly) =>
        {
            ContentCategory? chosen = Enum.TryParse<ContentCategory>(category, out var c) && Enum.IsDefined(c) ? c : null;
            var order = Enum.TryParse<SearchSort>(sort, out var s) && Enum.IsDefined(s) ? s : SearchSort.Default;
            var query = q ?? "";
            if (query.Length > 200) return Bad("That search is too long.");

            var found = await Task.Run(() => service.Index.Search(
                query, Math.Clamp(limit ?? 200, 1, MaxSearchLimit), chosen, hideAdult ?? false, order, desc ?? true, openOnly ?? false));
            return Results.Json(found, ApiJson.Options);
        });

        api.MapGet("index/{hash}/files", async (string hash) =>
            InfoHashPattern().IsMatch(hash)
                ? Results.Json(await Task.Run(() => service.Index.GetFiles(hash)), ApiJson.Options)
                : Bad("That is not an info-hash."));

        // Magnet links and info-hashes only. A path would be read on this machine, and a remote
        // caller has no business probing which files exist here; .torrent files are uploaded below.
        api.MapPost("downloads", async (DownloadRequest request) =>
        {
            var input = request.Input?.Trim().Trim('"').Trim() ?? "";
            var isMagnetOrHash = input.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase)
                                 || Regex.IsMatch(input, "^[0-9a-fA-F]{40}$") || Base32Pattern().IsMatch(input);
            if (!isMagnetOrHash) return Bad("Send a magnet link or an info-hash. A .torrent file is uploaded, not named.");

            try { return Results.Json(await service.AddDownloadAsync(input), ApiJson.Options); }
            catch (ArgumentException ex) { return Bad(ex.Message); }
        });

        api.MapPost("downloads/torrent", async (HttpRequest request) =>
        {
            if (request.ContentLength > MaxTorrentFileBytes) return Bad("That file is too large to be a .torrent file.", StatusCodes.Status413PayloadTooLarge);

            using var body = new MemoryStream();
            var buffer = new byte[16 * 1024];
            int read;
            while ((read = await request.Body.ReadAsync(buffer)) > 0)
            {
                if (body.Length + read > MaxTorrentFileBytes) return Bad("That file is too large to be a .torrent file.", StatusCodes.Status413PayloadTooLarge);
                body.Write(buffer, 0, read);
            }

            try { _ = Torrent.Load(body.ToArray()); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return Bad("That is not a valid .torrent file.");
            }

            try { return Results.Json(await service.AddTorrentAsync(body.ToArray()), ApiJson.Options); }
            catch (ArgumentException ex) { return Bad(ex.Message); }
        });

        api.MapPost("shares", async (ShareRequest request) =>
        {
            var path = request.Path?.Trim() ?? "";
            if (!Path.IsPathFullyQualified(path)) return Bad("Give the full path of the file or folder, as the service's machine writes it.");
            if (!File.Exists(path) && !Directory.Exists(path)) return Bad("There is no such file or folder on the machine running the service.");

            return Results.Json(new ShareReply(await service.AddSharedPathAsync(path)), ApiJson.Options);
        });

        api.MapPost("transfers/{hash}/pause", async (string hash) =>
        {
            if (!InfoHashPattern().IsMatch(hash)) return Bad("That is not an info-hash.");
            await service.Engine.PauseAsync(hash);
            return Results.NoContent();
        });

        api.MapPost("transfers/{hash}/resume", async (string hash) =>
        {
            if (!InfoHashPattern().IsMatch(hash)) return Bad("That is not an info-hash.");
            await service.Engine.ResumeAsync(hash);
            return Results.NoContent();
        });

        api.MapDelete("transfers/{hash}", async (string hash) =>
        {
            if (!InfoHashPattern().IsMatch(hash)) return Bad("That is not an info-hash.");
            await service.RemoveTransferAsync(hash);
            return Results.NoContent();
        });

        api.MapGet("transfers/{hash}/magnet", (string hash) =>
            InfoHashPattern().IsMatch(hash)
                ? Results.Json(new MagnetReply(service.Engine.GetMagnetLink(hash)), ApiJson.Options)
                : Bad("That is not an info-hash."));

        api.MapPost("index/prune", async () => Results.Json(await service.PruneIndexAsync(), ApiJson.Options));

        api.MapPost("index/compact", async () =>
        {
            var (before, after) = await service.CompactIndexAsync();
            return Results.Json(new CompactReply(before, after), ApiJson.Options);
        });

        api.MapGet("settings", () => Results.Json(ServiceSettings.From(service.Settings), ApiJson.Options));

        api.MapPut("settings", (ServiceSettings update) =>
        {
            try { update.ApplyTo(service.Settings); }
            catch (ArgumentException ex) { return Bad(ex.Message); }

            service.Settings.Save();
            return Results.Json(ServiceSettings.From(service.Settings), ApiJson.Options);
        });
    }

    private static IResult Bad(string message, int status = StatusCodes.Status400BadRequest) =>
        Results.Json(new ApiError(message), ApiJson.Options, statusCode: status);
}
