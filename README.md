# P2PShare

A file-sharing client in the spirit of the late-90s/2000s era — Napster, Kazaa, eMule — rebuilt on
the BitTorrent mainline DHT instead of a central server. There is no index you connect to and no
company running it: **search results come from a local index this app builds itself**, by joining
the public DHT and watching real traffic pass through it.

Built with [Majorsilence.Forms](https://forms.majorsilence.com/) (a WinForms-compatible, Avalonia/
Uno/GTK4-backed cross-platform UI toolkit — desktop today, with Android/iOS/WebAssembly heads the
same codebase can target) and [MonoTorrent](https://github.com/alanmcgovern/monotorrent) (the
BitTorrent engine: real DHT peer discovery, magnet links, piece transfer, torrent creation).

## How search actually works

Classic Napster/Kazaa/eMule each had their own kind of central or semi-central index. This app has
none. Instead:

1. **`P2PShare.Core/Dht/DhtCrawler.cs`** is a small, self-contained Mainline DHT (BEP 5) node. It
   bootstraps from the public routers (`router.bittorrent.com`, etc.), does random-walk lookups to
   learn more of the network, and gets info-hashes in two ways, which is the actual search
   mechanism:
   - It **asks nodes for samples** (BEP 51, `sample_infohashes`): a node that implements this
     extension answers with a random sample of the info-hashes it stores. The crawler sends the
     question, so the answer comes back through any home router or NAT with nothing forwarded; in
     testing behind a double NAT about a third of the nodes asked answered.
   - It **passively observes the `get_peers` and `announce_peer` queries other real nodes send it**.
     Each carries an info-hash that is active somewhere right now, which is also what tells popular
     torrents from obscure ones. These only arrive if the crawler's UDP port is reachable from
     outside (see the limitations below).

   This is the family of techniques open-source DHT indexers such as
   [magnetico](https://github.com/boramalper/magnetico) use; it needs no cooperation from anyone and
   scrapes no website.
2. For each newly seen info-hash, **`P2PShare.Core/Engine/TorrentEngine.cs`** asks MonoTorrent to
   resolve its real metadata (name, file list, size) over the ordinary BitTorrent wire protocol
   (BEP 9 `ut_metadata`), using whatever peers MonoTorrent's own DHT lookup (and the trackers, see
   below) finds for that hash. Up to 48 lookups run at once, each given up on after 12 seconds, and
   the engine's connection limits are raised to match; with the defaults they queue behind each other
   and mostly time out. Most hashes still time out - that just means nothing is reachable for that
   swarm; about one lookup in ten resolves (see "How fast the index grows").
3. Anything resolved is written to a local SQLite database with an FTS5 full-text index
   (**`P2PShare.Core/Search/SearchIndex.cs`**). The Search tab queries this database. Nothing about
   a search ever leaves your machine.
4. Picking a result adds its magnet link to the real download engine, which fetches it from the
   swarm over DHT-discovered peers like any BitTorrent client.

### Ranking and de-duplication

With a query typed, search results are ordered by seeder count (see below): torrents with seeders
first, then those not yet checked, then those trackers know nobody for. With an empty box the list
shows the most recently seen. Either way a column header overrides it. Ties go to how often a torrent has been *seen* -
every `get_peers`/`announce_peer` the crawler observes for an already-indexed hash bumps that counter
(batched, flushed every few seconds). A hash that a node merely handed over as a sample only shows the
torrent exists and doesn't raise its count. A hash that was observed but couldn't be resolved is
retried after six hours rather than written off for the session, and the "already tried" bookkeeping
is size-capped so a long-running crawler's memory stays flat. Torrent names come from strangers, so
they're stripped of control and bidirectional-override characters and length-capped before being
stored or shown.

The index is a SQLite file, `search.db`, in the app's data folder. It persists between runs, and a
hash that is already in it is not looked up again. A database from an earlier version is upgraded
when it is opened.

### How fast the index grows

The crawler hears of about 70,000 info-hashes an hour but can resolve only a few thousand, so the
lookup queue is always full and the lookups are the bottleneck. Measured on a home connection behind
a double NAT, with a throwaway copy of the engine and a temporary data folder (single runs, so treat
differences under about 30% as noise):

