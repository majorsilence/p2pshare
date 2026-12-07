using P2PShare.Core;
using P2PShare.Core.Api;

// What only the desktop build has: constructors for a window with the engine inside it, and a test
// helper that blocks. They live apart from the rest of the UI code because the browser build
// (P2PShare.Web) compiles that code without the engine and without a thread to block.

namespace P2PShare.Desktop
{
    public sealed partial class MainForm
    {
        public MainForm(P2PShareService service) : this(new LocalClient(service)) { }
    }
}

namespace P2PShare.Desktop.Tabs
{
    public sealed partial class SearchTab
    {
        public SearchTab(P2PShareService service) : this(new LocalClient(service)) { }

        /// <summary>Runs <see cref="Tick"/> until nothing is outstanding. For tests (it blocks, which a browser can't).</summary>
        internal bool WaitForResults(TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                Tick();
                if (_pending is null && _typingDue is null) return true;
                Thread.Sleep(20);
            }
            return false;
        }
    }

    public sealed partial class DownloadsTab
    {
        public DownloadsTab(P2PShareService service) : this(new LocalClient(service)) { }
    }

    public sealed partial class LibraryTab
    {
        public LibraryTab(P2PShareService service) : this(new LocalClient(service)) { }
    }

    public sealed partial class NetworkTab
    {
        public NetworkTab(P2PShareService service) : this(new LocalClient(service)) { }
    }

    public sealed partial class SettingsTab
    {
        public SettingsTab(P2PShareService service) : this(new LocalClient(service)) { }
    }
}
