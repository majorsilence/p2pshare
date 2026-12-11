using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;
using P2PShare.Core.Api;

namespace P2PShare.Service.Web;

/// <summary>What the web side of the service needs to be made: who may log in and where the interface's files are.</summary>
internal sealed class WebAccessOptions
{
    public required UserStore Users { get; init; }

    /// <summary>The folder holding the web interface's files, or null when there isn't one. Only a logged-in browser is given anything from it.</summary>
    public string? WebRoot { get; init; }

    /// <summary>Reverse proxies whose X-Forwarded-* headers are believed, besides ones on this machine.</summary>
    public IReadOnlyList<IPAddress> TrustedProxies { get; init; } = Array.Empty<IPAddress>();

    public TimeProvider Clock { get; init; } = TimeProvider.System;

    public SessionStore? Sessions { get; init; }

    /// <summary>Where sessions are kept between runs, when <see cref="Sessions"/> isn't given; null keeps them in memory only.</summary>
    public string? SessionFile { get; init; }

    public LoginThrottle? Throttle { get; init; }
}

internal enum ApiAccess
{
    Granted,
    NoCredentials,

    /// <summary>A session cookie came with a change that its own page didn't ask for (wrong CSRF secret or another site's Origin).</summary>
    ForgedRequest,
}

/// <summary>
/// The browser side of the service: a login page, sessions behind a cookie, and the web interface's
/// files for browsers that are logged in. This is the one deliberate exception to "nothing is served
/// outside /api", and a narrow one: before login only the sign-in page and its two small assets
/// exist, and they say nothing about the engine. Everything else answers 404 (a browser asking for a
/// page is sent to the sign-in page).
/// </summary>
internal sealed class WebAccess
{
    public const string CookieName = "p2pshare_session";
    public const string CsrfHeader = WebHeaders.Csrf;
    public const string LoginPath = "/login";

    private const int MaxLoginBodyBytes = 4096;

    /// <summary>The sign-in page may load its own two files and talk to its own origin, nothing else.</summary>
    public const string LoginContentSecurityPolicy =
        "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self'; connect-src 'self'; " +
        "form-action 'self'; base-uri 'none'; frame-ancestors 'none'";

    /// <summary>
    /// For the interface itself: WebAssembly needs 'wasm-unsafe-eval', the UI toolkit sets inline styles,
    /// and it loads its own two browser scripts (accessibility, inserted text) from data: URLs, hence
    /// data: in script-src. That page puts no text into the DOM as markup; the sign-in page is stricter.
    /// </summary>
    public const string AppContentSecurityPolicy =
        "default-src 'self'; script-src 'self' 'wasm-unsafe-eval' data:; style-src 'self' 'unsafe-inline'; " +
        "img-src 'self' data: blob:; font-src 'self' data:; connect-src 'self'; worker-src 'self' blob:; " +
        "form-action 'none'; base-uri 'self'; frame-ancestors 'none'";

    private static readonly FileExtensionContentTypeProvider ContentTypes = MakeContentTypes();

    private static readonly Dictionary<string, (string Resource, string ContentType)> Assets = new(StringComparer.Ordinal)
    {
        ["/login"] = ("login.html", "text/html; charset=utf-8"),
        ["/login.css"] = ("login.css", "text/css; charset=utf-8"),
        ["/login.js"] = ("login.js", "text/javascript; charset=utf-8"),
        ["/icon.svg"] = ("p2pshare.svg", "image/svg+xml"),
    };

    private readonly WebAccessOptions _options;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _hashing = new(Math.Max(2, Environment.ProcessorCount / 2));

    // Held while a password changes from the page, and by a request whose session's stamp no longer
    // matches, so the browser that made the change isn't caught between the new password and its new stamp.
    private readonly object _credentialChange = new();
    private PhysicalFileProvider? _files;

    public WebAccess(WebAccessOptions options, ILogger logger)
    {
        _options = options;
        _logger = logger;
        Sessions = options.Sessions ?? new SessionStore(
            options.Clock, file: options.SessionFile, log: message => logger.LogWarning("{Message}", message));
        Throttle = options.Throttle ?? new LoginThrottle(options.Clock);
    }

    public UserStore Users => _options.Users;

    public SessionStore Sessions { get; }

    public LoginThrottle Throttle { get; }

    public IReadOnlyList<IPAddress> TrustedProxies => _options.TrustedProxies;