| Lookups at once / timeout / connecting at once | Indexed per hour | Peak process memory |
| --- | --- | --- |
| 32 / 25 s / 64 (the old settings) | 720 (30 minutes); 640-850 (8 minutes) | 77 MB |
| 64 / 12 s / 64 | 1,600 | 126 MB |
| **48 / 12 s / 96 (now)** | **1,630** (30 minutes); 1,790 (8 minutes) | 255-281 MB |
| 64 / 12 s / 128 | 2,200 (30 minutes, twice: 2,194 and 2,160) | 134-442 MB |
| 64 / 12 s / 256 | 2,800 | 402 MB |
| 128 / 12 s / 256 | 2,600-4,500 | 444-551 MB |

What the measurements showed:

- A lookup that resolves does so fast (median 3 s, 90% within 8 s; none took more than 12 s), while
  every failure runs to the full timeout. So a long timeout mostly keeps workers waiting, and cutting
  it from 25 s to 12 s about doubled the number of tries for the cost of a few late successes.
- The number of connections being opened at once is the next limit, and MonoTorrent's default of 8 is
  far below it. At the default of 96 the router saw at most about 100 half-open and 117 total TCP
  connections, and never more than 13 established ones; at 128, about 130 and 150. CPU stayed around
  1%.
- About one lookup in ten resolves (one in seven with the old settings), so more tries is what speeds
  up growth.
- Memory is the cost: the process grew to 255-281 MB at the default, from 77 MB (the tracked heap
  itself stays at 35-180 MB; the rest is buffers and sockets the engine holds on to).
- Faster settings exist but are not the default, because of the spin described under the limitations
  below: with 128 lookups at once the torrent engine twice stopped responding after about six
  minutes (one thread at 100% of a core, memory climbing, shutdown never finishing), and 64 / 12 s /
  128 did the same in one of two 30-minute runs. The default ran 30 minutes without it. More than 64
  lookups at once is not accepted.

These are options in `settings.json` (not on the Settings tab) and apply at the next start:
`LookupWorkers` (1-64), `LookupTimeoutSeconds` (5-120), `MaxHalfOpenConnections` and
`MaxConnections`. They are the engine's limits, so downloads share them. If your router struggles
with the connection count, lower `MaxHalfOpenConnections` first; the old behaviour is 32, 25, 64, and
64, 12, 128 is the fast end (about three times the old rate, with the spin risk).

### Seeder counts

The Seeds and Leechers columns come from tracker *scrapes* (BEP 15 for UDP, BEP 48 for HTTP), which
read a tracker's counters without joining the swarm. Every 15 seconds the app asks about one batch of
up to 70 indexed torrents - new ones first, then those not checked for 30 minutes - and keeps the
highest figure any tracker gives. `-` means not checked yet; `0` means the trackers know of nobody,
which doesn't rule out finding peers over the DHT.

This runs on its own schedule and is never triggered by a search, so searches still stay on your
machine. It does tell the trackers which torrents are in your index; untick "Show seeder counts" on
the Settings tab to stop that.

### Categories

Each torrent is labelled Video, TV, Music, Books, Software, Games, Images, Adult or Other, mainly by
which kind of file holds most of its bytes, with the name as a tie-breaker
(**`Search/ContentClassifier.cs`**). The Search tab can filter on the label, and **Hide adult** is on
by default. It is a guess from text written by strangers: expect some mistakes in both directions,
and don't rely on it as a safety filter.

### Trackers

Downloads and the torrents you share also use BitTorrent trackers, as a speed-up on top of the DHT.
Six long-running public ones are built in (each answered a UDP handshake when the list was put
together). Edit the list on the Settings tab: one `udp://`, `http://` or `https://` URL per line, `#`
for comments, empty for DHT only. Edits apply to the next download, share or lookup. Trackers are
added to magnet links and to `.torrent` downloads (never to private torrents) and are written into
the `.torrent` file of anything you share.

By default a few of them (each lookup asks at most four, chosen at random) are also asked for peers
when a search lookup needs a torrent's metadata, which finds more of them than the DHT alone. With
many lookups running at once that adds up to about fifteen announces a second spread over the list
(a few per tracker per second), and a
lookup contacts the tracker by itself, so the tracker sees your address for torrents you never chose
to download; untick the option on the Settings tab if you would rather not.

## Project layout

