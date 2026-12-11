using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using P2PShare.Core.Api;
using P2PShare.Service.Web;

namespace P2PShare.Service.Tests;

/// <summary>
/// A browser logging in to a real service over loopback: who is let in, what a signed-in browser may
/// do and what it is shown, and that nothing at all is served to one that is not signed in.
/// </summary>
public partial class WebAccessTests
{
    private const string Password = "correct horse battery";

    /// <summary>Stands in for a browser: keeps the session cookie by hand, so each test says exactly what it sends.</summary>
    private sealed class Browser : IDisposable
    {
        public readonly HttpClient Http;
        public string? Cookie;
        public string? Csrf;
        public string? LastSetCookie;

        public Browser(Uri address) =>
            Http = new HttpClient(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false }) { BaseAddress = address };

        public async Task<HttpResponseMessage> LoginAsync(string user, string password, string? origin = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "auth/login") { Content = JsonContent.Create(new LoginRequest(user, password), options: ApiJson.Options) };
            if (origin is not null) request.Headers.Add("Origin", origin);
            var response = await Http.SendAsync(request);
            if (response.Headers.TryGetValues("Set-Cookie", out var cookies))
            {
                LastSetCookie = cookies.First();
                Cookie = LastSetCookie.Split(';')[0];
            }
            if (response.IsSuccessStatusCode) Csrf = (await response.Content.ReadFromJsonAsync<SessionInfo>(ApiJson.Options))!.Csrf;
            return response;
        }

        public Task<HttpResponseMessage> SendAsync(
            HttpMethod method, string path, bool withCookie = true, bool withCsrf = true, string? origin = null, string? accept = null)
        {
            var request = new HttpRequestMessage(method, path);
            if (withCookie && Cookie is not null) request.Headers.Add("Cookie", Cookie);
            if (withCsrf && Csrf is not null) request.Headers.Add(WebAccess.CsrfHeader, Csrf);
            if (origin is not null) request.Headers.Add("Origin", origin);
            if (accept is not null) request.Headers.Accept.ParseAdd(accept);
            return Http.SendAsync(request);
        }

        public void Dispose() => Http.Dispose();
    }

    private static async Task<(RunningService Host, Browser Browser)> StartAsync(bool addUser = true)
    {
        var host = await RunningService.StartAsync(web: true);
        if (addUser) host.Users.Add("alice", Password);
        return (host, new Browser(host.Address));
    }

    // ---- before login: nothing ------------------------------------------------------------

    [Fact]
    public async Task Without_logging_in_the_api_is_refused_and_the_interface_is_not_there()
    {
        var (host, browser) = await StartAsync();
        await using var _ = host;
        using var __ = browser;
        Directory.CreateDirectory(host.WebRoot);
        File.WriteAllText(Path.Combine(host.WebRoot, "index.html"), "<h1>the interface</h1>");

        foreach (var path in new[] { "api/overview", "api/settings", "api/search?q=a", "api/activity" })
            Assert.Equal(HttpStatusCode.Unauthorized, (await browser.SendAsync(HttpMethod.Get, path)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.SendAsync(HttpMethod.Post, "api/shares")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.SendAsync(HttpMethod.Delete, "api/transfers/" + new string('a', 40))).StatusCode);

        // A script asking for a file is told nothing is there; a browser asking for a page is sent to sign in.
        foreach (var path in new[] { "index.html", "x.js", "_framework/dotnet.js", "service-token", "users.json", "settings.json" })
            Assert.Equal(HttpStatusCode.NotFound, (await browser.SendAsync(HttpMethod.Get, path)).StatusCode);
        var page = await browser.SendAsync(HttpMethod.Get, "", accept: "text/html,application/xhtml+xml");
        Assert.Equal(HttpStatusCode.Redirect, page.StatusCode);
        Assert.Equal("/login", page.Headers.Location!.OriginalString);
        Assert.DoesNotContain("the interface", await page.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_sign_in_page_is_served_and_says_nothing_about_the_engine()
    {
        var (host, browser) = await StartAsync();
        await using var _ = host;
        using var __ = browser;
        host.Service.Index.UpsertResolved(new P2PShare.Core.Engine.FetchedMetadata(new string('a', 40), "a secret torrent name", 1, new[] { ("a.mkv", 1L) }));

        var page = await browser.SendAsync(HttpMethod.Get, "login");
        var html = await page.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("text/html", page.Content.Headers.ContentType!.MediaType);
        Assert.Contains("<form", html, StringComparison.Ordinal);
        Assert.Contains("type=\"password\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("secret torrent", html, StringComparison.Ordinal);
        Assert.False(page.Headers.Contains("Set-Cookie"));
        Assert.False(page.Headers.Contains("Server"));
        Assert.Contains("default-src 'none'", string.Join(";", page.Headers.GetValues("Content-Security-Policy")), StringComparison.Ordinal);
        Assert.Contains("frame-ancestors 'none'", string.Join(";", page.Headers.GetValues("Content-Security-Policy")), StringComparison.Ordinal);
        Assert.Equal("nosniff", page.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", page.Headers.GetValues("X-Frame-Options").Single());

        foreach (var asset in new[] { "login.css", "login.js", "icon.svg" })
        {
            var response = await browser.SendAsync(HttpMethod.Get, asset);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.NotEmpty(await response.Content.ReadAsByteArrayAsync());
        }
        // The script must not carry anything but the sign-in logic.
        var script = await (await browser.SendAsync(HttpMethod.Get, "login.js")).Content.ReadAsStringAsync();
        Assert.Contains("/auth/login", script, StringComparison.Ordinal);
        Assert.DoesNotContain("/api/", script, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_the_web_side_nothing_but_the_api_exists_as_before()
    {
        await using var host = await RunningService.StartAsync();
        using var browser = new Browser(host.Address);

        foreach (var path in new[] { "login", "login.js", "auth/session", "icon.svg", "" })
            Assert.Equal(HttpStatusCode.NotFound, (await browser.SendAsync(HttpMethod.Get, path)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.Http.PostAsync("auth/login", JsonContent.Create(new LoginRequest("a", "b")))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.SendAsync(HttpMethod.Get, "api/overview")).StatusCode);
    }

    // ---- logging in -----------------------------------------------------------------------

    [Fact]
    public async Task A_wrong_password_and_an_unknown_name_get_the_same_answer_and_no_cookie()
    {
        var (host, browser) = await StartAsync();
        await using var _ = host;
        using var __ = browser;

        var wrong = await browser.LoginAsync("alice", "not the password");
        var unknown = await browser.LoginAsync("nobody", "not the password");

        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, unknown.StatusCode);
        Assert.Equal(await wrong.Content.ReadAsStringAsync(), await unknown.Content.ReadAsStringAsync());
        Assert.False(wrong.Headers.Contains("Set-Cookie"));
        Assert.Null(browser.Cookie);
    }

    [Fact]
    public async Task A_good_login_sets_a_cookie_scripts_cannot_read_and_other_sites_cannot_send()
    {
        var (host, browser) = await StartAsync();
        await using var _ = host;
        using var __ = browser;

        var response = await browser.LoginAsync("Alice", Password);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(browser.Csrf);
        Assert.StartsWith(WebAccess.CookieName + "=", browser.LastSetCookie, StringComparison.Ordinal);
        Assert.Contains("httponly", browser.LastSetCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", browser.LastSetCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/", browser.LastSetCookie, StringComparison.OrdinalIgnoreCase);
        // Plain http on this very machine is all there can be, and Safari refuses Secure cookies over it.
        Assert.DoesNotContain("secure", browser.LastSetCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
        Assert.Equal("alice", (await (await browser.SendAsync(HttpMethod.Get, "auth/session")).Content.ReadFromJsonAsync<SessionInfo>(ApiJson.Options))!.User);
    }

    [Fact]
    public async Task The_cookie_is_secure_when_the_browser_is_not_on_this_machine()
    {
        var (host, browser) = await StartAsync();
        await using var _ = host;
        using var __ = browser;

        using var request = new HttpRequestMessage(HttpMethod.Post, "auth/login")
        {
            Content = JsonContent.Create(new LoginRequest("alice", Password), options: ApiJson.Options),
        };
        request.Headers.Host = "files.example.org";
        var response = await browser.Http.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("secure", response.Headers.GetValues("Set-Cookie").Single(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_login_from_another_site_or_in_a_strange_shape_is_refused()
    {
        var (host, browser) = await StartAsync();
        await using var _ = host;
        using var __ = browser;

        Assert.Equal(HttpStatusCode.Forbidden, (await browser.LoginAsync("alice", Password, origin: "https://evil.example")).StatusCode);
        Assert.Null(browser.Cookie);
        Assert.Equal(HttpStatusCode.OK, (await browser.LoginAsync("alice", Password, origin: host.Address.GetLeftPart(UriPartial.Authority))).StatusCode);

        // Not JSON, not a login, too big, wrong method.
        using var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["username"] = "alice", ["password"] = Password });
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await browser.Http.PostAsync("auth/login", form)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.Http.PostAsync("auth/login", new StringContent("{ nope", Encoding.UTF8, "application/json"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.Http.PostAsync("auth/login", new StringContent("null", Encoding.UTF8, "application/json"))).StatusCode);
        var huge = await browser.Http.PostAsync("auth/login", new StringContent("{\"username\":\"a\",\"password\":\"" + new string('x', 20_000) + "\"}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, huge.StatusCode);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await browser.Http.GetAsync("auth/login")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.Http.PostAsync("auth/login", JsonContent.Create(new { username = "alice" }))).StatusCode);
    }

    [Fact]
    public async Task Repeated_failures_lock_the_name_out_even_for_the_right_password_until_the_time_has_passed()
    {
        var (host, browser) = await StartAsync();
        await using var _ = host;
        using var __ = browser;

        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await browser.LoginAsync("alice", "guess number " + i)).StatusCode);

        var locked = await browser.LoginAsync("alice", Password);
        Assert.Equal(HttpStatusCode.TooManyRequests, locked.StatusCode);
        Assert.InRange(int.Parse(locked.Headers.GetValues("Retry-After").Single()), 1, 15 * 60);
        Assert.Null(browser.Cookie);

        // Someone else can still sign in.
        host.Users.Add("bob", Password);
        Assert.Equal(HttpStatusCode.OK, (await browser.LoginAsync("bob", Password)).StatusCode);

        host.Clock.Advance(TimeSpan.FromMinutes(16));
        Assert.Equal(HttpStatusCode.OK, (await browser.LoginAsync("alice", Password)).StatusCode);
    }

    // ---- signed in ------------------------------------------------------------------------

    [Fact]
    public async Task A_signed_in_browser_can_read_the_api_and_must_prove_its_changes_come_from_the_page()
    {
        var (host, browser) = await StartAsync();
        await using var _ = host;
        using var __ = browser;
        await browser.LoginAsync("alice", Password);
        var origin = host.Address.GetLeftPart(UriPartial.Authority);

        Assert.Equal(HttpStatusCode.OK, (await browser.SendAsync(HttpMethod.Get, "api/overview")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await browser.SendAsync(HttpMethod.Get, "api/settings", withCsrf: false)).StatusCode);

        // A change without the page's secret, with a wrong one, or from another site is refused ...
        Assert.Equal(HttpStatusCode.Forbidden, (await browser.SendAsync(HttpMethod.Post, "api/index/prune", withCsrf: false)).StatusCode);
        browser.Csrf = "not-the-secret";
        Assert.Equal(HttpStatusCode.Forbidden, (await browser.SendAsync(HttpMethod.Post, "api/index/prune")).StatusCode);
        await browser.LoginAsync("alice", Password);
        Assert.Equal(HttpStatusCode.Forbidden, (await browser.SendAsync(HttpMethod.Post, "api/index/prune", origin: "https://evil.example")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await browser.SendAsync(HttpMethod.Put, "api/settings", origin: "https://evil.example")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await browser.SendAsync(HttpMethod.Delete, "api/transfers/" + new string('a', 40), withCsrf: false)).StatusCode);

        // ... and one from the page goes through.
        Assert.Equal(HttpStatusCode.OK, (await browser.SendAsync(HttpMethod.Post, "api/index/prune", origin: origin)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await browser.SendAsync(HttpMethod.Post, "api/index/prune")).StatusCode);
    }

    [Fact]
    public async Task One_sessions_secret_does_not_work_for_another()
    {
        var (host, browser) = await StartAsync();
        await using var _ = host;
        using var __ = browser;
        host.Users.Add("bob", Password);
        using var other = new Browser(host.Address);
        await browser.LoginAsync("alice", Password);
        await other.LoginAsync("bob", Password);

        other.Csrf = browser.Csrf;
        Assert.Equal(HttpStatusCode.Forbidden, (await other.SendAsync(HttpMethod.Post, "api/index/prune")).StatusCode);
    }

    [Fact]
    public async Task The_service_token_still_works_beside_logins_and_a_wrong_one_is_not_rescued_by_a_cookie()
    {
        var (host, browser) = await StartAsync();
        await using var _ = host;
        using var __ = browser;
        await browser.LoginAsync("alice", Password);

        await using var client = await host.ConnectAsync();
        Assert.Null(client.Problem);

        using var request = new HttpRequestMessage(HttpMethod.Get, "api/overview");
        request.Headers.Add("Cookie", browser.Cookie);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "not-the-token-0123456789");
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.Http.SendAsync(request)).StatusCode);

        // A token needs no CSRF header: nothing sends it by itself.
        using var change = new HttpRequestMessage(HttpMethod.Post, "api/index/prune");
        change.Headers.Authorization = new AuthenticationHeaderValue("Bearer", RunningService.Token);
        Assert.Equal(HttpStatusCode.OK, (await browser.Http.SendAsync(change)).StatusCode);
    }

    [Fact]
    public async Task Logging_out_ends_the_session_and_needs_the_pages_secret()
    {
        var (host, browser) = await StartAsync();
        await using var _ = host;
        using var __ = browser;
        await browser.LoginAsync("alice", Password);

        Assert.Equal(HttpStatusCode.Forbidden, (await browser.SendAsync(HttpMethod.Post, "auth/logout", withCsrf: false)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await browser.SendAsync(HttpMethod.Get, "api/overview")).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await browser.SendAsync(HttpMethod.Post, "auth/logout")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.SendAsync(HttpMethod.Get, "api/overview")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.SendAsync(HttpMethod.Get, "auth/session")).StatusCode);
    }

    [Fact]
    public async Task Another_sites_logout_request_neither_ends_the_session_nor_clears_the_cookie()
    {
        var (host, browser) = await StartAsync();
        await using var _ = host;
        using var __ = browser;
        await browser.LoginAsync("alice", Password);

        // What a hostile page's form post looks like: no cookie (SameSite=Strict) and its own Origin.
        var forged = await browser.SendAsync(HttpMethod.Post, "auth/logout", withCookie: false, withCsrf: false, origin: "https://evil.example");
        Assert.Equal(HttpStatusCode.Forbidden, forged.StatusCode);
        Assert.False(forged.Headers.Contains("Set-Cookie"));

        // Without an Origin and without a session there is nothing to do, and nothing is cleared.
        var empty = await browser.SendAsync(HttpMethod.Post, "auth/logout", withCookie: false, withCsrf: false);
        Assert.Equal(HttpStatusCode.NoContent, empty.StatusCode);
        Assert.False(empty.Headers.Contains("Set-Cookie"));
        Assert.Equal(HttpStatusCode.OK, (await browser.SendAsync(HttpMethod.Get, "api/overview")).StatusCode);

        var real = await browser.SendAsync(HttpMethod.Post, "auth/logout");
        Assert.True(real.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task A_session_ends_when_it_goes_unused_or_when_the_user_is_removed()
    {
        var (host, browser) = await StartAsync();
        await using var _ = host;
        using var __ = browser;
        await browser.LoginAsync("alice", Password);
        Assert.Equal(HttpStatusCode.OK, (await browser.SendAsync(HttpMethod.Get, "api/overview")).StatusCode);

        host.Clock.Advance(TimeSpan.FromHours(13));
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.SendAsync(HttpMethod.Get, "api/overview")).StatusCode);

        await browser.LoginAsync("alice", Password);
        Assert.Equal(HttpStatusCode.OK, (await browser.SendAsync(HttpMethod.Get, "api/overview")).StatusCode);
        host.Users.Remove("alice"); // "--remove-user", from another process
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.SendAsync(HttpMethod.Get, "api/overview")).StatusCode);
    }

    [Fact]
    public async Task A_signed_in_browser_is_sent_on_from_the_sign_in_page_and_is_told_when_no_interface_is_installed()
    {
        var (host, browser) = await StartAsync();
        await using var _ = host;
        using var __ = browser;
        await browser.LoginAsync("alice", Password);

        var login = await browser.SendAsync(HttpMethod.Get, "login");
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        Assert.Equal("/", login.Headers.Location!.OriginalString);

        var root = await browser.SendAsync(HttpMethod.Get, "");
        Assert.Equal(HttpStatusCode.OK, root.StatusCode);
        var text = await root.Content.ReadAsStringAsync();
        Assert.Contains("no web interface installed", text, StringComparison.Ordinal);
        Assert.Contains("alice", text, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.SendAsync(HttpMethod.Get, "anything.js")).StatusCode);
    }

    // ---- the browser build's client -------------------------------------------------------

    [Fact]
    public async Task The_browser_builds_client_works_with_the_session_cookie_and_notices_when_it_ends()
    {
        var (host, browser) = await StartAsync();
        await using var _ = host;
        using var __ = browser;
        var cookies = new CookieContainer(); // what the browser keeps
        using (var page = new HttpClient(new HttpClientHandler { CookieContainer = cookies }) { BaseAddress = host.Address })
            (await page.PostAsJsonAsync("auth/login", new LoginRequest("alice", Password), ApiJson.Options)).EnsureSuccessStatusCode();

        string? stored = null;
        await using var client = await RemoteClient.ConnectSessionAsync(
            host.Address, loadUi: "{\"selectedTab\":3}", storeUi: state => stored = state,
            handler: new HttpClientHandler { CookieContainer = cookies });

        Assert.Null(client.Problem);
        Assert.Equal(3, client.Ui.SelectedTab);
        Assert.Equal(host.Service.Settings.DownloadsDirectory, client.Settings.DownloadsDirectory);
        await client.PruneIndexAsync(); // a change: it was accepted only because the CSRF header went with it
        client.Ui.SelectedTab = 1;
        client.SaveUi();
        Assert.Contains("\"selectedTab\":1", stored, StringComparison.Ordinal);

        await client.SignOutAsync();
        Assert.True(await RunningService.EventuallyAsync(() => client.SessionEnded), "The client should notice the session is gone.");
        await Assert.ThrowsAsync<SignedOutException>(() => client.PruneIndexAsync());
    }

    [Fact]
    public async Task Without_a_session_the_browser_builds_client_says_to_sign_in()
    {
        var (host, browser) = await StartAsync();
        await using var _ = host;
        using var __ = browser;

        await Assert.ThrowsAsync<SignedOutException>(() => RemoteClient.ConnectSessionAsync(host.Address));
    }

    // ---- the interface's files ------------------------------------------------------------

    private static void MakeInterface(RunningService host)
    {
        var root = host.WebRoot;
        Directory.CreateDirectory(Path.Combine(root, "_framework"));
        Directory.CreateDirectory(Path.Combine(root, "sub"));
        File.WriteAllText(Path.Combine(root, "index.html"), "<!DOCTYPE html><title>P2PShare</title><h1>the interface</h1>");
        File.WriteAllText(Path.Combine(root, "sub", "index.html"), "sub index");
        File.WriteAllText(Path.Combine(root, "main.js"), "console.log('hi')");
        File.WriteAllBytes(Path.Combine(root, "_framework", "app.wasm"), new byte[] { 0, 0x61, 0x73, 0x6d, 1, 0, 0, 0 });
        File.WriteAllBytes(Path.Combine(root, "_framework", "app.wasm.br"), new byte[] { 1, 2, 3 });
        File.WriteAllBytes(Path.Combine(root, "_framework", "app.wasm.gz"), new byte[] { 4, 5, 6, 7 });
        File.WriteAllText(Path.Combine(root, "_framework", "data.dat"), "icu");
        File.WriteAllText(Path.Combine(root, "run.exe"), "not served");
        File.WriteAllText(Path.Combine(root, "notes.unknownextension"), "not served");
        File.WriteAllText(Path.Combine(root, ".hidden.html"), "dot file");
        File.WriteAllText(Path.Combine(host.Directory, "secret.txt"), "outside the web folder");
    }

    [Fact]
    public async Task A_signed_in_browser_is_given_the_interfaces_files_with_the_right_types_and_headers()
    {
        var (host, browser) = await StartAsync();
        await using var _ = host;
        using var __ = browser;
        MakeInterface(host);
        await browser.LoginAsync("alice", Password);

        var index = await browser.SendAsync(HttpMethod.Get, "");
        Assert.Equal(HttpStatusCode.OK, index.StatusCode);
        Assert.Equal("text/html", index.Content.Headers.ContentType!.MediaType);
        Assert.Contains("the interface", await index.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.True(index.Headers.CacheControl!.Private);
        Assert.True(index.Headers.CacheControl.NoCache);
        Assert.Contains("'wasm-unsafe-eval'", string.Join(";", index.Headers.GetValues("Content-Security-Policy")), StringComparison.Ordinal);
        Assert.Contains("frame-ancestors 'none'", string.Join(";", index.Headers.GetValues("Content-Security-Policy")), StringComparison.Ordinal);
        Assert.Equal("nosniff", index.Headers.GetValues("X-Content-Type-Options").Single());

        Assert.Equal("text/javascript", (await browser.SendAsync(HttpMethod.Get, "main.js")).Content.Headers.ContentType!.MediaType);
        Assert.Equal("application/wasm", (await browser.SendAsync(HttpMethod.Get, "_framework/app.wasm")).Content.Headers.ContentType!.MediaType);
        Assert.Equal("application/octet-stream", (await browser.SendAsync(HttpMethod.Get, "_framework/data.dat")).Content.Headers.ContentType!.MediaType);
        Assert.Equal("sub index", await (await browser.SendAsync(HttpMethod.Get, "sub/")).Content.ReadAsStringAsync());

        // Files that are not web files, dot files, and anything missing are not there.
        foreach (var path in new[] { "run.exe", "notes.unknownextension", ".hidden.html", "missing.js", "sub", "_framework", "_framework/" })
            Assert.Equal(HttpStatusCode.NotFound, (await browser.SendAsync(HttpMethod.Get, path)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.SendAsync(HttpMethod.Get, "secret.txt")).StatusCode);

        // Only reading: nothing here accepts a change.
        Assert.Equal(HttpStatusCode.NotFound, (await browser.SendAsync(HttpMethod.Post, "index.html")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.SendAsync(HttpMethod.Delete, "index.html")).StatusCode);
    }

    [Fact]
    public async Task Files_compressed_ahead_of_time_are_sent_as_they_are_when_the_browser_accepts_them()
    {
        var (host, browser) = await StartAsync();
        await using var _ = host;
        using var __ = browser;
        MakeInterface(host);
        await browser.LoginAsync("alice", Password);

        async Task<HttpResponseMessage> Get(string? acceptEncoding)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "_framework/app.wasm");
            request.Headers.Add("Cookie", browser.Cookie);
            if (acceptEncoding is not null) request.Headers.TryAddWithoutValidation("Accept-Encoding", acceptEncoding);
            return await browser.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        }

        var plain = await Get(null);
        Assert.Empty(plain.Content.Headers.ContentEncoding);
        Assert.Equal(8, (await plain.Content.ReadAsByteArrayAsync()).Length);

        var brotli = await Get("gzip, br");
        Assert.Equal("br", brotli.Content.Headers.ContentEncoding.Single());
        Assert.Equal("application/wasm", brotli.Content.Headers.ContentType!.MediaType);
        Assert.Equal(new byte[] { 1, 2, 3 }, await brotli.Content.ReadAsByteArrayAsync());
        Assert.Contains("Accept-Encoding", brotli.Headers.Vary);

        var gzip = await Get("gzip");
        Assert.Equal("gzip", gzip.Content.Headers.ContentEncoding.Single());
        Assert.Equal(new byte[] { 4, 5, 6, 7 }, await gzip.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task A_file_the_browser_already_has_is_not_sent_again_and_head_has_no_body()
    {
        var (host, browser) = await StartAsync();
        await using var _ = host;
        using var __ = browser;
        MakeInterface(host);
        await browser.LoginAsync("alice", Password);

        var first = await browser.SendAsync(HttpMethod.Get, "main.js");
        var etag = first.Headers.ETag!.ToString();

        using var again = new HttpRequestMessage(HttpMethod.Get, "main.js");
        again.Headers.Add("Cookie", browser.Cookie);
        again.Headers.TryAddWithoutValidation("If-None-Match", etag);
        Assert.Equal(HttpStatusCode.NotModified, (await browser.Http.SendAsync(again)).StatusCode);

        var head = await browser.SendAsync(HttpMethod.Head, "main.js");
        Assert.Equal(HttpStatusCode.OK, head.StatusCode);
        Assert.Equal("console.log('hi')".Length, head.Content.Headers.ContentLength);
        Assert.Empty(await head.Content.ReadAsByteArrayAsync());
    }

    /// <summary>Sends a request line exactly as written: an HTTP client would tidy a path like /../x before it left.</summary>
    private static async Task<(int Status, string Body)> RawGetAsync(Uri address, string rawPath, string? cookie)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(address.Host, address.Port);
        await using var stream = client.GetStream();
        var request = $"GET {rawPath} HTTP/1.1\r\nHost: {address.Authority}\r\nConnection: close\r\n" +
                      (cookie is null ? "" : $"Cookie: {cookie}\r\n") + "\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request));
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var text = await reader.ReadToEndAsync();
        var status = int.Parse(text.Split(' ', 3)[1]);
        return (status, text);
    }

    [Theory]
    [InlineData("/../secret.txt")]
    [InlineData("/%2e%2e/secret.txt")]
    [InlineData("/%2E%2E/secret.txt")]
    [InlineData("/..%2fsecret.txt")]
    [InlineData("/%2e%2e%2fsecret.txt")]
    [InlineData("/..%5csecret.txt")]
    [InlineData("/..\\secret.txt")]
    [InlineData("/sub/../../secret.txt")]
    [InlineData("/sub/%2e%2e/%2e%2e/secret.txt")]
    [InlineData("/./index.html/../../secret.txt")]
    [InlineData("/_framework/..%2f..%2fsecret.txt")]
    [InlineData("/%00secret.txt")]
    [InlineData("/.hidden.html")]
    [InlineData("/C:/Windows/win.ini")]
    [InlineData("//etc/passwd")]
    public async Task A_signed_in_browser_cannot_walk_out_of_the_interfaces_folder(string rawPath)
    {
        var (host, browser) = await StartAsync();
        await using var _ = host;
        using var __ = browser;
        MakeInterface(host);
        await browser.LoginAsync("alice", Password);

        var (status, body) = await RawGetAsync(host.Address, rawPath, browser.Cookie);

        Assert.DoesNotContain("outside the web folder", body, StringComparison.Ordinal);
        Assert.DoesNotContain("dot file", body, StringComparison.Ordinal);
        Assert.NotEqual(200, status);
    }

    [Fact]
    public async Task The_token_and_the_user_file_are_never_served_even_when_they_sit_beside_the_interface()
    {
        var (host, browser) = await StartAsync();
        await using var _ = host;
        using var __ = browser;
        MakeInterface(host);
        File.WriteAllText(Path.Combine(host.WebRoot, "service-token"), "never");
        await browser.LoginAsync("alice", Password);

        foreach (var path in new[] { "/service-token", "/users.json", "/../users.json", "/..%2fusers.json", "/%2e%2e/service-token" })
        {
            var (status, body) = await RawGetAsync(host.Address, path, browser.Cookie);
            Assert.NotEqual(200, status);
            Assert.DoesNotContain("pbkdf2", body, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task The_interface_can_be_installed_while_the_service_runs()
    {
        var (host, browser) = await StartAsync();
        await using var _ = host;
        using var __ = browser;
        await browser.LoginAsync("alice", Password);
        Assert.Contains("no web interface installed", await (await browser.SendAsync(HttpMethod.Get, "")).Content.ReadAsStringAsync(), StringComparison.Ordinal);

        MakeInterface(host);

        Assert.Contains("the interface", await (await browser.SendAsync(HttpMethod.Get, "")).Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }
}