    /// <summary>What to tell the owner at start-up about how a browser gets in.</summary>
    public void LogStartup()
    {
        if (Users.Count == 0)
        {
            _logger.LogWarning(
                "The web interface has no users yet, so no browser can log in. Create one with: P2PShare.Service --add-user NAME");
        }
        else
        {
            _logger.LogInformation("The web interface accepts {Count} user(s). Browsers sign in at /login.", Users.Count);
        }

        if (_options.WebRoot is null || !Directory.Exists(_options.WebRoot))
            _logger.LogWarning("No web interface files were found{Where}; a signed-in browser is told so.", _options.WebRoot is null ? "" : $" in {_options.WebRoot}");
    }

    // ---- what every response carries ----------------------------------------------------

    public static void ApplyCommonHeaders(HttpContext context)
    {
        var headers = context.Response.Headers;
        headers["X-Content-Type-Options"] = "nosniff";
        headers["Referrer-Policy"] = "no-referrer";
        headers["X-Frame-Options"] = "DENY";
        headers["Cross-Origin-Resource-Policy"] = "same-origin";
        headers["Cross-Origin-Opener-Policy"] = "same-origin";
        // Answers from here are for one logged-in browser; nothing in between may keep them.
        if (context.Request.Path.StartsWithSegments("/api") || context.Request.Path.StartsWithSegments("/auth"))
            headers.CacheControl = "no-store";
    }

    // ---- /api access by cookie ----------------------------------------------------------

    /// <summary>Whether the request carries a session cookie that may use the API, and for changes, proves it came from the page itself.</summary>
    public ApiAccess AuthorizeApi(HttpContext context)
    {
        var session = Authenticate(context);
        if (session is null) return ApiAccess.NoCredentials;

        var method = context.Request.Method;
        if (HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method)) return ApiAccess.Granted;

