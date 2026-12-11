using System.Net;
using Microsoft.AspNetCore.Http;
using P2PShare.Service;
using P2PShare.Service.Web;

namespace P2PShare.Service.Tests;

/// <summary>The pieces behind the web login, one at a time: hashing, the user file, sessions and the lock-out.</summary>
public partial class WebAccountTests : IDisposable
{
    private const string Password = "correct horse battery";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "p2pshare-web-tests", Guid.NewGuid().ToString("N"));

    public WebAccountTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private UserStore Store() => new(_dir, iterations: 1_000);

    // ---- passwords ------------------------------------------------------------------------

    [Fact]
    public void A_password_checks_against_its_hash_and_nothing_else_does()
    {
        var hash = PasswordHasher.Hash(Password, 1_000);

        Assert.True(PasswordHasher.Verify(Password, hash));
        Assert.False(PasswordHasher.Verify(Password + "x", hash));
        Assert.False(PasswordHasher.Verify("", hash));
        Assert.StartsWith("pbkdf2-sha256$1000$", hash, StringComparison.Ordinal);
        Assert.DoesNotContain(Password, hash, StringComparison.Ordinal);
    }

    [Fact]
    public void The_same_password_gets_a_different_hash_each_time()
    {
        Assert.NotEqual(PasswordHasher.Hash(Password, 1_000), PasswordHasher.Hash(Password, 1_000));
    }

    [Theory]
    [InlineData("")]
    [InlineData("plain text")]
    [InlineData("pbkdf2-sha256$1000$AAAA")]
    [InlineData("pbkdf2-sha256$notanumber$AAAAAAAAAAAAAAAAAAAAAA==$AAAAAAAAAAAAAAAAAAAAAA==")]
    [InlineData("pbkdf2-sha256$1000$!!!$!!!")]
    [InlineData("md5$1000$AAAAAAAAAAAAAAAAAAAAAA==$AAAAAAAAAAAAAAAAAAAAAA==")]
    [InlineData("pbkdf2-sha256$99999999999$AAAAAAAAAAAAAAAAAAAAAA==$AAAAAAAAAAAAAAAAAAAAAA==")]
    public void A_damaged_hash_never_matches(string encoded) =>
        Assert.False(PasswordHasher.Verify(Password, encoded));

    [Fact]
    public void The_default_cost_is_the_recommended_one()
    {
        Assert.True(PasswordHasher.DefaultIterations >= 600_000);
        Assert.StartsWith($"pbkdf2-sha256${PasswordHasher.DefaultIterations}$", PasswordHasher.Hash(Password), StringComparison.Ordinal);
    }

    // ---- the user file --------------------------------------------------------------------

    [Fact]
    public void A_user_can_be_added_and_verified_whatever_the_case_of_the_name()
    {
        var users = Store();
        users.Add("  Alice ", Password);

        Assert.Equal(new[] { "alice" }, users.Names());
        Assert.True(users.Verify("alice", Password));
        Assert.True(users.Verify("ALICE", Password));
        Assert.False(users.Verify("alice", "wrong password!"));
        Assert.False(users.Verify("bob", Password));
        Assert.False(users.Verify("", ""));
    }

    [Fact]
    public void The_file_holds_a_hash_and_not_the_password_and_is_private_on_unix()
    {
        Store().Add("alice", Password);

        var text = File.ReadAllText(Path.Combine(_dir, UserStore.FileName));
        Assert.DoesNotContain(Password, text, StringComparison.Ordinal);
        Assert.Contains("pbkdf2-sha256$", text, StringComparison.Ordinal);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(_dir, UserStore.FileName)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("has space")]
    [InlineData("semi;colon")]
    [InlineData("new\nline")]
    [InlineData("../etc")]
    [InlineData("a\"quote")]
    public void A_user_name_is_plain_enough_to_log_and_store(string name)
    {
        var ex = Assert.Throws<ArgumentException>(() => Store().Add(name, Password));
        Assert.Contains("user name", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_weak_or_silly_password_is_refused_with_the_reason()
    {
        var users = Store();

        Assert.Contains("at least", Assert.Throws<ArgumentException>(() => users.Add("alice", "short")).Message, StringComparison.Ordinal);
        Assert.Contains("at least", Assert.Throws<ArgumentException>(() => users.Add("alice", "")).Message, StringComparison.Ordinal);
        Assert.Contains("same as the user name", Assert.Throws<ArgumentException>(() => users.Add("longusername1", "LongUserName1")).Message, StringComparison.Ordinal);
        Assert.Contains("at most", Assert.Throws<ArgumentException>(() => users.Add("alice", new string('x', 257))).Message, StringComparison.Ordinal);
        Assert.Equal(0, users.Count);
    }

    [Fact]
    public void A_name_can_be_used_once()
    {
        var users = Store();
        users.Add("alice", Password);

        Assert.Contains("already", Assert.Throws<ArgumentException>(() => users.Add("Alice", Password)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Changing_a_password_replaces_the_old_one_and_removing_a_user_removes_them()
    {
        var users = Store();
        users.Add("alice", Password);

        users.SetPassword("alice", "another long password");
        Assert.False(users.Verify("alice", Password));
        Assert.True(users.Verify("alice", "another long password"));
        Assert.Throws<ArgumentException>(() => users.SetPassword("nobody", Password));

        Assert.True(users.Remove("alice"));
        Assert.False(users.Remove("alice"));
        Assert.False(users.Verify("alice", "another long password"));
        Assert.Equal(0, users.Count);
    }

    [Fact]
    public void A_running_service_sees_changes_made_by_another_process()
    {
        var service = Store();
        Assert.Equal(0, service.Count);

        Store().Add("alice", Password); // "--add-user" run beside it
        Assert.True(service.Verify("alice", Password));

        Store().Remove("alice");
        Assert.False(service.Verify("alice", Password));
        Assert.False(service.Exists("alice"));
    }

    [Fact]
    public void A_file_that_is_not_json_lets_nobody_in_and_does_not_crash()
    {
        File.WriteAllText(Path.Combine(_dir, UserStore.FileName), "{ this is not json");
        var users = Store();

        Assert.Equal(0, users.Count);
        Assert.False(users.Verify("alice", Password));
    }

    // ---- sessions -------------------------------------------------------------------------

    [Fact]
    public void A_session_is_found_by_its_token_and_only_by_it()
    {
        var sessions = new SessionStore(new FakeClock());
        var (token, created) = sessions.Create("alice");

        Assert.Equal("alice", sessions.Validate(token)!.User);
        Assert.Equal(created.Csrf, sessions.Validate(token)!.Csrf);
        Assert.NotEqual(token, created.Csrf);
        Assert.Null(sessions.Validate(token + "x"));
        Assert.Null(sessions.Validate(""));
        Assert.Null(sessions.Validate(null));
        Assert.Null(sessions.Validate(new string('a', 500)));
    }

    [Fact]
    public void Sessions_end_when_idle_too_long_or_when_old_whatever_their_use()
    {
        var clock = new FakeClock();
        var sessions = new SessionStore(clock);
        var (idle, _) = sessions.Create("alice");
        var (busy, _) = sessions.Create("alice");

        for (var hours = 6; hours <= 6 * 27; hours += 6)
        {
            clock.Advance(TimeSpan.FromHours(6));
            Assert.NotNull(sessions.Validate(busy)); // used often: the idle time keeps resetting
        }
        Assert.Null(sessions.Validate(idle)); // not used for 12 hours

        clock.Advance(TimeSpan.FromHours(12)); // now past seven days since login
        Assert.Null(sessions.Validate(busy)); // but even a busy one ends after seven days
    }

    [Fact]
    public void A_session_can_be_ended_alone_or_with_all_of_a_users_others()
    {
        var sessions = new SessionStore(new FakeClock());
        var (a1, _) = sessions.Create("alice");
        var (a2, _) = sessions.Create("alice");
        var (b, _) = sessions.Create("bob");

        sessions.Revoke(a1);
        Assert.Null(sessions.Validate(a1));
        Assert.NotNull(sessions.Validate(a2));

        sessions.RevokeUser("alice");
        Assert.Null(sessions.Validate(a2));
        Assert.NotNull(sessions.Validate(b));
    }

    [Fact]
    public void The_number_of_sessions_is_bounded_and_the_oldest_makes_room()
    {
        var clock = new FakeClock();
        var sessions = new SessionStore(clock, maxSessions: 3);
        var tokens = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            tokens.Add(sessions.Create("alice").Token);
            clock.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.Equal(3, sessions.Count);
        Assert.Null(sessions.Validate(tokens[0]));
        Assert.NotNull(sessions.Validate(tokens[4]));
    }

    // ---- lock-out -------------------------------------------------------------------------

    [Fact]
    public void Five_failed_logins_for_a_name_block_it_until_the_window_has_passed()
    {
        var clock = new FakeClock();
        var throttle = new LoginThrottle(clock);
        var address = IPAddress.Parse("203.0.113.9");

        for (var i = 0; i < 4; i++)
        {
            Assert.Null(throttle.RetryAfter(address, "alice"));
            throttle.Failed(address, "alice");
            clock.Advance(TimeSpan.FromSeconds(10));
        }
        Assert.Null(throttle.RetryAfter(address, "alice"));
        throttle.Failed(address, "alice");

        var wait = throttle.RetryAfter(address, "alice");
        Assert.NotNull(wait);
        Assert.InRange(wait!.Value, TimeSpan.FromMinutes(14), TimeSpan.FromMinutes(15));

        // From somewhere else, the same name is blocked too: the attack is on the account.
        Assert.NotNull(throttle.RetryAfter(IPAddress.Parse("198.51.100.1"), "ALICE"));
        // Another name is not.
        Assert.Null(throttle.RetryAfter(address, "bob"));

        clock.Advance(TimeSpan.FromMinutes(15));
        Assert.Null(throttle.RetryAfter(address, "alice"));
    }

    [Fact]
    public void Names_that_do_not_exist_are_blocked_in_the_same_way()
    {
        var throttle = new LoginThrottle(new FakeClock());
        var address = IPAddress.Parse("203.0.113.9");
        for (var i = 0; i < 5; i++) throttle.Failed(address, "no-such-person");

        Assert.NotNull(throttle.RetryAfter(address, "no-such-person"));
    }

    [Fact]
    public void One_address_trying_many_names_is_blocked_after_twenty_failures()
    {
        var throttle = new LoginThrottle(new FakeClock());
        var address = IPAddress.Parse("203.0.113.9");
        for (var i = 0; i < 20; i++)
        {
            Assert.Null(throttle.RetryAfter(address, "user" + i));
            throttle.Failed(address, "user" + i);
        }

        Assert.NotNull(throttle.RetryAfter(address, "user-new"));
        Assert.Null(throttle.RetryAfter(IPAddress.Parse("198.51.100.1"), "user-new"));
    }

    [Fact]
    public void An_ipv6_client_is_counted_by_its_whole_64_bit_prefix()
    {
        var throttle = new LoginThrottle(new FakeClock());
        for (var i = 0; i < 20; i++) throttle.Failed(IPAddress.Parse("2001:db8:1:2::" + (i + 1).ToString("x")), "user" + i);

        Assert.NotNull(throttle.RetryAfter(IPAddress.Parse("2001:db8:1:2:ffff::1"), "other"));
        Assert.Null(throttle.RetryAfter(IPAddress.Parse("2001:db8:1:3::1"), "other"));
    }

    [Fact]
    public void A_good_login_forgives_that_names_earlier_failures()
    {
        var throttle = new LoginThrottle(new FakeClock());
        var address = IPAddress.Parse("203.0.113.9");
        for (var i = 0; i < 4; i++) throttle.Failed(address, "alice");

        throttle.Succeeded("alice");
        throttle.Failed(address, "alice");

        Assert.Null(throttle.RetryAfter(address, "alice"));
    }

    // ---- small checks ---------------------------------------------------------------------

    [Theory]
    [InlineData("/index.html", true)]
    [InlineData("/_framework/dotnet.js", true)]
    [InlineData("/a/b/c.wasm", true)]
    [InlineData("/../secret", false)]
    [InlineData("/a/../b", false)]
    [InlineData("/.git/config", false)]
    [InlineData("/a/.hidden", false)]
    [InlineData("/a\\b", false)]
    [InlineData("/C:/Windows/win.ini", false)]
    [InlineData("/%2e%2e/secret", false)]
    [InlineData("/a%2fb", false)]
    [InlineData("/a\0b", false)]
    [InlineData("a/b", false)]
    [InlineData("", false)]
    public void Only_paths_that_stay_inside_the_folder_are_looked_up(string path, bool safe) =>
        Assert.Equal(safe, WebAccess.IsSafeSubpath(path));

    private static HttpRequest Request(string host, string? origin = null, string? site = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Host = HostString.FromUriComponent(host);
        if (origin is not null) context.Request.Headers.Origin = origin;
        if (site is not null) context.Request.Headers["Sec-Fetch-Site"] = site;
        return context.Request;
    }

    [Theory]
    [InlineData("files.example.org", "https://files.example.org", true)]
    [InlineData("files.example.org:8443", "https://files.example.org:8443", true)]
    [InlineData("127.0.0.1:6980", "http://127.0.0.1:6980", true)]
    [InlineData("files.example.org:443", "https://files.example.org", true)]
    [InlineData("FILES.example.org", "https://files.EXAMPLE.org", true)]
    [InlineData("files.example.org", "https://evil.example", false)]
    [InlineData("files.example.org", "https://files.example.org.evil.example", false)]
    [InlineData("files.example.org:8443", "https://files.example.org:9999", false)]
    // A proxy that sends Host without the port (nginx's $host) on a page that has one: the README says to use $http_host.
    [InlineData("files.example.org", "https://files.example.org:8443", false)]
    [InlineData("files.example.org", "null", false)]
    [InlineData("files.example.org", "not a url", false)]
    [InlineData("files.example.org", "file:///etc/passwd", false)]
    public void A_request_is_from_the_page_when_its_origin_is_this_host(string host, string origin, bool allowed) =>
        Assert.Equal(allowed, WebAccess.OriginAllowed(Request(host, origin)));

    [Theory]
    [InlineData(null, true)]
    [InlineData("same-origin", true)]
    [InlineData("none", true)]
    [InlineData("cross-site", false)]
    [InlineData("same-site", false)]
    public void Without_an_origin_the_browsers_own_fetch_metadata_decides(string? site, bool allowed) =>
        Assert.Equal(allowed, WebAccess.OriginAllowed(Request("files.example.org", site: site)));

    // ---- the --add-user commands ----------------------------------------------------------

    private (int Code, string Out, string Error) Run(UserCommand command, params string?[] typed)
    {
        var queue = new Queue<string?>(typed);
        var output = new StringWriter();
        var error = new StringWriter();
        var code = UserCommands.Run(command, Store(), output, error, _ => queue.Count > 0 ? queue.Dequeue() : null);
        return (code, output.ToString(), error.ToString());
    }

    [Fact]
    public void Add_user_asks_twice_and_creates_the_login()
    {
        var result = Run(new UserCommand(UserCommand.Add, "Alice"), Password, Password);

        Assert.Equal(0, result.Code);
        Assert.Contains("Added alice", result.Out, StringComparison.Ordinal);
        Assert.True(Store().Verify("alice", Password));
    }

    [Fact]
    public void Add_user_stops_when_the_two_passwords_differ_or_are_weak_or_the_name_is_taken()
    {
        Assert.Contains("not the same", Run(new UserCommand(UserCommand.Add, "alice"), Password, Password + "!").Error, StringComparison.Ordinal);
        Assert.Contains("at least", Run(new UserCommand(UserCommand.Add, "alice"), "short", "short").Error, StringComparison.Ordinal);
        Assert.Contains("No password", Run(new UserCommand(UserCommand.Add, "alice")).Error, StringComparison.Ordinal);
        Assert.Contains("user name", Run(new UserCommand(UserCommand.Add, "bad name"), Password, Password).Error, StringComparison.Ordinal);
        Assert.Equal(0, Store().Count);

        Assert.Equal(0, Run(new UserCommand(UserCommand.Add, "alice"), Password, Password).Code);
        var again = Run(new UserCommand(UserCommand.Add, "alice"), Password, Password);
        Assert.Equal(1, again.Code);
        Assert.Contains("already", again.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void The_other_commands_list_change_and_remove()
    {
        Assert.Contains("no web users", Run(new UserCommand(UserCommand.List, null)).Out, StringComparison.Ordinal);
        Run(new UserCommand(UserCommand.Add, "alice"), Password, Password);
        Run(new UserCommand(UserCommand.Add, "bob"), Password, Password);
        Assert.Equal($"alice{Environment.NewLine}bob{Environment.NewLine}", Run(new UserCommand(UserCommand.List, null)).Out);

        Assert.Equal(0, Run(new UserCommand(UserCommand.SetPassword, "alice"), "a brand new password", "a brand new password").Code);
        Assert.True(Store().Verify("alice", "a brand new password"));
        Assert.Equal(1, Run(new UserCommand(UserCommand.SetPassword, "nobody"), Password, Password).Code);

        Assert.Equal(0, Run(new UserCommand(UserCommand.Remove, "alice")).Code);
        Assert.Equal(1, Run(new UserCommand(UserCommand.Remove, "alice")).Code);
        Assert.Equal(new[] { "bob" }, Store().Names());
    }

    // ---- the command line -----------------------------------------------------------------

    private static string? NoEnvironment(string _) => null;

    [Fact]
    public void The_web_options_are_parsed()
    {
        var options = ServiceOptions.Parse(
            new[] { "--no-web", "--web-root", "/srv/p2pshare/web", "--trusted-proxy", "10.0.0.2", "--trusted-proxy", "[fd00::1]" }, NoEnvironment);

        Assert.True(options.NoWeb);
        Assert.Equal("/srv/p2pshare/web", options.WebRoot);
        Assert.Equal(new[] { IPAddress.Parse("10.0.0.2"), IPAddress.Parse("fd00::1") }, options.TrustedProxies);
        Assert.Null(options.User);

        var defaults = ServiceOptions.Parse(Array.Empty<string>(), NoEnvironment);
        Assert.False(defaults.NoWeb);
        Assert.Null(defaults.WebRoot);
        Assert.Equal("/from/env", ServiceOptions.Parse(Array.Empty<string>(), n => n == ServiceOptions.WebRootEnvironmentVariable ? "/from/env" : null).WebRoot);
    }

    [Fact]
    public void The_user_commands_are_parsed_and_only_one_is_allowed()
    {
        Assert.Equal(new UserCommand(UserCommand.Add, "alice"), ServiceOptions.Parse(new[] { "--add-user", "alice" }, NoEnvironment).User);
        Assert.Equal(new UserCommand(UserCommand.SetPassword, "alice"), ServiceOptions.Parse(new[] { "--set-password", "alice" }, NoEnvironment).User);
        Assert.Equal(new UserCommand(UserCommand.Remove, "alice"), ServiceOptions.Parse(new[] { "--remove-user", "alice" }, NoEnvironment).User);
        Assert.Equal(new UserCommand(UserCommand.List, null), ServiceOptions.Parse(new[] { "--list-users" }, NoEnvironment).User);

        Assert.Throws<ArgumentException>(() => ServiceOptions.Parse(new[] { "--add-user" }, NoEnvironment));
        Assert.Throws<ArgumentException>(() => ServiceOptions.Parse(new[] { "--add-user", "a", "--list-users" }, NoEnvironment));
        Assert.Throws<ArgumentException>(() => ServiceOptions.Parse(new[] { "--trusted-proxy", "not-an-address" }, NoEnvironment));
    }
}
