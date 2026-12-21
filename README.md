# P2PShare

A file-sharing client in the spirit of the late-90s/2000s era — Napster, Kazaa, eMule — rebuilt on
the BitTorrent mainline DHT instead of a central server. There is no index you connect to and no
company running it: **search results come from a local index this app builds itself**, by joining
the public DHT and watching real traffic pass through it.

Built with [Majorsilence.Forms](https://forms.majorsilence.com/) (a WinForms-compatible, Avalonia/
Uno/GTK4-backed cross-platform UI toolkit — desktop today, with Android/iOS/WebAssembly heads the
same codebase can target) and [MonoTorrent](https://github.com/alanmcgovern/monotorrent) (the
BitTorrent engine: real DHT peer discovery, magnet links, piece transfer, torrent creation).

The same window runs on the desktop and in a web browser: the headless service can serve it as a web
page, behind a login, for phones, tablets and computers (see [From a browser](#from-a-browser)).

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

   A peer that announced the torrent to the crawler (`announce_peer`) is handed straight to that
   torrent's lookup, so it needn't be found first. Only announces carrying the token the crawler gave
   that same address count, which proves the address is really the sender's. MonoTorrent's
   metadata-only lookup can't be given peers directly, but it does ask the trackers in its magnet
   link, so a lookup with such peers lists a tracker on 127.0.0.1 that only this process uses
   (**`Net/HintTracker.cs`**) and that answers with them.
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
| 64 / 12 s / 256 | 2,600-3,050 (four runs) | 133-461 MB |
| 128 / 12 s / 256 | 4,500 (three runs: 4,479-4,516) | 551-574 MB |
| 128 / 12 s / 256 on MonoTorrent 3.9.0-alpha | 5,400-6,400 (two 15-minute runs) | 224-228 MB |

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
  below: with 128 lookups at once and 256 connecting, the torrent engine got stuck in all three runs,
  about six minutes in (one thread at 100% of a core, memory climbing, shutdown running into its
  limit). At 64 lookups, two of eight runs did the same. The default (48) ran 30 minutes without it.
  More than 64 lookups at once is not accepted.
- The pre-release MonoTorrent 3.9.0-alpha (June 2026) did not get stuck in two 15-minute runs at 128
  lookups, used about 1.5% CPU against 7%, and indexed more with the same code (last row).
  Measured again on 5 December (10-minute runs, with peer hints): 2,740 an hour at 48/12 s/96
  against 1,627 on 3.0.2, 4,104 at 64/12 s/128 against 2,161, and 6,717 at 128/12 s/256, with less
  than half the memory and no spin. The app still uses 3.0.2, because in offline tests the alpha
  corrupted downloads that had been paused or stopped and then resumed (see the limitations below).

These are options in `settings.json` (not on the Settings tab) and apply at the next start:
`LookupWorkers` (1-64), `LookupTimeoutSeconds` (5-120), `MaxHalfOpenConnections` and
`MaxConnections`. They are the engine's limits, so downloads share them. If your router struggles
with the connection count, lower `MaxHalfOpenConnections` first; the old behaviour is 32, 25, 64, and
64, 12, 128 is the fast end (about three times the old rate, with the spin risk).

The table was measured before lookups were given peers from `announce_peer` (see "How search
actually works"). With them, on 5 December, 3.0.2 indexed 1,627 an hour at the default and 2,161 at
64/12 s/128, the same as without, so behind a double NAT (where few such announces arrive) they made
no measurable difference.

### Keeping the index to a size

The index is a local cache of what the crawler saw, and a torrent takes about 4 KB (66,000 of them
were 280 MB), so it would otherwise grow until the disk filled. Two limits, both on the Network tab:

- **Keep at most N torrents** (default 500,000, about 2 GB; 0 means no limit). Over it, the index is
  trimmed to 90% of the limit, so it isn't pruned again a few rows later. Torrents the trackers report
  no seeders for go first, then ones nobody has checked yet, and torrents with seeders last; within
  each, the ones seen least often and longest ago go first. A limit under 1,000 is taken as 1,000.
- **Drop ones not seen for N days** (default 0, never). "Seen" moves when a torrent is first resolved
  and each time another node asks the crawler about it, so a torrent indexed long ago that nobody has
  asked about since counts as old.

The app checks every ten minutes, and **Prune now** applies the limits straight away (it also saves
them; the periodic check uses what was saved). Anything you are downloading or sharing is never
removed, and a removed torrent is not looked up again for a week. Removing rows frees space inside
the database file for new torrents to use but doesn't make the file smaller; **Shrink file** does
that, needs about as much free disk space as the file, and makes searching wait while it runs.
The limits are also in `settings.json` as `IndexMaxTorrents` and `IndexMaxAgeDays`.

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

**Open licensed only** (off by default) keeps the results whose name spells out a free licence
(Creative Commons, CC0, public domain), is from Project Gutenberg, or starts with a well-known open project (the Blender
Foundation films; Linux and BSD images, LibreOffice, GIMP and the like). Torrents carry no licence
information, so this is a guess from what a stranger typed, not proof that sharing a file is legal.
It is deliberately narrow and hides many open works; check the licence at the publisher's own site.

### Trackers

Downloads and the torrents you share also use BitTorrent trackers, as a speed-up on top of the DHT.
Six long-running public ones are built in (each answered a UDP handshake when the list was put
together). Edit the list on the Settings tab: one `udp://`, `http://` or `https://` URL per line, `#`
for comments, empty for DHT only. Edits apply to the next download, share or lookup. Trackers are
added to magnet links and to `.torrent` downloads (never to private torrents) and are written into
the `.torrent` file of anything you share.

By default the trackers are also asked for peers when a search lookup needs a torrent's metadata,
which finds more of them than the DHT alone. Each lookup is given up to four, chosen at random, but
MonoTorrent treats a magnet link's trackers as one group and announces to just one of them (moving
on only if it fails). With about four lookups a second, that is roughly one lookup every second or
two per tracker, each sending a start and a stop announce. A lookup that already has a peer from an
`announce_peer` asks only the local tracker that hands it that peer. A
lookup contacts the tracker by itself, so the tracker sees your address for torrents you never chose
to download; untick the option on the Settings tab if you would rather not.

## Project layout

```
src/
  P2PShare.Client/            What a window needs to talk to a service, and nothing of the engine
    Api/IShareClient.cs       What the window needs from an engine, wherever it runs
    Api/RemoteClient.cs       The engine in a headless service, over HTTP (token or browser session)
    Api/ApiTypes.cs           The wire types, the one definition of the contract
    Settings/AppSettings.cs   JSON-persisted settings, saved atomically; remembers downloads and shares
    Net/TrackerList.cs        Built-in, user-editable list of tracker announce URLs
  P2PShare.Core/              Engine library, no UI dependency
    Dht/DhtCrawler.cs         Mainline DHT node + passive info-hash observation
    Dht/NodeId.cs             160-bit DHT node/info-hash type
    Engine/TorrentEngine.cs   MonoTorrent wrapper: metadata fetch, download, seed, torrent creation
    Engine/DownloadSource.cs  Parses what the user typed/picked: magnet, bare info-hash, or .torrent path
    Engine/PeerHints.cs       Peers that announced a torrent, kept briefly for its lookup
    Engine/ShareCache.cs      Each share's .torrent and file stamps, so an unchanged share seeds at once
    Engine/DhtNodeCache.cs    The DHT nodes known at exit, handed back at the next start
    Net/HintTracker.cs        UDP tracker on 127.0.0.1 that hands those peers to a lookup
    Net/PortMapper.cs         Asks the router (UPnP / NAT-PMP) to forward the crawler's UDP port
    Net/TrackerScraper.cs     Seeder/leecher counts from UDP and HTTP tracker scrapes
    Search/SearchIndex.cs     SQLite + FTS5 local search index (thread-safe)
    Search/ContentClassifier.cs  Guesses each torrent's category
    Util/ExpiringSet.cs       Size-capped, time-limited "seen recently" set
    Api/LocalClient.cs        The engine inside this process
    Api/ServiceDiscovery.cs   The service's token, finding a running one, one engine per data folder
    P2PShareService.cs        Wires the crawler -> metadata resolver -> search index together
  P2PShare.Service/            Headless host: the engine without a window, plus its HTTP API
    ServiceApi.cs              The endpoints, and the credential check in front of all of them
    Web/                       Browser logins: users, sessions, lock-out, the sign-in page and the interface's files
    ServiceHost.cs / Program.cs  Kestrel, systemd and Windows service hosting
  P2PShare.Web/                The window compiled to WebAssembly (the browser version of it)
  P2PShare.Desktop/            Majorsilence.Forms UI, also compiled into P2PShare.Web
    Responsive.cs              The phone/tablet/desktop breakpoints and how toolbars and lists follow them
    MainForm.cs                Shell: menu, status bar, tab strip
    Tabs/SearchTab.cs           Query box + results list + download/copy-magnet
    Tabs/DownloadsTab.cs        Active transfers: progress, speed, pause/resume/remove
    Tabs/LibraryTab.cs          Folders/files you're sharing (seeding), with Stop Sharing
    Tabs/NetworkTab.cs          Crawler stats + live activity log
    Tabs/SettingsTab.cs         Download folder, bandwidth limits, ports
    Dialogs/                    Prompts, a torrent's files, the browser's password change
tests/
  P2PShare.Core.Tests/        Offline tests: crawler over loopback UDP, index, settings, service
  P2PShare.Desktop.Tests/     UI smoke tests on Majorsilence.Forms' offscreen (headless) backend
  P2PShare.Service.Tests/     The headless service on a loopback port, with a remote client talking to it
deploy/
  p2pshare.service            systemd unit (installed by the p2pshare-service package)
  io.github.majorsilence.p2pshare.service.plist  launchd job template for macOS (install-service.sh fills it in)
DEPLOYING.md                  Installing and running it on Windows, Linux and macOS, with a window or headless
assets/                       The app icon: p2pshare.svg and the .ico, .icns and PNGs made from it
packaging/                    Release packaging, run by .github/workflows/release.yml
  publish.sh                  Self-contained publish of the window and the service, and the zip
  build-web.sh                The browser version of the window, for the service's "web" folder
  linux/                      .deb and .rpm (nfpm configs, maintainer scripts, .desktop entry)
  macos/                      P2PShare.app and the .dmg; install-service.sh / uninstall-service.sh for the launchd job
  windows/                    Inno Setup installer, install-service.ps1 / uninstall-service.ps1
```

## Running it

Ready-made packages for Windows, macOS and Linux are attached to each
[GitHub release](https://github.com/majorsilence/p2pshare/releases); they bring their own .NET
runtime. See [Releases and packages](#releases-and-packages) for what each one installs, and
[DEPLOYING.md](DEPLOYING.md) for installing and running them on Windows, Linux and macOS, with a window
or headless. To run it from source instead, you need the .NET 10 SDK.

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

### Running headless

The engine can run without a window, on a server, and the window can then connect to it instead of
running everything itself. The service does everything the window does when it runs its own engine:
it crawls the DHT, keeps the search index, runs downloads and shares and prunes the index. The window
shows and controls that, and can be closed and reopened (or opened from another machine) while the
service carries on.

```bash
dotnet run --project src/P2PShare.Service                 # try it in a terminal; listens on 127.0.0.1:6980
dotnet publish src/P2PShare.Service -c Release -o publish  # what a systemd or Windows service runs
```

The published folder needs the .NET 10 ASP.NET Core runtime on the machine it runs on; add
`--self-contained -r linux-x64` (or `win-x64`) to bring the runtime with it. The release packages
set the service up for you: on Linux the `p2pshare-service` .deb or .rpm, on Windows the
installer's "Run the engine as a Windows service" option (or `service\install-service.ps1` from
the zip), on macOS `service/install-service.sh` from the zip. See
[Releases and packages](#releases-and-packages) and [DEPLOYING.md](DEPLOYING.md).

- **A window on the same machine finds it by itself.** The service leaves its address in its data
  folder, and a window started there connects to it (the status bar says "Connected to ..."; the
  title bar names the service). `--local` stops it looking for one. A data folder is used by one
  engine at a time: a second window or service on the same folder is refused with a message, because
  two would fight over the database and the ports. To run a second engine, give it its own
  `P2PSHARE_HOME`.
- **A window on another machine** is told where: `P2PShare.Desktop --connect https://host:7443
  --token-file token.txt` (or `P2PSHARE_SERVER` and `P2PSHARE_TOKEN`). A `--connect` that fails is
  reported; it never quietly starts a local engine instead. The window keeps its own size, tab and
  search view in `client-ui.json`, not on the service.
- **The token** is made on first start and kept in the data folder as `service-token` (readable by
  its owner only on Linux and macOS). `P2PShare.Service --print-token` shows it; `P2PSHARE_TOKEN`
  sets one of your own (16 characters or more). It is a password: whoever has it can start downloads,
  share any file the service can read, and change settings. Every request needs it, and nothing is
  served without it.
- **It listens on this machine only** (`http://127.0.0.1:6980`). To reach it from elsewhere, give it
  an https address with a certificate (`--urls https://0.0.0.0:7443`, with
  `Kestrel__Certificates__Default__Path` and `__Password` set), or keep it on loopback and use an SSH
  tunnel. Plain http on another address is refused unless you pass `--allow-insecure-remote`, for when
  something in front of it provides https. The window likewise refuses plain http to another machine
  unless given `--allow-insecure`.
- **Paths are the service's.** Share Folder and Share File ask for a path typed as the service's
  machine writes it, the downloads folder is typed too, and Open folder says where a folder is
  instead of opening it. A `.torrent` file picked in the window is uploaded. The service refuses to
  treat a path as a download, so a caller can't probe which files exist on it.
- **From a browser** the same service offers the window as a web page: see
  [From a browser](#from-a-browser).
- **On Linux**, `deploy/p2pshare.service` is a systemd unit (`Type=notify`, its own user, nothing
  outside its data folder writable). The `p2pshare-service` package installs it; to install it by
  hand, the commands are at the top of the file.
- **On Windows**, from an administrator PowerShell, after publishing to
  `C:\Program Files\P2PShare\service` (the installer puts it there):

  ```powershell
  New-Service -Name P2PShare -DisplayName "P2PShare" -StartupType Automatic `
    -BinaryPathName '"C:\Program Files\P2PShare\service\P2PShare.Service.exe"'
  # Where it keeps its data (a service doesn't have a normal user profile):
  Set-ItemProperty HKLM:\SYSTEM\CurrentControlSet\Services\P2PShare -Name Environment `
    -Type MultiString -Value @('P2PSHARE_HOME=C:\ProgramData\P2PShare')
  Start-Service P2PShare
  ```

  `packaging/windows/install-service.ps1` (in the zip and the installed `service` folder) runs these
  commands and does three more things: it lets only SYSTEM and Administrators into the data folder
  (anyone can read a new folder in ProgramData, and the token is kept there), it sends downloads to
  `C:\Users\Public\Downloads\P2PShare` (the default, the service account's profile, is inside
  `C:\Windows\System32`), and it restarts the service if it fails. Then read the token from an
  administrator PowerShell with `Get-Content C:\ProgramData\P2PShare\service-token`. It writes its
  activity log to the console, which under systemd is the journal (a line for each torrent indexed
  is only there at debug level, to keep it readable); under the Windows service host only warnings
  and errors reach the event log unless the log level is raised in its configuration. The window's
  Network tab shows the full log.
- **On macOS**, `service/install-service.sh` from the zip copies the service to
  `~/Library/Application Support/P2PShare/service`, writes a launchd job made from
  `deploy/io.github.majorsilence.p2pshare.service.plist` to `~/Library/LaunchAgents` (starts at login) and
  loads it; `sudo install-service.sh --system` makes it a LaunchDaemon (starts at boot). Either way it runs
  as you, so it uses your `~/.p2pshare` and a window finds it by itself. `uninstall-service.sh` removes it.
- **A window on the same machine as a system service** doesn't find it by itself: the service's
  data folder (`/var/lib/p2pshare/.p2pshare`, `C:\ProgramData\P2PShare`) is not the user's. Copy
  the token into a file of your own and start the window with `--connect http://127.0.0.1:6980
  --token-file <that file>`; otherwise the window runs a second engine beside the service.

The release workflow installs every package on a fresh GitHub runner: the Linux service package
under systemd on Ubuntu (x64 and arm64) and Fedora (installed, enabled, answering its API,
restarted by an upgrade, stopped by removal), and the Windows installer with its service option on
Windows Server (registered, running, answering, data folder locked down, removed on uninstall).
Neither has been run on someone's own machine yet, and the macOS launchd job has only had its job file
checked as a valid property list: nothing has loaded it on a Mac. See "Known limitations".

### From a browser

The service serves the window as a web page, so a server running the engine can be used from a phone,
tablet or computer. It is the same window, compiled to WebAssembly (about 8 MB to download the first
time, over brotli; the browser then keeps it), laid out for the screen it is on: a phone gets one
column of buttons and the name, size and seeders of a result; a tablet and a laptop get more columns.

A page like that needs the same protection as the token: **nothing is shown and no engine call is
made until a user has logged in.** Logins are separate from the token. The token stays what the
window (`--connect`) and scripts use; a person in a browser has a user name and password. The release
packages for the service include the web page; from source, build it once with
`packaging/build-web.sh` (needs the .NET 10 SDK with `dotnet workload install wasm-tools`, and python;
if a newer SDK is installed too, `dotnet` picks that one, so pin 10 with a `global.json`) and point the
service at it:

```bash
packaging/build-web.sh artifacts/web
dotnet run --project src/P2PShare.Service -- --web-root artifacts/web
```

```bash
sudo p2pshare-service --add-user alice            # package install: asks for the password, as the service's user
P2PShare.Service --add-user alice                  # from a zip or a build, for the data folder in P2PSHARE_HOME
P2PShare.Service --set-password alice | --remove-user alice | --list-users
```

Until there is a user, no browser can log in (the service logs a warning saying so). The command
works while the service runs, which notices the change by itself; changing a user's password or
removing the user ends their sessions, even if the service was stopped at the time. A password is at least 10 characters. Piped input works for scripts
(`echo "$PASSWORD" | P2PShare.Service --add-user alice`), but a password on a command line or in
the environment is visible to other users of the machine, so there is deliberately no option for that.

- **What a browser can reach before logging in** is the sign-in page (`/login` and its two small
  files, built into the service, saying nothing about the engine) and `POST /auth/login`. Everything
  else answers 404 (a browser asking for a page is redirected to the sign-in page), and every `/api`
  route answers 401. `--no-web` turns all of it off: only `/api`, only with the token.
- **After logging in** the service serves the web interface's files (the `web` folder next to the
  service, or `--web-root DIR`) and the `/api` routes accept the session cookie too. Only static
  files from that folder are served: nothing outside it, no dot-files, only web file types, and a
  path that tries to leave the folder (`..`, encoded slashes, back slashes) is refused. The same
  folder holds `.br` and `.gz` copies that the browser is sent when it accepts them.
- **The login** is a random 256-bit session in an `HttpOnly`, `SameSite=Strict` cookie (`Secure`
  whenever the page isn't opened on this very machine). Only a SHA-256 of it is kept, with the user
  name and the times, in `web-sessions.json` in the data folder (owner-only on Linux and macOS), so a
  restart or an upgrade of the service doesn't sign anyone out. It ends after 12 hours unused, 7 days
  after login, on logout, and when the user's password is changed or the user is removed. Passwords are stored as PBKDF2-HMAC-SHA256 with 600,000 rounds and a random salt
  each in `users.json` in the data folder (owner-only on Linux and macOS). A wrong name and a wrong
  password get the same answer and cost the same time.
- **Guessing is slowed down:** 5 failed logins for a name, or 20 from one address (an IPv6 address
  counts as its /64), lock that name or address out for 15 minutes, even for the right password
  (answer 429 with `Retry-After`). This costs a real user a wait if someone is hammering their name; the
  service log says so ("Failed web login", "locked for a while").
- **Changing a password from the page:** **File > Change password** asks for the current password
  and the new one twice. A wrong current password counts towards the same lock-out as a wrong login.
  The browser that changed it stays signed in; every other browser signed in as that user is signed
  out. (It is `POST /auth/password` with `{"current": ..., "new": ...}`, from the page only: the
  cookie and the CSRF header, never the token.)
- **Forged requests:** a change made with the cookie (anything but GET) must also carry the
  `X-P2PShare-CSRF` header (a per-session secret the page gets from `POST /auth/login` and
  `GET /auth/session`, derived from the session, so it is never stored) and, if the browser sends an `Origin`, it must be the page's own address. A
  request with the token needs neither, since a browser never sends that by itself.
- **https is required** for another machine, as for the token: the service refuses plain http on a
  non-loopback address, because passwords would cross the network in clear. Two ways:
  - *The service itself:* `P2PShare.Service --urls https://0.0.0.0:7443` with a certificate in
    `Kestrel__Certificates__Default__Path` (a `.pfx`/`.pem`) and `Kestrel__Certificates__Default__Password`,
    for example in the systemd unit's `Environment=`. A Let's Encrypt certificate has to be turned into
    a `.pfx` (`openssl pkcs12 -export`) or `Kestrel__Certificates__Default__KeyPath` (the PEM key)
    set beside `__Path`, and the service restarted when it is renewed.
  - *A reverse proxy* on the same machine that ends https and talks to `http://127.0.0.1:6980`
    (leave the service on loopback; no `--allow-insecure-remote` needed). It must pass the `Host`
    header on, with its port if the page has one (nginx's `$host` drops it: use `$http_host`, or signing
    in on any port but 443 answers 403 because the browser's `Origin` no longer matches the host), and
    the client's address and scheme in `X-Forwarded-For` / `-Proto` / `-Host` (the
    service believes those headers only from a proxy on this machine, or from one named with
    `--trusted-proxy ADDRESS` when it listens on a network address with `--allow-insecure-remote`).
    Caddy: `files.example.org { reverse_proxy 127.0.0.1:6980 }`. nginx:
    `location / { proxy_pass http://127.0.0.1:6980; proxy_set_header Host $http_host; proxy_set_header X-Forwarded-For $remote_addr; proxy_set_header X-Forwarded-Proto $scheme; client_max_body_size 6m; }`
    (the service accepts a `.torrent` upload of up to 5 MB).
  - *An SSH tunnel* works as ever: `ssh -L 6980:127.0.0.1:6980 server`, then open `http://127.0.0.1:6980`
    (or `localhost`) in the browser on your own machine.

In the browser a few things differ from the window: **Share** and the downloads folder ask for a path
on the service's machine (as in any remote window), **Open folder** says where a folder is instead of
opening it, and the **File** menu offers **Change password** and **Sign out**. Copying a magnet link needs the browser to allow
clipboard access, which it only does over https (or on localhost). Adding a `.torrent` opens the
browser's own file picker.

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
- The window size, tab, category, "Hide adult", "Open licensed only" and sort order are remembered (a browser keeps them in
  its own storage).
- **The layout follows the width**, in the window as in the browser: under 600 pixels it is a phone's
  (stacked buttons, fewer columns), and from 840 every column shows. Drag the window narrow to see it.
- **Network** shows how big the index is and how it is limited; see "Keeping the index to a size".

## Tests

```bash
dotnet test
```

The suite needs no network. `DhtCrawler` is exercised by sending it hand-built KRPC datagrams over
loopback (ping, `find_node`, `get_peers`, `announce_peer`, plus garbage and malformed input), the
search index against hostile query/name input, concurrent writers and a database created by the
first release, and `P2PShareService` end to end with DHT/UPnP/LAN discovery switched off
(`enableNetwork: false`). Real transfers run between two such services on loopback, which find each
other through a fake tracker: a shared folder downloaded from its magnet link and compared byte for
byte, remove and add again, pause and resume, a half-finished download carried through a restart,
and shutdown giving up on a disk that never answers. The UI tests build every tab on the offscreen
backend, at phone, tablet and laptop widths too, and render it to a PNG; set `P2PSHARE_UI_SNAPSHOTS` to
a folder to keep those images. The service tests also drive the web side over loopback: logging in,
lock-out, forged requests, the files served and the paths that must not be.

## Releases and packages

Every package is self-contained (no .NET runtime to install). The window and the service are
published into separate folders because they use different versions of some framework libraries.

| Package | What it installs |
| --- | --- |
| `p2pshare-<version>-<runtime>.zip` (osx-arm64, win-x64, win-arm64, linux-x64, linux-arm64) | `desktop/` (the window) and `service/` (the headless engine, with the web page in `service/web`), plus `install-service.ps1` on Windows, the systemd unit on Linux and the launchd job with `install-service.sh` on macOS, and `DEPLOYING.md`. Nothing is installed. |
| `p2pshare-<version>-win-x64-setup.exe`, `-win-arm64-setup.exe` | The window in `C:\Program Files\P2PShare`, the service in its `service` folder, a Start-menu shortcut, and optionally the Windows service (`install-service.ps1`). Uninstalling stops and removes the service; `C:\ProgramData\P2PShare` stays. Not code-signed, so SmartScreen warns. |
| `p2pshare-<version>-osx-arm64.dmg` | `P2PShare.app` (the window) to drag into Applications. Signed ad hoc only and not notarized: macOS asks you to allow it (System Settings > Privacy & Security > Open Anyway, or `xattr -dr com.apple.quarantine /Applications/P2PShare.app`). The service is in the zip, with `install-service.sh`. |
| `p2pshare_<version>_<arch>.deb`, `p2pshare-<version>.<arch>.rpm` | The window in `/opt/p2pshare/desktop`, the `p2pshare` command and a menu entry. |
| `p2pshare-service_<version>_<arch>.deb`, `p2pshare-service-<version>.<arch>.rpm` | The service in `/opt/p2pshare/service`, the `p2pshare.service` unit, a `p2pshare` system user with its home and data in `/var/lib/p2pshare`; the service is enabled and started on install, stopped by an upgrade and restarted after it, and stopped and disabled on removal. Its data and the user stay after removal (even a purge), because downloads live there. Token: `sudo cat /var/lib/p2pshare/.p2pshare/service-token`. |

**Cutting a release.** Push a tag: `git tag v1.2.3 && git push origin v1.2.3` (or `v1.2.3-beta.1`,
published as a pre-release). `.github/workflows/release.yml` takes the version from the tag, runs
the test suite, builds the web page once (`packaging/build-web.sh`) and then every package, installs and starts each on a fresh runner (offline: the
service's network is cut and the window is pointed at a closed local port), and then creates the
GitHub Release with the packages and `SHA256SUMS.txt`. Running the workflow by hand (Actions >
Release > Run workflow, with an optional version) builds and tests the same packages and keeps them
as workflow artifacts without releasing anything. To build one locally (`publish.sh` builds the web
page too, which needs the wasm-tools workload, unless `P2PSHARE_WEB` names one already built):
`packaging/publish.sh linux-x64 1.2.3`, then `packaging/linux/build-packages.sh linux-x64 1.2.3`
(needs nfpm), `packaging/macos/build-dmg.sh 1.2.3` (on a Mac) or
`packaging/windows/build-installer.ps1 -Rid win-x64 -Version 1.2.3` (needs Inno Setup 6); output
goes to `artifacts/dist`.

## Known limitations / next steps

- **Only one real download has been checked on the public network.** On 6 December 2026 the Debian
  13.8.0 `netinst` ISO (795 MB), started from its official `.torrent` through the headless service,
  finished in about two minutes with the same SHA-256 Debian publishes. That torrent also lists a web
  seed and the app does not record how much came from peers and how much from it. Not yet tried on
  the public network: a download from a magnet link alone, a torrent without a web seed, pausing and
  resuming against real peers, and another machine downloading something shared from here.
- **Lookups limit how fast the index grows.** The crawler hears of about 70,000 info-hashes an hour
  and only a few thousand can be looked up, so most are never tried. See "How fast the index grows".
- **Pruning has only run on test data.** The default limit of 500,000 torrents takes about 11 days to
  reach at the current rate, and it hasn't been watched on a real index near the limit.
- **Metadata hit-rate.** Resolution relies on MonoTorrent finding peers for each hash. Peers that
  announce a torrent to the crawler are now handed to its lookup, but those announces only reach a
  crawler whose UDP port is reachable from outside, so behind a double NAT there are few of them.
  The hints work in an offline test; behind a double NAT they made no measurable difference to the
  rate (see "How fast the index grows"), and with a reachable port they haven't been measured.
- **Intermittent DHT-thread spin under heavy lookups.** With 128 lookups at once every run on
  MonoTorrent 3.0.2 got stuck after about six minutes, and at 64 some did (two of eight); none did
  at the default 48. One thread sits at 100% of a core and memory runs several times higher than
  normal. Lookups kept working through it, but the engine then needed its 8-second shutdown limit. A
  stack dump shows MonoTorrent's own DHT thread, which runs every peer search, stuck in a long chain
  of `GetPeersTask` / `SendQueryAsync` continuations. One measured contributor: it looks up pending
  queries by a 2-byte transaction id whose hash takes only 256 values, which makes each lookup there
  about 25 times slower than it should be. The 3.9.0-alpha pre-release didn't get stuck (see "How
  fast the index grows") but can't be used yet (next point). Lower `LookupWorkers` if you see it.
- **MonoTorrent 3.9.0-alpha corrupts resumed downloads, so the app stays on 3.0.2.** In offline tests
  on 5 December 2026, 10 of 19 downloads that were paused or stopped and then resumed on the alpha
  reported themselves complete with blocks of zeros on disk; a re-check found the pieces bad. None of
  18 did on 3.0.2, and downloads that were never interrupted were always intact. The app builds on
  the alpha unchanged and its other tests pass there, so moving is a version change once a fixed
  release exists; the pause test in `TransferTests.cs` is the one to watch, over several runs.
- **An upload limit starves the peers it applies to.** In a loopback test, a seeder limited to
  200 KB/s sent bursts, the downloader then dropped the connection and came back 10-30 s later, so it
  averaged a few KB/s (on 3.0.2 and the alpha alike; the cause is inside MonoTorrent and not found).
- **A share is trusted to be unchanged when its files' sizes and modification times are.** At start
  a share whose files all have the size and last-write time they had when its `.torrent` was made
  seeds again at once, without reading them. A file that is new, missing or different in either
  makes the app read the whole share again. A program that rewrites a file and then puts its old
  time back would go unnoticed, and peers would reject the pieces that changed; stop sharing and
  share it again to rebuild it.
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
- **The macOS menu bar says "Avalonia Application"** instead of P2PShare: the UI framework starts
  Avalonia without the app's name and offers no way to give it one yet.
- **The UI was verified headlessly**, not by clicking through a real Avalonia window.
- **The browser version is new.** It was checked in a desktop Chromium at phone, tablet and desktop
  sizes, not on a real phone or in Safari or Firefox. It is about 8 MB to load the first time, draws
  everything on a canvas (so find-in-page and text selection work only through the accessibility
  mirror), and some characters its built-in fonts lack show as boxes. With Majorsilence.Forms 26.11.20
  the mouse wheel doesn't scroll in the browser (touch and the scroll bars do), and text from an emoji
  picker or dictation doesn't arrive. Both are fixed in the framework and need its next release. The
  **Change password** boxes show empty squares instead of dots (nothing is readable); the fix is
  proposed upstream.
- **The web page's Content-Security-Policy allows `data:` scripts**, because the UI toolkit loads its
  own two browser scripts that way.
- **Headless mode is new.** It has been run from a console on Windows, tested over loopback, and run
  as a systemd service in a Debian container behind Caddy; not on a real server, not as a Windows or
  macOS launchd service, not with a certificate a browser trusts, not with a window on another
  machine, and the window has not been looked at while connected to one. The window and scripts share
  one token; only browsers have users, and every user has full control (there are no roles). The
  window and the web page poll once a second rather than being pushed changes.

## Other platforms ("progressive desktop/mobile")

The UI code in `P2PShare.Desktop` is plain Majorsilence.Forms, and the same code runs on whichever
backend hosts it. Two heads exist: the desktop one (Avalonia) and the browser one (`P2PShare.Web`,
WebAssembly), which compiles the window's sources and talks to a service. Android and iOS heads aren't
scaffolded; the framework's template shows their shape:

```bash
dotnet new install Majorsilence.Forms.Templates
dotnet new majorsilenceforms --IncludeAndroid --IncludeiOS
```

...and point them at `P2PShare.Client` and the UI sources, as `P2PShare.Web` does. A mobile app would
talk to a service too: the engine itself doesn't run well on a phone. Per the framework's own notes,
Android is "Growing" (boots, touch works, keyboard/rotation less exercised) and iOS is "Early".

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

## License

P2PShare is available under your choice of the [MIT License](LICENSE-MIT), the
[Apache License 2.0](LICENSE-APACHE) or the [BSD 3-Clause License](LICENSE-BSD-3-Clause)
(SPDX: `MIT OR Apache-2.0 OR BSD-3-Clause`); pick whichever suits you. Contributions are accepted
under the same three choices. The release packages also contain third-party components (the .NET
runtime, MonoTorrent, Majorsilence.Forms, Avalonia, SkiaSharp, SQLite and others) under their own
licenses.

## Legal note

This is general-purpose BitTorrent/DHT software — the same dual-use nature as any BitTorrent client
(qBittorrent, Transmission) or open-source DHT indexer (magnetico). It doesn't fetch content from
anywhere except the peers that happen to be sharing a given info-hash, and it doesn't distinguish
infringing from non-infringing content any more than a web browser distinguishes legal from illegal
web pages. What you search for, download, and share with it is your responsibility — follow
copyright law in your jurisdiction.
