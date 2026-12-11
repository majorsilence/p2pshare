using System.Net;
using System.Net.Http.Json;
using P2PShare.Core.Api;
using P2PShare.Service.Web;

namespace P2PShare.Service.Tests;

/// <summary>Sessions across a restart, and changing a password from the page, against a real service over loopback.</summary>
public partial class WebAccessTests
{
    private const string NewPassword = "a much better password";

    private static async Task<HttpResponseMessage> ChangePasswordAsync(
        Browser browser, string current, string replacement, bool withCsrf = true, string? origin = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "auth/password")
        {
            Content = JsonContent.Create(new PasswordChangeRequest(current, replacement), options: ApiJson.Options),
        };
        if (browser.Cookie is not null) request.Headers.Add("Cookie", browser.Cookie);
        if (withCsrf && browser.Csrf is not null) request.Headers.Add(WebAccess.CsrfHeader, browser.Csrf);
        if (origin is not null) request.Headers.Add("Origin", origin);
        return await browser.Http.SendAsync(request);
    }

    private static async Task<HttpStatusCode> OverviewAsync(Browser browser) =>
        (await browser.SendAsync(HttpMethod.Get, "api/overview")).StatusCode;

    /// <summary>A change made with the cookie, so the CSRF secret the page holds is checked too.</summary>
    private static async Task<HttpStatusCode> ChangeSomethingAsync(Browser browser) =>
        (await browser.SendAsync(HttpMethod.Post, "api/index/prune")).StatusCode;

    // ---- a restart ------------------------------------------------------------------------

    [Fact]
    public async Task A_signed_in_browser_stays_signed_in_through_a_restart_with_the_same_secret()
    {
        var (host, browser) = await StartAsync();
        await using var _ = host;
        using var __ = browser;
        await browser.LoginAsync("alice", Password);

        await host.RestartAsync();

        Assert.Equal(HttpStatusCode.OK, await OverviewAsync(browser));
        Assert.Equal(HttpStatusCode.OK, await ChangeSomethingAsync(browser));
        var session = await (await browser.SendAsync(HttpMethod.Get, "auth/session")).Content.ReadFromJsonAsync<SessionInfo>(ApiJson.Options);
        Assert.Equal("alice", session!.User);
        Assert.Equal(browser.Csrf, session.Csrf);

        // Still as strict: no secret, or another site's Origin, is refused after the restart as before it.
        Assert.Equal(HttpStatusCode.Forbidden, (await browser.SendAsync(HttpMethod.Post, "api/index/prune", withCsrf: false)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await browser.SendAsync(HttpMethod.Post, "api/index/prune", origin: "https://evil.example")).StatusCode);
        Assert.Empty(host.SessionLog);
    }

    [Fact]
    public async Task Signing_out_lasts_through_a_restart()
    {
        var (host, browser) = await StartAsync();
        await using var _ = host;
        using var __ = browser;
        await browser.LoginAsync("alice", Password);
        var cookie = browser.Cookie;
        Assert.Equal(HttpStatusCode.NoContent, (await browser.SendAsync(HttpMethod.Post, "auth/logout")).StatusCode);

        await host.RestartAsync();

        browser.Cookie = cookie; // a copy of the old cookie, kept somewhere
        Assert.Equal(HttpStatusCode.Unauthorized, await OverviewAsync(browser));
        Assert.Equal(0, host.Sessions.Count);
    }

    [Fact]
    public async Task A_password_set_or_a_user_removed_from_the_console_ends_their_sessions_before_and_after_a_restart()
    {
        var (host, browser) = await StartAsync();
        await using var _ = host;
        using var __ = browser;
        host.Users.Add("bob", Password);
        using var bob = new Browser(host.Address);
        using var carol = new Browser(host.Address);
        host.Users.Add("carol", Password);
        await browser.LoginAsync("alice", Password);
        await bob.LoginAsync("bob", Password);
        await carol.LoginAsync("carol", Password);

        // "--set-password alice" and "--remove-user bob" from another process, while the service runs.
        new UserStore(host.Directory, iterations: 1_000).SetPassword("alice", NewPassword);
        new UserStore(host.Directory, iterations: 1_000).Remove("bob");
        Assert.Equal(HttpStatusCode.Unauthorized, await OverviewAsync(browser));
        Assert.Equal(HttpStatusCode.Unauthorized, await OverviewAsync(bob));
        Assert.Equal(HttpStatusCode.OK, await OverviewAsync(carol));

        // The same while the service is stopped: what it saved must not let them back in.
        await browser.LoginAsync("alice", NewPassword);
        Assert.Equal(HttpStatusCode.OK, await OverviewAsync(browser));
        await host.StopListeningAsync();
        new UserStore(host.Directory, iterations: 1_000).SetPassword("alice", Password);
        new UserStore(host.Directory, iterations: 1_000).Remove("carol");
        new UserStore(host.Directory, iterations: 1_000).Add("carol", Password); // a new carol is not the old one
        await host.RestartAsync();

        Assert.Equal(HttpStatusCode.Unauthorized, await OverviewAsync(browser));
        Assert.Equal(HttpStatusCode.Unauthorized, await OverviewAsync(carol));
        Assert.Equal(0, host.Sessions.Count);
    }

    // ---- changing the password from the page ----------------------------------------------

    [Fact]
    public async Task A_user_changes_their_password_and_only_their_other_browsers_are_signed_out()
    {
        var (host, browser) = await StartAsync();
        await using var _ = host;
        using var __ = browser;
        host.Users.Add("bob", Password);
        using var phone = new Browser(host.Address);
        using var bob = new Browser(host.Address);
        await browser.LoginAsync("alice", Password);
        await phone.LoginAsync("alice", Password);
        await bob.LoginAsync("bob", Password);

        var response = await ChangePasswordAsync(browser, Password, NewPassword);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
        Assert.Equal(HttpStatusCode.OK, await OverviewAsync(browser));
        Assert.Equal(HttpStatusCode.OK, await ChangeSomethingAsync(browser));
        Assert.Equal(HttpStatusCode.Unauthorized, await OverviewAsync(phone));
        Assert.Equal(HttpStatusCode.OK, await OverviewAsync(bob));
        Assert.True(host.Users.Verify("alice", NewPassword));
        Assert.False(host.Users.Verify("alice", Password));
        using (var again = new Browser(host.Address))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await again.LoginAsync("alice", Password)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await again.LoginAsync("alice", NewPassword)).StatusCode);
        }

        // The browser that made the change is still signed in after a restart.
        await host.RestartAsync();
        Assert.Equal(HttpStatusCode.OK, await OverviewAsync(browser));
        Assert.Equal(HttpStatusCode.Unauthorized, await OverviewAsync(phone));
    }

    [Fact]
    public async Task Wrong_current_passwords_count_towards_the_lock_out_like_failed_sign_ins()
    {
        var (host, browser) = await StartAsync();
        await using var _ = host;
        using var __ = browser;
        await browser.LoginAsync("alice", Password);

        for (var i = 0; i < LoginThrottle.DefaultUserLimit; i++)
        {
            var wrong = await ChangePasswordAsync(browser, "not the password " + i, NewPassword);
            Assert.Equal(HttpStatusCode.Forbidden, wrong.StatusCode);
            Assert.Contains("current password", (await wrong.Content.ReadFromJsonAsync<ApiError>(ApiJson.Options))!.Error, StringComparison.Ordinal);
        }

        // Locked: even the right one is refused for now, here and at the sign-in page.
        var locked = await ChangePasswordAsync(browser, Password, NewPassword);
        Assert.Equal(HttpStatusCode.TooManyRequests, locked.StatusCode);
        Assert.True(locked.Headers.RetryAfter is not null);
        using (var other = new Browser(host.Address))
            Assert.Equal(HttpStatusCode.TooManyRequests, (await other.LoginAsync("alice", Password)).StatusCode);
        Assert.True(host.Users.Verify("alice", Password));
        Assert.Equal(HttpStatusCode.OK, await OverviewAsync(browser)); // a lock-out doesn't end the session

        host.Clock.Advance(LoginThrottle.DefaultWindow);
        Assert.Equal(HttpStatusCode.NoContent, (await ChangePasswordAsync(browser, Password, NewPassword)).StatusCode);
    }

    [Fact]
    public async Task A_password_change_must_come_from_the_page_of_a_signed_in_browser()
    {
        var (host, browser) = await StartAsync();
        await using var _ = host;
        using var __ = browser;

        Assert.Equal(HttpStatusCode.Unauthorized, (await ChangePasswordAsync(browser, Password, NewPassword)).StatusCode);

        await browser.LoginAsync("alice", Password);
        Assert.Equal(HttpStatusCode.Forbidden, (await ChangePasswordAsync(browser, Password, NewPassword, withCsrf: false)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await ChangePasswordAsync(browser, Password, NewPassword, origin: "https://evil.example")).StatusCode);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await browser.SendAsync(HttpMethod.Get, "auth/password")).StatusCode);

        using (var form = new HttpRequestMessage(HttpMethod.Post, "auth/password") { Content = new StringContent("current=x&new=y", System.Text.Encoding.UTF8, "application/x-www-form-urlencoded") })
        {
            form.Headers.Add("Cookie", browser.Cookie);
            form.Headers.Add(WebAccess.CsrfHeader, browser.Csrf);
            Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await browser.Http.SendAsync(form)).StatusCode);
        }

        // The service's token is for the API, not for a person's password.
        using (var bearer = new HttpRequestMessage(HttpMethod.Post, "auth/password")
               { Content = JsonContent.Create(new PasswordChangeRequest(Password, NewPassword), options: ApiJson.Options) })
        {
            bearer.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", RunningService.Token);
            Assert.Equal(HttpStatusCode.Unauthorized, (await browser.Http.SendAsync(bearer)).StatusCode);
        }

        Assert.True(host.Users.Verify("alice", Password));
    }

    [Fact]
    public async Task A_new_password_that_cannot_be_used_is_refused_with_the_reason_and_costs_no_attempt()
    {
        var (host, browser) = await StartAsync();
        await using var _ = host;
        using var __ = browser;
        await browser.LoginAsync("alice", Password);

        var cases = new[]
        {
            ("not the password", "short", "at least"),
            ("not the password", "Alice", "at least"),
            ("not the password", new string('x', 300), "at most"),
            ("not the password", "alice", "at least"),
            ("the same twice!!", "the same twice!!", "you have now"),
        };
        // Twice over, more than the lock-out allows: these are checked before the current password, so
        // they count for nothing and say nothing about it.
        for (var round = 0; round < 2; round++)
        {
            foreach (var (current, replacement, reason) in cases)
            {
                var response = await ChangePasswordAsync(browser, current, replacement);
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.Contains(reason, (await response.Content.ReadFromJsonAsync<ApiError>(ApiJson.Options))!.Error, StringComparison.Ordinal);
            }
        }

        Assert.Equal(HttpStatusCode.NoContent, (await ChangePasswordAsync(browser, Password, NewPassword)).StatusCode);
    }

    [Fact]
    public async Task The_browser_builds_client_changes_the_password_and_reports_a_refusal()
    {
        var (host, browser) = await StartAsync();
        await using var _ = host;
        using var __ = browser;
        var cookies = new CookieContainer();
        using (var page = new HttpClient(new HttpClientHandler { CookieContainer = cookies }) { BaseAddress = host.Address })
            (await page.PostAsJsonAsync("auth/login", new LoginRequest("alice", Password), ApiJson.Options)).EnsureSuccessStatusCode();
        await using var client = await RemoteClient.ConnectSessionAsync(host.Address, handler: new HttpClientHandler { CookieContainer = cookies });

        var refused = await Assert.ThrowsAsync<ShareClientException>(() => client.ChangePasswordAsync("wrong password!", NewPassword));
        Assert.IsNotType<SignedOutException>(refused); // a wrong password is not a reason to send the page to sign in
        Assert.Contains("current password", refused.Message, StringComparison.Ordinal);
        Assert.False(client.SessionEnded);

        await client.ChangePasswordAsync(Password, NewPassword);
        Assert.True(host.Users.Verify("alice", NewPassword));
        await client.PruneIndexAsync(); // still signed in, and its secret still works
        Assert.False(client.SessionEnded);
    }
}
