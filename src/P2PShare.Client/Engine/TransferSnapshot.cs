using MonoTorrent.Client;

namespace P2PShare.Core.Engine;

/// <summary>One download or share as the window shows it.</summary>
public sealed record TransferSnapshot(
    string InfoHashHex,
    string Name,
    long TotalSize,
    double ProgressPercent,
    long DownloadRateBps,
    long UploadRateBps,
    int AvailablePeers,
    TorrentState State,
    string SavePath,
    bool IsSeedOnly,
    // Where this transfer's own files are: its folder for a multi-file torrent, else SavePath.
    // Empty until a magnet link's metadata has arrived.
    string Folder = "");