```
src/
  P2PShare.Core/              Engine library, no UI dependency
    Dht/DhtCrawler.cs         Mainline DHT node + passive info-hash observation
    Dht/NodeId.cs             160-bit DHT node/info-hash type
    Engine/TorrentEngine.cs   MonoTorrent wrapper: metadata fetch, download, seed, torrent creation
    Engine/DownloadSource.cs  Parses what the user typed/picked: magnet, bare info-hash, or .torrent path
    Net/PortMapper.cs         Asks the router (UPnP / NAT-PMP) to forward the crawler's UDP port
    Net/TrackerList.cs        Built-in, user-editable list of tracker announce URLs
    Net/TrackerScraper.cs     Seeder/leecher counts from UDP and HTTP tracker scrapes
    Search/SearchIndex.cs     SQLite + FTS5 local search index (thread-safe)
    Search/ContentClassifier.cs  Guesses each torrent's category
    Settings/AppSettings.cs   JSON-persisted settings, saved atomically; remembers downloads and shares
    Util/ExpiringSet.cs       Size-capped, time-limited "seen recently" set
    P2PShareService.cs        Wires the crawler -> metadata resolver -> search index together
  P2PShare.Desktop/            Majorsilence.Forms UI (desktop today; see "Other platforms" below)
    MainForm.cs                Shell: menu, status bar, tab strip
    Tabs/SearchTab.cs           Query box + results list + download/copy-magnet
    Tabs/DownloadsTab.cs        Active transfers: progress, speed, pause/resume/remove
    Tabs/LibraryTab.cs          Folders/files you're sharing (seeding), with Stop Sharing
    Tabs/NetworkTab.cs          Crawler stats + live activity log
    Tabs/SettingsTab.cs         Download folder, bandwidth limits, ports
tests/
  P2PShare.Core.Tests/        Offline tests: crawler over loopback UDP, index, settings, service
  P2PShare.Desktop.Tests/     UI smoke tests on Majorsilence.Forms' offscreen (headless) backend
```

## Running it

Requires the .NET 10 SDK.

```bash
dotnet build
dotnet run --project src/P2PShare.Desktop
```

Everything (settings, the search database, torrent fast-resume/cache data) lives under
`~/.p2pshare/`. Set the `P2PSHARE_HOME` environment variable to keep it somewhere else (handy for
a portable install or for running a second, isolated copy). Downloaded and shared files default to
`~/P2PShare Downloads/`, changeable in Settings.

Downloads you add and folders you share are remembered and resume the next time the app starts;
**Remove** (Downloads) and **Stop Sharing** (Library) make it forget them again without touching
your files. If the crawler's UDP port is already taken, the app still starts - the Network tab's
activity log says so, and downloads and sharing keep working.

### Using the window

- **Search** runs as you type. Click a column header to sort the whole index by it, click again to
  reverse, and a third time for the default order. **Show files...** lists what is inside a result
  before you download it. The list stops refreshing while you are scrolled down.
- **Downloads** shows the time left. Double-click a transfer to open its folder. **Add Magnet...**
  fills itself in if a magnet link is on the clipboard.
- **Library** and **Downloads** can copy a magnet link, so you can hand a share to someone. A link
  copied for a download leaves trackers out, because a tracker address can contain a private key.
- Keys: **Ctrl+F** search, **Enter** download the selected result, **Esc** clear the search box,
  **F5** refresh, **Delete** remove a transfer (it asks first).
- The window size, tab, category, "Hide adult" and sort order are remembered.

## Tests

```bash
dotnet test
```

The suite needs no network. `DhtCrawler` is exercised by sending it hand-built KRPC datagrams over
loopback (ping, `find_node`, `get_peers`, `announce_peer`, plus garbage and malformed input), the
search index against hostile query/name input, concurrent writers and a database created by the
first release, and `P2PShareService` end to end with DHT/UPnP/LAN discovery switched off
(`enableNetwork: false`). The UI tests build every tab on the offscreen backend and render it to a
PNG; set `P2PSHARE_UI_SNAPSHOTS` to a folder to keep those images.

## Known limitations / next steps

- **Lookups limit how fast the index grows.** The crawler finds far more info-hashes than can be
  looked up: in a five-minute measurement about 16 new ones a second against about 1.5 lookups a
  second, so most are never tried. A two-day run indexed about 1,300 torrents an hour.
- **The index is never pruned.** After two days it held about 66,000 torrents in 280 MB, and it only
  grows. Planned: a size or age limit in Settings and a "Prune now" button, always keeping anything
  you are downloading or sharing.
- **Metadata hit-rate.** Resolution relies on MonoTorrent finding peers for each hash. The
  `announce_peer` observation already carries the announcing peer's address and port, which could be
  handed to the engine as a direct hint (as magnetico does) - this would resolve far more torrents.
