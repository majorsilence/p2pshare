using System.Text;

namespace P2PShare.Core;

/// <summary>How names and sizes from torrents are shown, shared by the engine and the window.</summary>
public static class TorrentText
{
    public const int MaxNameLength = 300;

    public static string FormatSize(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double size = bytes;
        int unit = 0;
        while (size >= 1024 && unit < units.Length - 1) { size /= 1024; unit++; }
        return $"{size:0.##} {units[unit]}";
    }

    /// <summary>
    /// Strips control characters and bidirectional-override marks (a hostile name could otherwise
    /// make a result row render as a different, innocent-looking one), collapses runs of
    /// whitespace and caps the length. Falls back to <paramref name="fallback"/> if nothing is left.
    /// </summary>
    public static string SanitizeName(string? name, string fallback)
    {
        if (string.IsNullOrEmpty(name)) return fallback;

        var sb = new StringBuilder(Math.Min(name.Length, MaxNameLength));
        var lastWasSpace = true; // also trims leading whitespace
        foreach (var ch in name)
        {
            if (sb.Length >= MaxNameLength) break;
            if (IsBidiControl(ch)) continue;

            if (char.IsControl(ch) || char.IsWhiteSpace(ch))
            {
                if (!lastWasSpace) sb.Append(' ');
                lastWasSpace = true;
                continue;
            }

            sb.Append(ch);
            lastWasSpace = false;
        }

        while (sb.Length > 0 && sb[^1] == ' ') sb.Length--;
        return sb.Length == 0 ? fallback : sb.ToString();
    }

    private static bool IsBidiControl(char ch) =>
        ch is '‎' or '‏' or (>= '‪' and <= '‮') or (>= '⁦' and <= '⁩');
}
