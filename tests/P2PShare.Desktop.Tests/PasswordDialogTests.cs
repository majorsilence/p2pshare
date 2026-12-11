using Majorsilence.Forms;
using Majorsilence.Forms.Headless;
using P2PShare.Core;
using P2PShare.Core.Api;
using P2PShare.Core.Settings;
using P2PShare.Desktop;
using P2PShare.Desktop.Dialogs;

namespace P2PShare.Desktop.Tests;

/// <summary>File > Change password, which only a browser's window has.</summary>
public class PasswordDialogTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "p2pshare-ui-tests", Guid.NewGuid().ToString("N"));

    static PasswordDialogTests() => HeadlessRenderer.Use();

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private P2PShareService NewService()
    {
        var settings = AppSettings.Load(_dir);
        settings.DownloadsDirectory = Path.Combine(_dir, "downloads");
        settings.CrawlerPort = 0;
        settings.ListenPort = 0;
        settings.DhtPort = 0;
        settings.Trackers = new List<string>();
        return new P2PShareService(settings, enableNetwork: false);
    }

    private static IEnumerable<string> FileMenu(MainForm form) =>
        form.MainMenuStrip!.Items.OfType<ToolStripMenuItem>().First().DropDownItems.OfType<ToolStripMenuItem>().Select(i => i.Text.Replace("&", ""));

    private static (TextBox Current, TextBox New, TextBox Again) Fields(PasswordDialog dialog)
    {
        var boxes = dialog.Controls.OfType<TextBox>().ToList();
        Assert.Equal(3, boxes.Count);
        return (boxes[0], boxes[1], boxes[2]);
    }

    [Fact]
    public async Task Only_a_browsers_window_offers_to_change_the_password()
    {
        await using var service = NewService();
        using (var window = new MainForm(service))
            Assert.DoesNotContain("Change password...", FileMenu(window));

        using var browser = new MainForm(new LocalClient(service), signOut: () => Task.CompletedTask, changePassword: (_, _) => Task.CompletedTask);
        Assert.Equal(new[] { "Change password...", "Sign out" }, FileMenu(browser));
    }

    [Theory]
    [InlineData(360, 640)]
    [InlineData(390, 800)]
    [InlineData(1280, 800)]
    public async Task The_dialog_fits_the_screen_and_hides_what_is_typed(int width, int height)
    {
        await using var service = NewService();
        service.Settings.Ui.WindowWidth = width;
        service.Settings.Ui.WindowHeight = height;
        using var form = new MainForm(new LocalClient(service), signOut: () => Task.CompletedTask, changePassword: (_, _) => Task.CompletedTask);
        HeadlessRenderer.CapturePng(form, width, height);
        var tab = Assert.Single(form.Controls.OfType<TabControl>()).TabPages[0].Controls[0];

        var size = Ask.Fitting(tab, 420, PasswordDialog.PreferredHeight);
        using var dialog = new PasswordDialog((_, _) => Task.CompletedTask, size);
        HeadlessRenderer.CapturePng(dialog, size.Width, size.Height);

        Assert.True(size.Width <= Math.Max(280, width - 16));
        foreach (Control control in dialog.Controls)
        {
            Assert.True(control.Left >= 0 && control.Right <= size.Width, $"{control.GetType().Name} \"{control.Text}\" runs off the side at {width}px ({control.Right} > {size.Width}).");
            Assert.True(control.Bottom <= size.Height, $"{control.GetType().Name} \"{control.Text}\" runs off the bottom at {width}px.");
        }
        var (current, replacement, again) = Fields(dialog);
        Assert.All(new[] { current, replacement, again }, box => Assert.True(box.UseSystemPasswordChar));
    }

    [Fact]
    public async Task A_refusal_is_shown_and_the_dialog_stays_open_and_a_success_closes_it()
    {
        var calls = new List<(string, string)>();
        var refuse = true;
        using var dialog = new PasswordDialog((current, replacement) =>
        {
            calls.Add((current, replacement));
            return refuse ? Task.FromException(new ShareClientException("The current password is not right.")) : Task.CompletedTask;
        }, new System.Drawing.Size(360, PasswordDialog.PreferredHeight));
        var (current, replacement, again) = Fields(dialog);

        await dialog.SubmitAsync();
        Assert.Contains("Fill in", dialog.Problem, StringComparison.Ordinal);

        current.Text = "old password!";
        replacement.Text = "new password one";
        again.Text = "new password two";
        await dialog.SubmitAsync();
        Assert.Contains("not the same", dialog.Problem, StringComparison.Ordinal);
        Assert.Empty(calls); // nothing was sent

        again.Text = "new password one";
        await dialog.SubmitAsync();
        Assert.Equal(("old password!", "new password one"), Assert.Single(calls));
        Assert.Equal("The current password is not right.", dialog.Problem);
        Assert.NotEqual(DialogResult.OK, dialog.DialogResult);

        refuse = false;
        await dialog.SubmitAsync();
        Assert.Equal(2, calls.Count);
        Assert.Equal(DialogResult.OK, dialog.DialogResult);
    }
}