        var presented = context.Request.Headers[CsrfHeader].ToString();
        if (!OriginAllowed(context.Request) || !Equal(presented, session.Csrf)) return ApiAccess.ForgedRequest;
        return ApiAccess.Granted;
    }

    private WebSession? Authenticate(HttpContext context)
    {
        var token = context.Request.Cookies[CookieName];
        var session = Sessions.Validate(token);
        if (session is null) return null;

        // Removing a user, or giving them a new password (from the page, or with --set-password beside the
        // running service), ends what they have open: the stamp the session was made with no longer matches.
        if (string.Equals(Users.Stamp(session.User), session.Stamp, StringComparison.Ordinal)) return session;
        lock (_credentialChange)
        {
            session = Sessions.Validate(token);
            if (session is null) return null;
            if (string.Equals(Users.Stamp(session.User), session.Stamp, StringComparison.Ordinal)) return session;
            Sessions.Revoke(token);
            return null;
        }
    }

    // ---- everything outside /api --------------------------------------------------------

    /// <summary>Answers a request that is not for /api, or returns false when there is nothing to say (the caller then sends 404).</summary>
    public async Task<bool> TryHandleAsync(HttpContext context)
    {
        var path = context.Request.Path.Value ?? "/";
        var method = context.Request.Method;

        switch (path)
        {
            case "/auth/login":
                await LoginAsync(context);
                return true;
            case "/auth/session":
                if (!HttpMethods.IsGet(method)) return Refuse(context, "GET");
                await SessionAsync(context);
                return true;
            case "/auth/logout":
                await LogoutAsync(context);
                return true;
            case "/auth/password":
                await ChangePasswordAsync(context);
                return true;
        }

        if (!HttpMethods.IsGet(method) && !HttpMethods.IsHead(method)) return false;

        if (Assets.TryGetValue(path, out var asset))
        {
            // A browser that is already signed in has no use for the sign-in page.
            if (path == LoginPath && Authenticate(context) is not null)
            {
                context.Response.Redirect("/");
                return true;
            }
            await SendEmbeddedAsync(context, asset.Resource, asset.ContentType);
            return true;
        }

        return await ServeInterfaceAsync(context, path);
    }

    private static bool Refuse(HttpContext context, string allowed)
    {
        context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
        context.Response.Headers.Allow = allowed;
        return true;
    }

    // ---- login, session, logout ---------------------------------------------------------

    private async Task LoginAsync(HttpContext context)
    {
        var request = context.Request;
        if (!HttpMethods.IsPost(request.Method))
        {
            Refuse(context, "POST");
            return;
        }
        if (!OriginAllowed(request))
        {
            await ErrorAsync(context, StatusCodes.Status403Forbidden, "This request did not come from the sign-in page.");
            return;
        }
        if (!request.HasJsonContentType())
        {
            await ErrorAsync(context, StatusCodes.Status415UnsupportedMediaType, "Send the login as JSON.");
            return;
        }

        LoginRequest? body;
        try
        {
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = MaxLoginBodyBytes;
            body = await request.ReadFromJsonAsync<LoginRequest>(ApiJson.Options, context.RequestAborted);
        }
        catch (BadHttpRequestException ex)
        {
            await ErrorAsync(context, ex.StatusCode, "That login is too large.");
            return;
        }
        catch (JsonException)
        {
            await ErrorAsync(context, StatusCodes.Status400BadRequest, "That is not a login.");
            return;
        }
        if (body is null)
        {
            await ErrorAsync(context, StatusCodes.Status400BadRequest, "That is not a login.");
            return;
        }

        var user = UserStore.Normalize(body.Username);
        var password = body.Password ?? "";
        var address = context.Connection.RemoteIpAddress;

        if (Throttle.RetryAfter(address, user) is { } wait)
        {
            _logger.LogDebug("Login for {User} from {Address} refused while locked out.", Safe(user), address);
            context.Response.Headers.RetryAfter = ((int)Math.Ceiling(wait.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
            await ErrorAsync(context, StatusCodes.Status429TooManyRequests,
                $"Too many failed logins. Try again in {Math.Max(1, (int)Math.Ceiling(wait.TotalMinutes))} minute(s).");
            return;
        }

        // Nobody can start more checks than the machine can run at once, and none for a request that was dropped.
        bool good;
        await _hashing.WaitAsync(context.RequestAborted);
        try
        {
            good = password.Length <= UserStore.MaxPasswordLength
                   && await Task.Run(() => Users.Verify(user, password), context.RequestAborted);
        }
        finally
        {
            _hashing.Release();
        }

        if (!good)
        {
            Throttle.Failed(address, user);
            _logger.LogWarning("Failed web login for {User} from {Address}.", Safe(user), address);
            if (Throttle.RetryAfter(address, user) is not null)
                _logger.LogWarning("Web logins for {User} from {Address} are locked for a while after repeated failures.", Safe(user), address);
            await ErrorAsync(context, StatusCodes.Status401Unauthorized, "Wrong user name or password.");
            return;
        }

        Throttle.Succeeded(user);
        // Null if the user was removed this very moment: the session then ends at its first use.
        var (token, session) = Sessions.Create(user, Users.Stamp(user) ?? "");
        context.Response.Cookies.Append(CookieName, token, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Path = "/",
            Secure = CookieShouldBeSecure(request),
            MaxAge = Sessions.Absolute,
            IsEssential = true,
        });
        _logger.LogInformation("{User} signed in to the web interface from {Address}.", Safe(user), address);
        await context.Response.WriteAsJsonAsync(new SessionInfo(session.User, session.Csrf), ApiJson.Options);
    }

    private async Task SessionAsync(HttpContext context)
    {
        if (Authenticate(context) is not { } session)
        {
            await ErrorAsync(context, StatusCodes.Status401Unauthorized, "Not signed in.");
            return;
        }
        await context.Response.WriteAsJsonAsync(new SessionInfo(session.User, session.Csrf), ApiJson.Options);
    }

    private async Task LogoutAsync(HttpContext context)
    {
        if (!HttpMethods.IsPost(context.Request.Method))
        {
            Refuse(context, "POST");
            return;
        }

        if (!OriginAllowed(context.Request))
        {
            await ErrorAsync(context, StatusCodes.Status403Forbidden, "This request did not come from the page.");
            return;
        }

        // Only a request that carries the session may clear the cookie: another site's form post arrives
        // without it (SameSite=Strict), and answering that with a deletion would sign the user out.
        if (Authenticate(context) is { } session)
        {
            if (!Equal(context.Request.Headers[CsrfHeader].ToString(), session.Csrf))
            {
                await ErrorAsync(context, StatusCodes.Status403Forbidden, "This request did not come from the page.");
                return;
            }
            Sessions.Revoke(context.Request.Cookies[CookieName]);
            _logger.LogInformation("{User} signed out of the web interface.", Safe(session.User));
            context.Response.Cookies.Delete(CookieName, new CookieOptions { Path = "/", SameSite = SameSiteMode.Strict, HttpOnly = true });
        }

        context.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    /// <summary>
    /// A signed-in browser changes its own password. Asks for the current one (a wrong one counts as a
    /// failed login, so the lock-out covers guessing here too), and signs out the user's other sessions;
    /// the browser that asked stays signed in.
    /// </summary>
    private async Task ChangePasswordAsync(HttpContext context)
    {
        var request = context.Request;
        if (!HttpMethods.IsPost(request.Method))
        {
            Refuse(context, "POST");
            return;
        }

        var token = request.Cookies[CookieName];
        if (Authenticate(context) is not { } session)
        {
            await ErrorAsync(context, StatusCodes.Status401Unauthorized, "Not signed in.");
            return;
        }
        if (!OriginAllowed(request) || !Equal(request.Headers[CsrfHeader].ToString(), session.Csrf))
        {
            await ErrorAsync(context, StatusCodes.Status403Forbidden, "This request did not come from the page.");
            return;
        }
        if (!request.HasJsonContentType())
        {
            await ErrorAsync(context, StatusCodes.Status415UnsupportedMediaType, "Send the passwords as JSON.");
            return;
        }

        PasswordChangeRequest? body;
        try
        {
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = MaxLoginBodyBytes;
            body = await request.ReadFromJsonAsync<PasswordChangeRequest>(ApiJson.Options, context.RequestAborted);
        }
        catch (BadHttpRequestException ex)
        {
            await ErrorAsync(context, ex.StatusCode, "That request is too large.");
            return;
        }
        catch (JsonException)
        {
            body = null;
        }
        if (body is null)
        {
            await ErrorAsync(context, StatusCodes.Status400BadRequest, "That is not a password change.");
            return;
        }

        var user = session.User;
        var current = body.Current ?? "";
        var replacement = body.New ?? "";
        // Checked first: they cost nothing and say nothing about the current password.
        if (UserStore.CheckPassword(replacement, user) is { } problem)
        {
            await ErrorAsync(context, StatusCodes.Status400BadRequest, problem);
            return;
        }
        if (string.Equals(current, replacement, StringComparison.Ordinal))
        {
            await ErrorAsync(context, StatusCodes.Status400BadRequest, "That is the password you have now. Choose a new one.");
            return;
        }

        var address = context.Connection.RemoteIpAddress;
        if (Throttle.RetryAfter(address, user) is { } wait)
        {
            context.Response.Headers.RetryAfter = ((int)Math.Ceiling(wait.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
            await ErrorAsync(context, StatusCodes.Status429TooManyRequests,
                $"Too many wrong passwords. Try again in {Math.Max(1, (int)Math.Ceiling(wait.TotalMinutes))} minute(s).");
            return;
        }

        int ended;
        await _hashing.WaitAsync(context.RequestAborted);
        try
        {
            var good = current.Length <= UserStore.MaxPasswordLength
                       && await Task.Run(() => Users.Verify(user, current), context.RequestAborted);
            if (!good)
            {
                Throttle.Failed(address, user);
                _logger.LogWarning("Wrong current password from a session of {User} at {Address}, changing the password.", Safe(user), address);
                if (Throttle.RetryAfter(address, user) is not null)
                    _logger.LogWarning("Web logins for {User} from {Address} are locked for a while after repeated failures.", Safe(user), address);
                await ErrorAsync(context, StatusCodes.Status403Forbidden, "The current password is not right.");
                return;
            }
            Throttle.Succeeded(user);

            // Not cancelled with the request: once the new password is being written, it is finished.
            ended = await Task.Run(() =>
            {
                lock (_credentialChange)
                {
                    Users.SetPassword(user, replacement);
                    Sessions.Restamp(token, Users.Stamp(user) ?? "");
                    return Sessions.RevokeUser(user, keepToken: token);
                }
            });
        }
        catch (ArgumentException ex)
        {
            // The user was removed meanwhile; their session ends with them.
            await ErrorAsync(context, StatusCodes.Status409Conflict, ex.Message);
            return;
        }
        finally
        {
            _hashing.Release();
        }

        _logger.LogInformation("{User} changed their web password from {Address}; {Count} other session(s) signed out.", Safe(user), address, ended);
        context.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    private static async Task ErrorAsync(HttpContext context, int status, string message)
    {
        context.Response.StatusCode = status;
        await context.Response.WriteAsJsonAsync(new ApiError(message), ApiJson.Options);
    }

    // ---- the interface's own files, for a signed-in browser -----------------------------

    private async Task<bool> ServeInterfaceAsync(HttpContext context, string path)
    {
        var session = Authenticate(context);
        if (session is null)
        {
            // A browser asking for a page is sent to sign in; anything else is told nothing exists.
            if (HttpMethods.IsGet(context.Request.Method) && context.Request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase))
            {
                context.Response.Redirect(LoginPath);
                return true;
            }
            return false;
        }

        var relative = path.EndsWith('/') ? path + "index.html" : path;
        var provider = FileProvider();
        if (provider is null)
        {
            if (path != "/") return false;
            await SendNotInstalledAsync(context, session.User);
            return true;
        }

        if (!IsSafeSubpath(relative)) return false;
        var file = provider.GetFileInfo(relative);
        if (!file.Exists || file.IsDirectory) return false;
        if (!ContentTypes.TryGetContentType(relative, out var contentType)) return false;

        // A file compressed ahead of time (the WebAssembly build makes .br and .gz of everything) is
        // sent as it is, if the browser said it can read it.
        var accepted = context.Request.Headers.AcceptEncoding.ToString();
        string? encoding = null;
        foreach (var candidate in new[] { ("br", ".br"), ("gzip", ".gz") })
        {
            if (!accepted.Contains(candidate.Item1, StringComparison.OrdinalIgnoreCase)) continue;
            var compressed = provider.GetFileInfo(relative + candidate.Item2);
            if (!compressed.Exists || compressed.IsDirectory) continue;
            file = compressed;
            encoding = candidate.Item1;
            break;
        }

        await SendFileAsync(context, file, contentType, encoding);
        return true;
    }

    private PhysicalFileProvider? FileProvider()
    {
        var root = _options.WebRoot;
        if (root is null || !Directory.Exists(root))
        {
            _files = null;
            return null;
        }
        // The default exclusions keep hidden, system and dot-prefixed files out of reach.
        return _files ??= new PhysicalFileProvider(Path.GetFullPath(root));
    }

    /// <summary>A request path that stays inside the folder: no up-steps, no encoded or back slashes, no drive letters, no dot-files.</summary>
    internal static bool IsSafeSubpath(string path)
    {
        if (path.Length == 0 || path[0] != '/' || path.Length > 400) return false;
        if (path.Any(c => c is '\\' or ':' or '%' or '\0' || char.IsControl(c))) return false;
        return path.Split('/', StringSplitOptions.RemoveEmptyEntries).All(segment => !segment.StartsWith('.'));
    }

    private static async Task SendFileAsync(HttpContext context, IFileInfo file, string contentType, string? encoding)
    {
        var response = context.Response;
        var etag = $"\"{file.LastModified.UtcTicks:x}-{file.Length:x}{(encoding is null ? "" : "-" + encoding)}\"";
        response.Headers.ETag = etag;
        // Not for shared caches; the browser may keep it but asks again each time (cheap: ETag).
        response.Headers.CacheControl = "private, no-cache";
        response.Headers.Vary = "Accept-Encoding";
        response.Headers.ContentSecurityPolicy = AppContentSecurityPolicy;
        response.ContentType = contentType;
        if (encoding is not null) response.Headers.ContentEncoding = encoding;

        if (context.Request.Headers.IfNoneMatch.Contains(etag))
        {
            response.StatusCode = StatusCodes.Status304NotModified;
            return;
        }

        response.ContentLength = file.Length;
        if (HttpMethods.IsHead(context.Request.Method)) return;
        await response.SendFileAsync(file, context.RequestAborted);
    }

    private static async Task SendNotInstalledAsync(HttpContext context, string user)
    {
        var page = "<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\">" +
                   "<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\"><title>P2PShare</title></head>" +
                   $"<body style=\"font-family:system-ui,sans-serif;max-width:32rem;margin:3rem auto;padding:0 1rem\"><h1>P2PShare</h1>" +
                   $"<p>You are signed in as {System.Net.WebUtility.HtmlEncode(user)}, but this service has no web interface installed " +
                   "(its <code>web</code> folder is missing).</p></body></html>";
        var bytes = Encoding.UTF8.GetBytes(page);
        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.ContentSecurityPolicy = LoginContentSecurityPolicy;
        context.Response.ContentLength = bytes.Length;
        if (!HttpMethods.IsHead(context.Request.Method)) await context.Response.Body.WriteAsync(bytes, context.RequestAborted);
    }

    private static async Task SendEmbeddedAsync(HttpContext context, string resource, string contentType)
    {
        var bytes = EmbeddedBytes(resource);
        context.Response.ContentType = contentType;
        context.Response.Headers.CacheControl = "no-cache";
        context.Response.Headers.ContentSecurityPolicy = LoginContentSecurityPolicy;
        context.Response.ContentLength = bytes.Length;
        if (!HttpMethods.IsHead(context.Request.Method)) await context.Response.Body.WriteAsync(bytes, context.RequestAborted);
    }

    private static readonly Dictionary<string, byte[]> EmbeddedCache = new();

    private static byte[] EmbeddedBytes(string resource)
    {
        lock (EmbeddedCache)
        {
            if (EmbeddedCache.TryGetValue(resource, out var cached)) return cached;
            using var stream = typeof(WebAccess).Assembly.GetManifestResourceStream("P2PShare.Service.Web." + resource)
                               ?? throw new InvalidOperationException($"The embedded file {resource} is missing.");
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            return EmbeddedCache[resource] = copy.ToArray();
        }
    }

    // ---- small checks -------------------------------------------------------------------

    /// <summary>
    /// A browser says where a request came from in Origin (always on a POST). When it says, it must be
    /// this site; when it doesn't, Sec-Fetch-Site must not say it came from another one.
    /// </summary>
    internal static bool OriginAllowed(HttpRequest request)
    {
        var origin = request.Headers.Origin.ToString();
        if (origin.Length == 0)
        {
            var site = request.Headers["Sec-Fetch-Site"].ToString();
            return site is "" or "same-origin" or "none";
        }

        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return false;
        var host = request.Host;
        var hostPort = host.Port ?? (uri.Scheme == "https" ? 443 : 80);
        return string.Equals(uri.Host, host.Host, StringComparison.OrdinalIgnoreCase) && uri.Port == hostPort;
    }

    /// <summary>
    /// Secure unless the browser is on this very machine (a loopback address or localhost), where
    /// plain http is all there can be and Safari refuses a Secure cookie over it.
    /// </summary>
    private static bool CookieShouldBeSecure(HttpRequest request)
    {
        var host = request.Host.Host;
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return false;
        return !(IPAddress.TryParse(host.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip));
    }

    private static bool Equal(string presented, string expected) =>
        presented.Length > 0
        && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(presented), Encoding.UTF8.GetBytes(expected));

    /// <summary>A name for the log: only what a user name can contain, so nobody can write lines into it.</summary>
    private static string Safe(string user) =>
        UserStore.IsValidName(user) ? user : "(invalid name)";

    /// <summary>
    /// Only what a web interface is made of. The stock table also knows .exe, .zip and the like; a
    /// stray one of those in the folder should be a 404, not a download.
    /// </summary>
    private static FileExtensionContentTypeProvider MakeContentTypes()
    {
        var provider = new FileExtensionContentTypeProvider();
        provider.Mappings.Clear();
        foreach (var (extension, type) in new[]
        {
            (".html", "text/html"), (".htm", "text/html"), (".css", "text/css"),
            (".js", "text/javascript"), (".mjs", "text/javascript"), (".json", "application/json"),
            (".map", "application/json"), (".txt", "text/plain"), (".webmanifest", "application/manifest+json"),
            (".wasm", "application/wasm"), (".dll", "application/octet-stream"), (".dat", "application/octet-stream"),
            (".blat", "application/octet-stream"),
            (".svg", "image/svg+xml"), (".png", "image/png"), (".jpg", "image/jpeg"), (".jpeg", "image/jpeg"),
            (".gif", "image/gif"), (".webp", "image/webp"), (".ico", "image/x-icon"),
            (".woff", "font/woff"), (".woff2", "font/woff2"), (".ttf", "font/ttf"), (".otf", "font/otf"),
        })
        {
            provider.Mappings[extension] = type;
        }
        return provider;
    }
}
