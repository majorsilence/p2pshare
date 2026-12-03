using Majorsilence.Forms;
using P2PShare.Core;
using P2PShare.Core.Api;
using P2PShare.Core.Settings;
using P2PShare.Desktop.Dialogs;

namespace P2PShare.Desktop;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        Session session;
        try
        {
            var options = StartupOptions.Parse(args, Environment.GetEnvironmentVariable);
            session = Startup.OpenAsync(options, AppSettings.DefaultAppDataDirectory()).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is ArgumentException or ShareClientException or InvalidOperationException)
        {
            Application.Run(new StartupProblemForm(ex.Message));
            return 1;
        }

        try
        {
            Application.Run(new MainForm(session.Client));
        }
        finally
        {
            // Best effort: closing the window must never hang on the network stack.
            try { session.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(30)); }
            catch (AggregateException) { }
        }
        return 0;
    }
}
