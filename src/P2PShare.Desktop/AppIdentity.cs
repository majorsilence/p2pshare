using Majorsilence.Forms;
using Majorsilence.Forms.Drawing;

namespace P2PShare.Desktop;

/// <summary>The icon the operating system shows for the app's windows (title bar, taskbar, Dock).</summary>
internal static class AppIdentity
{
    private const string IconResource = "P2PShare.Desktop.p2pshare.ico";

    private static Icon? _icon;

    /// <summary>Gives a top-level window the app's icon.</summary>
    /// <remarks>
    /// The macOS menu bar still says "Avalonia Application": Majorsilence.Forms starts Avalonia
    /// internally without a name, and setting <c>Avalonia.Application.Current.Name</c> afterwards,
    /// even once the window is shown, does not change the title (tried on a macOS runner).
    /// </remarks>
    public static void Apply(Form form) => form.Icon = _icon ??= LoadIcon();

    internal static Icon LoadIcon()
    {
        using var stream = typeof(AppIdentity).Assembly.GetManifestResourceStream(IconResource)
            ?? throw new InvalidOperationException($"The {IconResource} resource is missing from the build.");
        return new Icon(stream);
    }
}
