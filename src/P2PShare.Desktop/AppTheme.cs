using Majorsilence.Forms;

namespace P2PShare.Desktop;

/// <summary>
/// The window's look: <c>p2pshare.css</c> (embedded in the assembly, so the same sheet ships on the
/// desktop and in the browser) loaded into Majorsilence.Forms' theme. A sheet that can't be applied
/// (a framework that no longer takes a property, say) leaves the built-in theme and says so once;
/// it never stops the window from opening.
/// </summary>
internal static class AppTheme
{
    /// <summary>The embedded sheet's name; both heads embed <c>p2pshare.css</c> under it.</summary>
    internal const string ResourceName = "P2PShare.Desktop.p2pshare.css";

    /// <summary>What <see cref="UiState.ColorScheme"/> can hold; anything else means the first.</summary>
    internal static readonly string[] ColorSchemes = { "System", "Light", "Dark" };

    private static bool _loaded;

    /// <summary>
    /// For editing the look without rebuilding: a desktop window started with this set to a .css file
    /// uses that file instead of the embedded sheet (a browser has no environment).
    /// </summary>
    internal const string FileEnvironmentVariable = "P2PSHARE_THEME_FILE";

    /// <summary>The sheet's text as it is embedded, or null if this assembly doesn't carry it.</summary>
    internal static string? ReadEmbeddedSheet()
    {
        using var stream = typeof(AppTheme).Assembly.GetManifestResourceStream(ResourceName);
        if (stream is null) return null;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static string? ReadSheet() =>
        !OperatingSystem.IsBrowser() && Environment.GetEnvironmentVariable(FileEnvironmentVariable) is { Length: > 0 } path
            ? File.ReadAllText(path)
            : ReadEmbeddedSheet();

    /// <summary>
    /// Loads the sheet the first time a window is built, and follows the saved appearance (System, Light
    /// or Dark) every time. Must run before the first control is made, on the UI thread.
    /// </summary>
    public static void Apply(string? colorScheme)
    {
        SetColorScheme(colorScheme);
        if (_loaded) return;
        _loaded = true;

        string? css = null;
        string? problem = null;
        try { css = ReadSheet(); }
        catch (Exception ex) { problem = ex.Message; } // an unreadable P2PSHARE_THEME_FILE
        if (problem is null) TryLoad(css, out problem);
        if (problem is not null)
            Console.Error.WriteLine($"P2PShare: the window theme could not be applied ({problem}); using the built-in theme.");
    }

    /// <summary>
    /// Loads a sheet; false, with the reason, if it can't be. A sheet with errors applies nothing
    /// (<c>LoadFromCss</c> refuses it whole), so the window keeps whatever theme it had.
    /// </summary>
    internal static bool TryLoad(string? css, out string? problem)
    {
        problem = null;
        try
        {
            if (css is null) throw new InvalidOperationException($"the resource {ResourceName} is missing");
            Theme.LoadFromCss(css);
            return true;
        }
        catch (Exception ex)
        {
            problem = ex.Message;
            return false;
        }
    }

    /// <summary>Switches between following the system and a fixed light or dark; takes effect at once.</summary>
    public static void SetColorScheme(string? name)
    {
        try
        {
            Theme.ColorScheme = Normalize(name) switch
            {
                "Light" => ThemeColorScheme.Light,
                "Dark" => ThemeColorScheme.Dark,
                _ => ThemeColorScheme.System,
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"P2PShare: the appearance could not be changed ({ex.Message}).");
        }
    }

    /// <summary>The name in <see cref="ColorSchemes"/> that <paramref name="name"/> means (a hand-edited setting can say anything).</summary>
    internal static string Normalize(string? name) =>
        ColorSchemes.FirstOrDefault(s => string.Equals(s, name, StringComparison.OrdinalIgnoreCase)) ?? ColorSchemes[0];
}
