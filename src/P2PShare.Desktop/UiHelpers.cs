using System.Diagnostics;
using Majorsilence.Forms;
using MonoTorrent.Client;
using P2PShare.Core.Engine;

namespace P2PShare.Desktop;

/// <summary>
/// A short confirmation shown in a tab's status line instead of a dialog the user has to dismiss.
/// The tab's UI timer reads it; it gives way to the normal text after a few seconds.
/// </summary>
internal sealed class Notice
{
    private static readonly TimeSpan Duration = TimeSpan.FromSeconds(6);
    private volatile string? _text;
    private DateTime _until;

    public void Show(string text)
    {
        _until = DateTime.UtcNow + Duration;
        _text = text;
    }

    public string Or(string fallback) => _text is { } text && DateTime.UtcNow < _until ? text : fallback;
}

internal static class Format
{
    public static string State(TorrentState state) => state switch
    {
        TorrentState.Downloading => "Downloading",
        TorrentState.Seeding => "Seeding",
        TorrentState.Hashing => "Checking",
        TorrentState.HashingPaused => "Checking (paused)",
        TorrentState.Metadata or TorrentState.FetchingHashes => "Fetching info",
        TorrentState.Paused => "Paused",
        TorrentState.Stopped => "Stopped",
        TorrentState.Stopping => "Stopping",
        TorrentState.Starting => "Starting",
        TorrentState.Error => "Error",
        _ => state.ToString(),
    };

    /// <summary>Time left at the current speed, or "-" when there is no meaningful figure.</summary>
    public static string TimeLeft(TransferSnapshot s)
    {
        if (s.State != TorrentState.Downloading || s.TotalSize <= 0 || s.DownloadRateBps <= 0 || s.ProgressPercent >= 100)
            return "-";

        var seconds = s.TotalSize * (100 - s.ProgressPercent) / 100 / s.DownloadRateBps;
        return seconds > TimeSpan.FromDays(99).TotalSeconds ? "-" : Duration(TimeSpan.FromSeconds(seconds));
    }

    public static string Duration(TimeSpan t) =>
        t.TotalDays >= 1 ? $"{(int)t.TotalDays}d {t.Hours}h"
        : t.TotalHours >= 1 ? $"{t.Hours}h {t.Minutes:00}m"
        : t.TotalMinutes >= 1 ? $"{t.Minutes}m {t.Seconds:00}s"
        : $"{Math.Max(1, t.Seconds)}s";
}

internal static class Shell
{
    /// <summary>
    /// Opens a folder in the file manager. Only ever a folder: names inside torrents come from
    /// strangers, and handing the shell a file path could run it.
    /// </summary>
    public static bool OpenFolder(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return false;

        // The trailing separator stops Windows resolving "name" to a "name.exe" sitting beside it.
        var folder = Path.GetFullPath(path);
        if (!Path.EndsInDirectorySeparator(folder)) folder += Path.DirectorySeparatorChar;

        try
        {
            Process.Start(new ProcessStartInfo { FileName = folder, UseShellExecute = true });
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>A transfer's own folder, or where it is being saved until that is known.</summary>
    public static string FolderOf(TransferSnapshot snapshot) =>
        string.IsNullOrWhiteSpace(snapshot.Folder) ? snapshot.SavePath : snapshot.Folder;

    /// <summary>Opens a transfer's own folder, falling back to where it is being saved.</summary>
    public static void OpenTransferFolder(TransferSnapshot snapshot)
    {
        if (!OpenFolder(snapshot.Folder) && !OpenFolder(snapshot.SavePath))
            MessageBox.Show($"There is no folder to open yet:\n{snapshot.SavePath}", "P2PShare");
    }

    /// <summary>Puts text on the clipboard; if that fails, shows it so it can be copied by hand.</summary>
    public static bool Copy(string text, string caption)
    {
        try
        {
            Clipboard.SetText(text);
            return true;
        }
        catch (Exception)
        {
            MessageBox.Show(text, caption);
            return false;
        }
    }
}
