using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using Majorsilence.Forms;
using P2PShare.Core.Api;
using P2PShare.Desktop;
using Timer = Majorsilence.Forms.Timer;

[assembly: SupportedOSPlatform("browser")]

namespace P2PShare.Web;

/// <summary>
/// Starts the window in a browser. The service only hands these files to a signed-in browser, so the
/// session cookie is already there; this connects with it, and sends the page to sign in when the
/// session is gone.
/// </summary>
internal static class Program
{
    private const string UiStorageKey = "p2pshare-ui";

    private static async Task Main(string[] args)
    {
        var page = new Uri(args[0]); // main.js passes the page's address
        var origin = new Uri(page.GetLeftPart(UriPartial.Authority) + "/");

        RemoteClient client;
        try
        {
            client = await RemoteClient.ConnectSessionAsync(origin, Page.Load(UiStorageKey), state => Page.Store(UiStorageKey, state));
        }
        catch (SignedOutException)
        {
            Page.Navigate("/login");
            return;
        }
        catch (ShareClientException ex)
        {
            Page.Problem(ex.Message);
            return;
        }

        await Application.RunBrowserAsync(() => MakeWindow(client));
    }

    private static MainForm MakeWindow(RemoteClient client)
    {
        var window = new MainForm(client, signOut: async () =>
        {
            try { await client.SignOutAsync(); }
            catch (ShareClientException) { /* already signed out, or unreachable: the sign-in page says which */ }
            Page.Navigate("/login");
        }, changePassword: client.ChangePasswordAsync);

        // A browser tab closes without warning, so the window's state is kept as it goes. A session that
        // ended (idle too long, signed out elsewhere, the service restarted) goes back to sign in.
        var timer = new Timer { Interval = 2000 };
        timer.Tick += (_, _) =>
        {
            if (client.SessionEnded)
            {
                timer.Stop();
                Page.Navigate("/login");
                return;
            }
            window.SaveUiState();
        };
        timer.Start();
        return window;
    }
}

/// <summary>The few things asked of the page itself; main.js provides them.</summary>
internal static partial class Page
{
    [JSImport("load", "page")]
    internal static partial string Load(string key);

    [JSImport("store", "page")]
    internal static partial void Store(string key, string value);

    [JSImport("navigate", "page")]
    internal static partial void Navigate(string path);

    [JSImport("problem", "page")]
    internal static partial void Problem(string message);
}
