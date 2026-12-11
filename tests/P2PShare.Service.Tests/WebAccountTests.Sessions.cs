using P2PShare.Service.Web;

namespace P2PShare.Service.Tests;

/// <summary>Sessions kept in the data folder, so a restart or an upgrade doesn't sign every browser out.</summary>
public partial class WebAccountTests
{
    private string SessionFile => Path.Combine(_dir, SessionStore.FileName);

    private SessionStore Sessions(FakeClock clock, List<string>? log = null) =>
        new(clock, file: SessionFile, log: log is null ? null : log.Add);

    [Fact]
    public void A_session_outlives_a_restart_and_the_file_holds_neither_the_token_nor_the_secret()
    {
        var clock = new FakeClock();
        var (token, created) = Sessions(clock).Create("alice", "stamp-1");

        var restarted = Sessions(clock).Validate(token);

        Assert.NotNull(restarted);
        Assert.Equal("alice", restarted!.User);
        Assert.Equal(created.Csrf, restarted.Csrf); // the page keeps the secret it was given
        Assert.Equal("stamp-1", restarted.Stamp);
        Assert.Equal(created.Created, restarted.Created);

        var text = File.ReadAllText(SessionFile);
        Assert.DoesNotContain(token, text, StringComparison.Ordinal);
        Assert.DoesNotContain(created.Csrf, text, StringComparison.Ordinal);
        Assert.Contains("alice", text, StringComparison.Ordinal);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(SessionFile));
    }

    [Fact]
    public void A_signed_out_or_revoked_session_stays_ended_after_a_restart()
    {
        var clock = new FakeClock();
        var sessions = Sessions(clock);
        var (out1, _) = sessions.Create("alice");
        var (a2, _) = sessions.Create("alice");
        var (a3, _) = sessions.Create("alice");
        var (b, _) = sessions.Create("bob");

        sessions.Revoke(out1);
        Assert.Equal(1, sessions.RevokeUser("alice", keepToken: a3));

        var restarted = Sessions(clock);
        Assert.Null(restarted.Validate(out1));
        Assert.Null(restarted.Validate(a2));
        Assert.NotNull(restarted.Validate(a3));
        Assert.NotNull(restarted.Validate(b));
        Assert.Equal(2, restarted.Count);
    }

    [Fact]
    public void A_restart_brings_back_no_session_that_has_expired_meanwhile()
    {
        var clock = new FakeClock();
        var sessions = Sessions(clock);
        var (idle, _) = sessions.Create("alice");
        clock.Advance(TimeSpan.FromHours(6));
        var (fresh, _) = sessions.Create("alice");

        clock.Advance(TimeSpan.FromHours(7)); // the first is 13 hours unused, the second 7
        var restarted = Sessions(clock);

        Assert.Null(restarted.Validate(idle));
        Assert.NotNull(restarted.Validate(fresh));

        // Seven days after login it ends however busy it is, restarts or not.
        for (var day = 0; day < 7; day++)
        {
            clock.Advance(TimeSpan.FromHours(11));
            Assert.NotNull(Sessions(clock).Validate(fresh));
            clock.Advance(TimeSpan.FromHours(11));
            Assert.NotNull(Sessions(clock).Validate(fresh));
        }
        clock.Advance(TimeSpan.FromHours(11));
        Assert.Null(Sessions(clock).Validate(fresh));
    }

    [Fact]
    public void Use_is_written_down_now_and_then_not_on_every_request()
    {
        var clock = new FakeClock();
        var sessions = Sessions(clock);
        var (token, _) = sessions.Create("alice");
        var written = File.ReadAllText(SessionFile);

        for (var i = 0; i < 9; i++)
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            Assert.NotNull(sessions.Validate(token));
        }
        Assert.Equal(written, File.ReadAllText(SessionFile)); // nine minutes of polling, no writes

        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.NotNull(sessions.Validate(token));
        Assert.NotEqual(written, File.ReadAllText(SessionFile));

        // What was saved is what a restart goes by: used ten minutes in, so it lasts until 12 hours after that.
        clock.Advance(TimeSpan.FromHours(11) + TimeSpan.FromMinutes(59));
        Assert.NotNull(Sessions(clock).Validate(token));
    }

    [Fact]
    public void A_damaged_file_signs_everyone_out_says_so_and_is_replaced()
    {
        File.WriteAllText(SessionFile, "{ not json");
        var log = new List<string>();
        var clock = new FakeClock();

        var sessions = Sessions(clock, log);
        Assert.Equal(0, sessions.Count);
        Assert.Contains(log, line => line.Contains("sign in again", StringComparison.Ordinal));

        var (token, _) = sessions.Create("alice");
        Assert.NotNull(Sessions(clock).Validate(token));
    }

    [Fact]
    public void Saved_entries_that_this_store_could_not_have_written_are_dropped()
    {
        var clock = new FakeClock();
        var now = clock.GetUtcNow();
        static string KeyOf(string token) =>
            Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)));
        static string Entry(string key, string user, DateTimeOffset created, DateTimeOffset seen) =>
            $"{{\"key\":\"{key}\",\"user\":\"{user}\",\"stamp\":\"\",\"created\":\"{created:O}\",\"lastSeen\":\"{seen:O}\"}}";
        File.WriteAllText(SessionFile, "{\"version\":1,\"sessions\":[" + string.Join(",",
            Entry(KeyOf("good"), "alice", now, now),
            Entry("not base64!", "bob", now, now),
            Entry(Convert.ToBase64String(new byte[16]), "bob", now, now), // not a SHA-256
            Entry(KeyOf("bad-name"), "Bad Name", now, now),
            Entry(KeyOf("backwards"), "carol", now, now.AddHours(-1)), // used before it was made
            Entry(KeyOf("future"), "dave", now.AddDays(30), now.AddDays(30)), // made after a clock went back
            "null") + "]}");

        var restarted = Sessions(clock);

        Assert.Equal(1, restarted.Count);
        Assert.Equal("alice", restarted.Validate("good")!.User);
        foreach (var token in new[] { "bad-name", "backwards", "future" }) Assert.Null(restarted.Validate(token));
    }

    [Fact]
    public void Without_a_file_sessions_are_kept_in_memory_as_before()
    {
        var clock = new FakeClock();
        var (token, _) = new SessionStore(clock).Create("alice");

        Assert.False(File.Exists(SessionFile));
        Assert.Null(new SessionStore(clock).Validate(token));
    }

    [Fact]
    public void A_session_can_be_given_a_new_stamp_and_keeps_it_through_a_restart()
    {
        var clock = new FakeClock();
        var sessions = Sessions(clock);
        var (token, _) = sessions.Create("alice", "old");

        sessions.Restamp(token, "new");

        Assert.Equal("new", sessions.Validate(token)!.Stamp);
        Assert.Equal("new", Sessions(clock).Validate(token)!.Stamp);
    }

    [Fact]
    public void A_users_stamp_changes_with_every_password_and_is_gone_with_the_user()
    {
        var users = Store();
        users.Add("alice", Password);
        var first = users.Stamp("Alice");

        Assert.NotNull(first);
        Assert.Equal(first, users.Stamp("alice"));
        Assert.Equal(first, Store().Stamp("alice")); // the same from another process

        users.SetPassword("alice", Password); // the same password again still gets a new salt
        var second = users.Stamp("alice");
        Assert.NotEqual(first, second);

        Store().Remove("alice");
        Assert.Null(users.Stamp("alice"));
        users.Add("alice", Password);
        Assert.NotEqual(second, users.Stamp("alice"));
        Assert.Null(users.Stamp("nobody"));
    }
}