- **Intermittent DHT-thread spin under heavy lookups.** At 64-128 lookups at once, some runs (4 of
  about 20; none in the 30-minute run at the default 48) ended up with one thread at 100% of a core and memory several times higher than normal.
  Lookups kept working through it, but the engine then needed its 8-second shutdown limit. A stack
  dump of the spinning thread shows it is MonoTorrent's own DHT message-loop thread, stuck in one long
  chain of `GetPeersTask` / `SendQueryAsync` continuations, so it looks like that single thread being
  saturated by the many concurrent peer searches rather than anything in this app. Lower
  `LookupWorkers` (see "How fast the index grows") if you see it.
- **Shares are re-hashed at every start.** A resumed share rebuilds its `.torrent` from the files;
  large libraries should reuse the cached one when sizes and timestamps still match.
- **Search covers torrent names only**, not the file names inside a torrent.
- **Popularity needs a reachable crawler port.** Sampling finds torrents with no open port, but the
  "Seen" counts come from queries other nodes send the crawler, and those only arrive if its UDP
  port is reachable from outside. At start-up the app asks the router to forward it (UPnP and
  NAT-PMP) and takes the mapping out again on exit; the Network tab's log says what happened. That
  cannot help when the router itself sits behind another NAT (an ISP modem) or the ISP shares one
  address between customers - the log says so. Forward the UDP port on every device in the chain by
  hand, or put the ISP modem in bridge mode.
- **Sampling depends on other nodes.** BEP 51 is a draft and only some nodes implement it; the
  Network tab shows how many were asked, how many answered and how many info-hashes came back.
- **The UI was verified headlessly**, not by clicking through a real Avalonia window.
- **No headless mode yet.** The engine only runs inside the desktop app. Planned: run it as a systemd
  service on Linux or a Windows service on a server, and let the desktop app connect to a running
  service instead of running everything itself. That connection will need a token and loopback-only
  listening by default.

## Other platforms ("progressive desktop/mobile")

The UI code in `P2PShare.Desktop` is plain Majorsilence.Forms — the same `Form`/`Control` code runs
on whichever backend hosts it. This build only wires up the desktop (Avalonia) head, since that's
what this environment could install and test. To add the other heads the framework supports:

```bash
dotnet new install Majorsilence.Forms.Templates
dotnet new majorsilenceforms --IncludeAndroid --IncludeWasm --IncludeiOS
```

...and point the generated Android/WASM/iOS head projects at `P2PShare.Core` and the `Tabs/*`
classes instead of writing new UI. Per the framework's own compatibility notes (as of this build):
WebAssembly is the most mature non-desktop target ("Working"), Android is "Growing" (boots, touch
works, keyboard/rotation less exercised), iOS is "Early" (compiles, not yet run on a device).

## A note on this build's environment

This was built in a network-sandboxed cloud container whose firewall only allows a fixed allowlist
of named hosts (for `apt`, NuGet, GitHub, etc.) — it has no path for raw UDP/TCP to arbitrary,
unpredictable IP addresses, which is exactly what DHT and BitTorrent peer traffic need (you can't
"allowlist" peers you haven't discovered yet). So:

- **Verified working live, in this environment:** package restore and build, the whole UI (every
  tab, screenshotted end-to-end), torrent creation and local seeding (real SHA-1 piece hashing,
  real MonoTorrent state transitions to `Seeding`), the SQLite/FTS5 search index, and graceful
  handling of unreachable info-hashes (timeouts return cleanly, nothing crashes).
- **Not reachable from this environment, by its network design, not a bug in the app:** actually
  bootstrapping onto the public DHT, observing real `get_peers`/`announce_peer` traffic, and
  fetching metadata or pieces from real internet peers. Run it on a normal machine (your desktop,
  not a locked-down cloud sandbox) and that part lights up — a BitTorrent client is simply the
  wrong kind of thing to run somewhere that can't make arbitrary outbound connections.

## Legal note

This is general-purpose BitTorrent/DHT software — the same dual-use nature as any BitTorrent client
(qBittorrent, Transmission) or open-source DHT indexer (magnetico). It doesn't fetch content from
anywhere except the peers that happen to be sharing a given info-hash, and it doesn't distinguish
infringing from non-infringing content any more than a web browser distinguishes legal from illegal
web pages. What you search for, download, and share with it is your responsibility — follow
copyright law in your jurisdiction.
