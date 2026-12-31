# P2PShare

A file-sharing client in the spirit of Napster/Kazaa/eMule, but search is powered by crawling the
BitTorrent mainline DHT instead of any central server. Full design rationale is in `README.md` —
read that first for the "how search actually works" section.

## Status

The MVP is built, has an offline test suite and CI, and runs against the real public network on
Windows: the crawler joins the DHT, the search index fills and tracker seeder counts appear. One real
download has finished on the public network with the right checksum (a Debian ISO started from its
`.torrent`; details and what it did not cover are under "Tested on a real network" below). Between
two offline services on loopback, downloads (magnet and `.torrent`), sharing, remove, pause/resume
and restart are tested byte for byte. The window also runs in a
browser (`src/P2PShare.Web`, the same UI compiled to WebAssembly), served by the headless service
behind user logins.

## Build / run / test

Requires the **.NET 10 SDK** (`dotnet --version` should show `10.x`). On Ubuntu/Debian, `apt-get
install dotnet-sdk-10.0` works if the Microsoft package feed isn't registered; otherwise use the
official install script.

```bash
dotnet build
dotnet run --project src/P2PShare.Desktop
dotnet run --project src/P2PShare.Service   # the engine without a window; see README "Running headless"
dotnet test
packaging/build-web.sh artifacts/web        # the browser version; needs wasm-tools and python
dotnet run --project src/P2PShare.Service -- --web-root artifacts/web   # then --add-user NAME for a login
```

`dotnet build` compiles `P2PShare.Web` with a plain SDK (and warns that native libraries aren't
linked); only a `build-web.sh` bundle can run. Without admin rights for `dotnet workload install`, the
`mcr.microsoft.com/dotnet/sdk:10.0` container works: install the workload and `python3` in it and run
`build-web.sh` there (add a `python` symlink).

Settings, the search database, and MonoTorrent's cache (fast-resume, DHT node cache) live under
`~/.p2pshare/`. **Run the app, from any worktree or branch, on that default folder** so they all
grow the one index (`instance.lock` lets one engine at a time use it). Don't point everyday runs
at a scratch folder. Keep schema changes additive (`AddMissingColumns`), because a branch that
changes the schema migrates the shared file for every other branch. `P2PSHARE_HOME` is for
throwaway measurements (a clean index is needed to time lookups), tests, and a service that has
its own folder. Downloaded/shared files default to `~/P2PShare Downloads/`.

On Windows a running copy of the app locks its build output, so rebuilding the same configuration
fails until it is closed.

**Releases**: push a `v1.2.3` tag (README "Releases and packages"). `.github/workflows/release.yml`
calls `ci.yml` (`workflow_call`), builds the web bundle once (job `web`; `publish.sh` copies it from
`P2PSHARE_WEB` into `service/web`), builds self-contained zips for osx-arm64, win-x64, win-arm64,
linux-x64 and linux-arm64 (`packaging/publish.sh`), .deb/.rpm for the window (`p2pshare`) and the
service (`p2pshare-service`) with nfpm, a .dmg and Inno Setup installers, smoke-tests each offline,
and attaches them to a GitHub Release; a manual run only uploads artifacts. Gotchas: the window
and service must stay in separate folders (the service ships newer System.Text.Json etc.);
publish strips ~100 MB of native SkiaSharp/HarfBuzz `.pdb`s; nfpm doesn't expand env vars in
`contents` paths (`build-packages.sh` fills in `${PUBLISH_DIR}`); apt takes a local `.deb` only as
an absolute or `./` path; this repo has `core.filemode=true`, so stage with
`git -c core.filemode=false add` or the scripts lose their exec bit; Windows PowerShell 5.1 leaves
`$PSScriptRoot` empty in `param()` defaults under `-File` (set defaults in the script body); on
macOS sign every file in `Contents/MacOS` except the main executable, then the bundle (signing the
main executable signs the bundle, which fails while the assemblies are unsigned), and remove each file's old signature
first (.NET 10.0.16 libraries made `codesign --force` fail with "timestamps differ by 182 seconds",
dotnet/dotnet#11831). A manual or
branch run can't be started with `workflow_dispatch` until `release.yml` is on main; to test a
change to it on a branch, add a temporary `push: branches:` trigger and remove it before merging.
Proven by a green Actions run: every package builds and its smoke test passes on Ubuntu x64 and
arm64, Fedora (in a container with systemd), macOS (arm64), Windows Server (x64) and Windows 11
on arm64 (the arm64 installer, built on x64, is run on a `windows-11-arm` runner). That includes
the `web` job and the Linux service packages' web checks (7 December 2026). Also proven locally in
Docker: the Linux packages on Debian 13 and Ubuntu 22.04, and the window drawing with only its
declared dependencies. The icon's source is `assets/p2pshare.svg`; `assets/make-icons.sh`
regenerates the PNG, `.ico` and `.icns` files from it, which are committed because the Windows
build embeds the `.ico`. Licensing: MIT OR Apache-2.0 OR BSD-3-Clause (`LICENSE`, `LICENSE-*`),
copyright "The P2PShare contributors"; the packages carry the license files.

**Project page**: `site/` (plain HTML and CSS, no build) is published to GitHub Pages by
`.github/workflows/pages.yml` on a push to main that touches it; the repository's Pages source has to
be "GitHub Actions". It is about legal uses (Linux ISOs, Creative Commons, public domain): link only
to official torrent pages, and keep its claims to what is under "Tested on a real network".

**Install docs**: `DEPLOYING.md` is the page for installing and running on each platform (window or
headless); keep it in step when a package, a path or a port changes. The macOS service is not a package:
the osx zip's `service/` folder carries `install-service.sh`, `uninstall-service.sh` and the launchd job
template (`deploy/io.github.majorsilence.p2pshare.service.plist`, `@NAME@` placeholders filled in by
`sed`; `--print-plist` shows the result on any OS). It copies the service to `~/Library/Application
Support/P2PShare/service` and runs as the user (agent in `~/Library/LaunchAgents`, or with `--system` a
daemon in `/Library/LaunchDaemons` with `UserName`), so the data folder is the window's and the window
finds it. `macos/smoke-test.sh` lints both job files with `plutil`; **nothing has loaded one with
`launchctl` on a Mac**, and the scripts were run here only against stand-in `launchctl`/`uname`/`curl`
(agent mode, upgrade, uninstall, refusals; the `--system` branch only through `--print-plist`). Gotchas:
an XML comment can't contain `--` (the template's comments avoid it, and `plistlib` is a quick check);
macOS has bash 3.2, so no `${x,,}` or `mapfile`; a launchd job gets 256 open files unless
`SoftResourceLimits` says more; `publish.sh`'s `copy_extras` keeps `.sh` files executable.

**Tests must stay offline** — no public DHT, real tracker or real router. Use
`new P2PShareService(settings, enableNetwork: false)`, give `DhtCrawler` an empty bootstrap list,
bind port 0, and use the loopback fakes (`FakeTrackers.cs`, the fake NAT device in
`PortMapperTests.cs`). `enableNetwork: false` does not stop tracker announces, and `AppSettings`'
default tracker list is the public one, so every test helper that makes a service sets `Trackers`
(empty, or a `FakeUdpTracker`); `EngineTrackerTests`' engine-level tests hand the engine made-up
`example.org` hosts only to check where they end up. Real transfers run between
two offline services that find each other through `FakeUdpTracker`, which answers announces
(`TransferTests.cs`); `TorrentEngine`'s internal constructor takes MonoTorrent `Factories` (a disk
that stalls, say) and the shutdown grace. Both `src` projects expose internals to their test
project. The UI tests render the real forms on Majorsilence.Forms' headless backend; set
`P2PSHARE_UI_SNAPSHOTS` to a folder to keep the PNGs. The service tests start the real service
(`ServiceHost.Build`) on `127.0.0.1:0` over an offline engine and connect a `RemoteClient` to it.
CI (`.github/workflows/ci.yml`) runs the core and service tests on Windows and Ubuntu, the UI tests on
Windows, and builds the web bundle on Ubuntu. `ResponsiveLayoutTests` renders every tab at 360, 390,
768 and 1280 pixels and fails if a control runs off the side. The web side is tested over loopback
(`WebAccessTests`, `WebAccountTests`) with cheap password hashes and a fake clock.

## Architecture

- `src/P2PShare.Client/` — what a window needs to talk to a service and nothing of the engine, so the
  browser build carries no crawler, torrent engine or database: `Api/` (`IShareClient`, `ApiTypes`,
  `RemoteClient`, `ServiceSettings`), `Settings/AppSettings.cs`, `Net/TrackerList.cs`, and the few
  types and helpers they mention (`TransferSnapshot`, `SearchResult`, `TorrentText`). Namespaces stay
  `P2PShare.Core.*`. Only MonoTorrent's `TorrentState` is used from it; keep engine code out.
- `src/P2PShare.Core/` — no UI dependency, this is where almost all the interesting logic is.
  - `Dht/DhtCrawler.cs` — a from-scratch, minimal Mainline DHT (BEP 5) node using
    `MonoTorrent.BEncoding` for message encode/decode. It bootstraps from public routers, does
    `find_node` random walks, and learns info-hashes two ways: by asking nodes for samples (BEP 51
    `sample_infohashes`, which works behind NAT) and by recording the info-hash in each
    `get_peers`/`announce_peer` query other nodes send it (which mostly needs a reachable UDP port).
    An `announce_peer` is marked `TokenValid` only if it carries the token the crawler gave that
    address in a `get_peers` reply (current or previous secret).
    This is deliberately a separate DHT implementation from MonoTorrent's own (see below).
  - `Engine/TorrentEngine.cs` — wrapper around `MonoTorrent.Client.ClientEngine`: metadata lookups
    (BEP 9) for hashes the crawler found, using peers from MonoTorrent's *own* DHT and optionally
    some trackers; real downloads; creating and seeding torrents from local files.
    `Engine/DownloadSource.cs` parses magnet / info-hash / `.torrent` input.
  - `Engine/ShareCache.cs` — one JSON per share in `torrents/shares/` (named by a hash of its path): the
    `.torrent` and every file's size and last-write time. At start `ShareWithCacheAsync` reuses it only
    when the stamps are identical (no file new, missing or changed) and the torrent still matches them;
    MonoTorrent's fast-resume then seeds without a hash check. Otherwise the share is built again, the
    entry replaced and the old hash's fast-resume deleted. Trackers are applied afresh each time. The
    torrent creator reads through the engine's `Factories`, so a test's piece writer sees it too.
  - `Engine/DhtNodeCache.cs` — `cache/dht-nodes.dat`: the DHT nodes MonoTorrent's DHT knows, saved every
    15 minutes and first thing at shutdown, handed back with `Add` at the next start (see MonoTorrent
    below for why its own cache never worked).
  - `Engine/PeerHints.cs` — senders of token-checked `announce_peer`s, per torrent (8 newest, 30
    minutes, 20,000 torrents). A lookup with hints lists `Net/HintTracker.cs`, a BEP 15 tracker on
    127.0.0.1, as its only tracker; its announce is answered with the hinted peers. This is the one
    public-API way to give a metadata-only lookup peers (see MonoTorrent below).
  - `Net/PortMapper.cs` — asks the router (UPnP / NAT-PMP, via Mono.Nat) to forward the crawler's
    UDP port, renews it, removes it on exit, and warns about double NAT / CGNAT.
  - `Net/TrackerList.cs` — built-in, user-editable tracker URLs. `Net/TrackerScraper.cs` — seeder
    and leecher counts from UDP (BEP 15) and HTTP (BEP 48) scrapes.
  - `Search/SearchIndex.cs` — SQLite + FTS5 (falls back to `LIKE` if FTS5 isn't compiled into the
    SQLitePCLRaw provider in use) local index. `Search/ContentClassifier.cs` — guesses a category.
    `Prune` removes rows by age and then by size (dead torrents first, then unchecked, then seeded,
    least-seen and oldest first) in batches of 1,000, trimming to 90% of the cap; `Compact` is
    `VACUUM`, the only thing that makes the file smaller.
  - `Settings/AppSettings.cs` — JSON settings, saved atomically; remembers downloads and shares.
    `IndexMaxTorrents` (default 500,000; 0 = none) and `IndexMaxAgeDays` (0 = never) are edited on
    the Network tab, next to "Prune now" and "Shrink file".
    `LookupWorkers`, `LookupTimeoutSeconds`, `MaxHalfOpenConnections` and `MaxConnections` set how
    hard the background lookups work (defaults 48 / 12 s / 96 / 400; JSON only, not on the Settings
    tab; clamped in `P2PShareService`, workers to 64).
  - `Api/` — `LocalClient` wraps `P2PShareService` as an `IShareClient`; `ServiceDiscovery` holds the
    token (`service-token`), the running-service marker (`service.json`) and `InstanceLock`
    (`instance.lock`, one engine per data folder). The rest of what lets the engine run elsewhere is in
    `P2PShare.Client`: `IShareClient` is everything the window needs; `RemoteClient` calls a service
    over HTTP (a loop polls `/api/overview` and `/api/activity` once a second and keeps the answer, so
    the properties the window reads each second never wait on the network), with the token or, in a
    browser, with the session cookie and CSRF header (`ConnectSessionAsync`). `ApiTypes.cs` is the one
    definition of the wire types and `ApiJson.Options` of the JSON; `ServiceSettings` is the short list
    of settings a client may change.
  - `Util/ExpiringSet.cs` — size-capped, time-limited "already tried" set.
  - `P2PShareService.cs` — the only class the UI talks to. Wires crawler → bounded-channel resolver
    worker pool → search index, runs the scrape loop and port mapper, and restores downloads and
    shares on startup. A token-checked `announce_peer` for a torrent not yet indexed adds a peer hint,
    which the worker passes to the lookup. A hash shed from the full queue (DropOldest) is removed from `_attempted`
    again via the channel's `itemDropped` callback, so it is queued anew when seen again.
    `PruneIndexAsync` runs two minutes after start and every ten minutes, and on "Prune now";
    pruned hashes go in `_pruned` for a week so they are not looked up again at once.
- `src/P2PShare.Service/` — the headless host (ASP.NET Core, `UseSystemd`, `UseWindowsService`).
  `Web/` is the browser side: `UserStore` (`users.json`, PBKDF2-SHA256 600k), `SessionStore` (SHA-256
  of each token, user, stamp and times in `web-sessions.json`, written atomically and owner-only,
  12 h idle / 7 days; last-seen is written at most every 10 minutes; the CSRF secret is an HMAC of
  the token, never stored), `LoginThrottle` (5 per name, 20 per address / 15 min), `WebAccess`
  (`/auth/*` including `/auth/password`, the embedded sign-in page, and the files of the `web` folder
  for signed-in browsers), `UserCommands` (`--add-user` and friends). A session carries its user's
  *stamp* (a hash of the stored password hash, `UserStore.Stamp`); any password change or removal
  changes it, so `--set-password`/`--remove-user` from another process end sessions even while the
  service is stopped. A password change from the page restamps its own session and revokes the rest. `--no-web` turns it all off.
  `ServiceApi.cs` maps the endpoints behind the credential check, `ServiceHost.Build` makes the web app
  (tests use it with their own service), `ServiceOptions` parses `--urls` and refuses plain http on a
  non-loopback address, `Program.cs` takes the instance lock, starts the engine and writes
  `service.json` once the port is open.
- `src/P2PShare.Web/` — the browser head: compiles the UI sources below (linked, minus the
  desktop-only files) to WebAssembly. `Program.cs` connects with the page's session and goes to
  `/login` when it ends; window state goes to `localStorage`.
- `src/P2PShare.Desktop/` — Majorsilence.Forms UI (desktop/Avalonia backend), also compiled into the
  browser head. `MeshView.cs` is the live DHT mesh on the Network tab (beside the log; on a phone among the
  figures), painted by hand from the theme's tokens: inner ring = nodes that wrote to the crawler, outer
  ring = nodes those named, angle = node id. `DhtCrawler.GetMesh` caps it at 40 + 80 nodes and gives short
  node ids, never addresses; `IShareClient.GetMeshAsync` (`/api/mesh`) is asked once a second only while
  the tab is in front. Drawn once from 40 s of real crawling (offscreen, light and dark, 30 December 2026);
  not yet looked at in the real window or a browser.
  `Responsive.cs` holds the breakpoints (600/840) and the toolbar and column layout each
  tab runs when its width changes. `LocalEngine.cs` holds what only the desktop build has (the
  `P2PShareService` constructors, a blocking test helper). One file per tab in `Tabs/`, dialogs in `Dialogs/` (`PasswordDialog`
  only when `MainForm` is given a `changePassword`, which only the browser head does), shared formatting, status notices and shell
  calls in `UiHelpers.cs`. `AppIdentity.Apply` gives a top-level window the icon (embedded from
  `assets/p2pshare.ico`). The macOS menu bar says "Avalonia Application": Majorsilence.Forms starts
  Avalonia internally (`AvaloniaBootstrap` is internal) without a name, and setting
  `Avalonia.Application.Current.Name` afterwards, even on `Shown`, doesn't change it (tried on a
  macOS runner). Fixing it needs a hook in Majorsilence.Forms or native calls. `Startup.cs` decides where the engine runs: `--connect`, else a service
  found in the data folder, else its own engine behind the instance lock. **The look is
  `p2pshare.css`** (light and dark, one file, embedded in this assembly and in `P2PShare.Web`), loaded
  by `AppTheme.cs` (see "The window's look" below).
- `tests/P2PShare.Core.Tests/`, `tests/P2PShare.Desktop.Tests/`, `tests/P2PShare.Service.Tests/` — xunit.v3.

### Why a second, hand-rolled DHT implementation instead of just using MonoTorrent's?

MonoTorrent's `DhtEngine` (`engine.Dht`) is built for "find peers for a torrent I already know the
hash of" — exactly what `TorrentEngine` uses it for. It has no public hook for observing *arbitrary*
incoming queries for hashes it isn't tracking, nor for sending BEP 51 sample requests, which is what
indexing/search needs (the same techniques projects like `magnetico` use). `DhtCrawler` fills that
gap: its own UDP socket, acting as a normal-enough DHT citizen to get real traffic routed to it.

## Rules to keep when changing things

- **A search never leaves the machine.** Seeder scraping runs on its own schedule and must not be
  triggered by what the user types (a test checks this).
- **Offline mode (`enableNetwork: false`) must not touch the network or the router.**
- **Never add trackers to a private torrent.**
- **Everything from the network is untrusted.** Torrent names go through
  `SearchIndex.SanitizeName`; BEP 51 samples are only accepted from an address that was just asked.
  A peer hint is only ever the *sender's own* address from a token-checked `announce_peer` (never an
  address named inside a message), and `PeerHints` refuses loopback, multicast and port 0, so a
  forged packet can't point lookups at someone else. `HintTracker` answers loopback only.
- A sampled hash only proves a torrent exists, so it must not raise the "Seen" popularity count.
- Bump `ContentClassifier.Version` when the classification rules change, so stored labels are redone.
- A new database column goes in both `CREATE TABLE` and `AddMissingColumns`; `ReadResult` depends on
  the column order in `SelectColumns`.
- Hold `Settings.SyncRoot` while reading or changing the settings lists.
- **The window talks to the engine only through `IShareClient`**, never `P2PShareService` or its
  `Engine`/`Index` directly (the tabs keep a `P2PShareService` constructor only so tests can pass
  one). What is read every second is a property (cached when remote); anything that can take a
  while is a `Task`. Don't call `Settings.Save()` from the window: a remote window's copy of the
  settings is not the service's file, and a stale local copy could overwrite it. Use
  `SaveSettingsAsync()`, and `SaveUi()` for the window's own state, which never goes to a service.
- **Every `/api` route needs credentials** (the token, or a signed-in browser's session), and
  **outside `/api` only the browser side serves anything**, a deliberate, narrow exception: the sign-in
  page (embedded, saying nothing about the engine) and `/auth/*`; and, only with a valid session,
  static files from the `web` folder (no paths out of it, no dot-files, web file types only). A change
  made with the cookie also needs the CSRF header and a matching `Origin`; a bearer request needs
  neither. Not even a ping for anyone else.
- A remote caller must not make the service read a path it names: `POST /api/downloads` takes a
  magnet link or info-hash only (a `.torrent` is uploaded, validated, saved under a name the service
  picks), and the token check compares hashes in constant time. A non-loopback `http` address is
  refused by both the service and the window unless the owner opts in.
- **Take torrents out of the index only through `P2PShareService.PruneIndexAsync`.**
  `SearchIndex.Prune` alone leaves the service's in-memory set of known hashes wrong (a pruned hash
  could then never be looked up again, and sightings would be counted for rows that are gone) and
  forgets to remember what was pruned (so the crawler would put it straight back). Downloads and
  shares are passed as a keep list and are never pruned. A limit below `MinIndexMaxTorrents` is
  raised to it, so a typo can't empty the index.
- **Keep the UI thread off the database.** The index reaches hundreds of megabytes. `SearchTab` runs
  queries in a task and picks the result up on a UI timer; `TotalIndexed()` is a cached count.
- A magnet link copied for a *download* must not include trackers: a private tracker's address holds
  the user's passkey.
- Hand the shell folders only (`Shell.OpenFolder`), never a file path built from torrent contents.

- **The UI sources compile for the browser too** (`P2PShare.Web`): no engine types in them
  (`P2PShare.Core`'s engine assembly isn't referenced; use `TorrentText`, not `P2PShareService`), no
  blocking calls (`MessageBox.Show`, `ShowDialog`, `.Wait()`, `Thread.Sleep` throw or freeze a browser;
  use `Dialogs/Ask.cs`), and anything a browser can't do (processes, paths) guarded by
  `OperatingSystem.IsBrowser()` or kept in `LocalEngine.cs`. Lay out from `Responsive`, not from
  fixed coordinates.
- **Colours and fonts live in `p2pshare.css`, not in code.** A value set on a control beats every rule
  and ignores dark mode, so no tab or dialog sets `BackColor`, `ForeColor` or `Font`. A control that
  needs a variant takes a style class (`primary`, `status`, `mono`, `console`, `statusbar`), and the
  class gets its rule in the sheet. `ThemeTests` fails on a sheet with a warning, on a class that has
  no rule (or a rule nothing uses), and on a control type the window uses that the sheet neither styles
  nor lists as left to the theme tokens.

## Non-obvious gotchas found the hard way

### MonoTorrent

- **`DownloadMetadataAsync` may not return after its token is cancelled.** Awaiting it directly
  hung shutdown and pinned lookup workers. Keep the `WaitAsync` + abandon pattern in
  `TryFetchMetadataAsync`.
- The default connection limits (8 half-open, 150 total) make parallel lookups queue behind each
  other and mostly time out; `TorrentEngine` raises them (now 96 half-open, 400 total, from the
  settings). The half-open limit is the one that binds; `MaximumConnections` never did (at most ~15
  connections were established at once). They are engine-wide, so downloads share them.
- **Throughput is `workers ÷ time per lookup`.** A lookup that resolves takes ~3 s (90% under 8 s);
  every failure runs to the full timeout, so a 25 s timeout mostly parks workers. 48 workers with a
  12 s timeout and 96 half-open took the index from ~720 to ~1,630 per hour; 64 / 12 s / 128 gave
  ~2,200 but spun once in two 30-minute runs (README, "How fast the index grows"). Re-measure with
  a throwaway console harness and a temporary `P2PSHARE_HOME` (never the real data folder), 8+
  minutes per setting, discarding the first two; single runs vary ±30%.
- **DHT-thread spin.** On 3.0.2, 128 lookups with 256 half-open spun in all three runs, about six
  minutes in: one thread at ~100% of a core, memory 550-575 MB, shutdown hitting its limit. At 64
  workers 2 of 8 runs spun; at 48 none (two runs). (Earlier spin hunts labelled "128" were capped at
  64 by `MaxLookupWorkers`: check the harness's max in-flight count, not its arguments.) ClrMD stacks
  (attached from a second process, ClrMD 3.1 from the local NuGet cache) always show MonoTorrent's
  single static DHT `MainLoop` thread: `MessageLoop.ReceiveMessage` → `SendQueryAsync` →
  `GetPeersTask.ExecuteAsync` → `SendQueryAsync` → `ObjectEqualityComparer.Equals`. Awaits resume
  inline there (the loop is the SynchronizationContext and its `TaskCompletionSource`s don't use
  `RunContinuationsAsynchronously`), every search's logic runs on that one thread, a `GetPeersTask`
  has no cap on queries in flight, and pending queries are keyed by a 2-byte transaction id in a
  `Dictionary<BEncodedValue,…>`. `BEncodedString.GetHashCode` of 2 bytes gives 256 distinct values,
  measured at ~700 ns per lookup against ~30 ns. Likely a feedback loop (slower thread → timeouts and
  retries → more pending queries) rather than one bug; not proven. **MonoTorrent 3.9.0-alpha (June
  2026) did not spin** (see the next point for why the app still can't use it). With identical code
  at 128/12 s/256 it ran at CPU ~1.5% against ~7%, memory ~225 MB, 5,400-6,400 indexed an hour
  against ~4,500 (two 15-minute runs, 3 December). Re-measured 5 December with peer hints, 10-minute
  runs, same day: 48/12/96 gave 2,740/h on the alpha against 1,627 on 3.0.2 (132 against 281 MB);
  64/12/128 gave 4,104 against 2,161 (135 against 456 MB); 128/12/256 on the alpha (cap lifted,
  128 in flight) 6,717/h, 213 MB, no spin in any run. About 18% of lookups resolve on the alpha
  (15% at 128), 10-12% on 3.0.2. One alpha run took 25 s to shut down (lookups outlived their 5 s
  grace); the others 0.3 s. So on 3.0.2 keep 48 and the 64 cap; on a fixed MonoTorrent that behaves
  like the alpha, 64 could be the default and the cap could rise, after longer runs.
  `AppSettings.MaxLookupWorkers` caps workers at 64, and `TorrentEngine.DisposeAsync` and
  `Program.cs` bound the shutdown (8 s for the engine, 30 s for the host) so a spinning engine can't
  keep the window's process alive.
- **Stay on MonoTorrent 3.0.2: 3.9.0-alpha.unstable.rev0000 corrupts resumed downloads.** Checked
  5 December 2026 with two offline services on loopback (`TransferTests.cs`). A download that was
  paused, or stopped, and then resumed reached Seeding at 100% with whole 16 KB blocks still zeros on
  disk: 10 of 19 such downloads on the alpha (1-6 blocks each), 0 of 18 on 3.0.2. The zeros were
  still there after shutdown, and a re-check without fast-resume put the torrent back to 93.5-96.8%,
  so MonoTorrent had marked pieces done that were never written. It depends on timing: all of the
  corrupted ones ran while other transfers were going in the same process, and one such batch lost
  data in 6 of 6 while another lost it in 1 of 8; alone, 0 of 2. Never-interrupted downloads (29
  checked) were always intact, including with 40 lookups running in the same engine.
  `PauseAndResumeTests` runs three paused downloads side by side and compares the bytes; on the alpha
  it failed in 2 of 3 full core runs (a single paused download had caught it in 0 of 3), so run the
  core tests several times before trusting a newer MonoTorrent. rev0000 is the newest on NuGet as of
  that date. Once, the alpha also still held a just-finished file open for writing, so a plain
  `File.ReadAllBytes` of it failed with a sharing violation (3.0.2 never did; the tests read with
  `FileShare.ReadWrite`). The alpha also starts downloading a magnet link's files ~10 s after its
  metadata arrives: it closes the connection that delivered it and retries that peer only after
  10 s (the loopback folder download took 11-13 s against 0.9 s on 3.0.2). Its API is otherwise
  compatible: the solution built with no changes and 0 warnings, and the 400 tests there were before
  `TransferTests.cs` all passed on it. The only test-visible change: `IPieceWriter` gains
  `CreateAsync`, `GetLengthAsync` and `SetLengthAsync` (`BoundedShutdownTests`' fake disk).
- **A magnet link's trackers are one tier**: a lookup announces to one of them, chosen at random, and
  to another only if that fails (seen offline with two loopback trackers). So a tracker added beside
  others is used only sometimes; that is why a hinted lookup lists the hint tracker alone.
- **A metadata-only lookup can't be given peers.** `DownloadMetadataAsync` uses the internal
  `StartAsync(metadataOnly: true)` on a private manager. A manager from `AddAsync(magnet)` + public
  `StartAsync()` switches to downloading the files as soon as the metadata arrives, and is a public
  torrent (listed, announced). Peers reach a lookup only through a tracker or the DHT, hence
  `HintTracker`.
- **MonoTorrent 3.0.2's DHT node cache never worked here** (`AutoSaveLoadDhtCache`). It saves only
  from `ClientEngine.StopAsync`, and only once every torrent is stopped, including the private
  managers of metadata lookups; the app stops the public torrents and disposes the engine while
  abandoned lookups are still winding down, and a stop after dispose throws, so nothing was ever
  written (`DhtNodeCacheTests` shows it on a raw `ClientEngine`). And had it been written, it would
  not have loaded: `SaveNodesAsync` returns a bencoded list but `StartAsync(bytes)` reads a flat
  string of 26-byte nodes. So the engine's DHT is made through `Factories.WithDhtCreator`, the auto
  cache is off, and `TorrentEngine` saves the flat form itself and passes it to `Add` before start.
- MonoTorrent's own DHT does answer `get_peers` and store `announce_peer`s, but keeps them internal
  (`DhtEngine.Torrents`, `TokenManager`); the public `PeersFound` event is only for its own searches.
- It won't unregister a manager that is still running, throws on adding the same torrent twice, and
  `StopAllAsync` can throw while a torrent is still starting or hashing.
- **An upload limit starves the peer it limits** (3.0.2 and the alpha alike, loopback test, cause not
  found). With the seeder at `MaxUploadKBps` 200, the downloader got bursts of ~200 KB, after which
  its side closed the connection, and retried the seeder 10 s, then 30 s later: a few KB/s on average.
  MonoTorrent logs only "Closing connection". The loopback tests avoid rate limits for this reason.
- Stopping a torrent closes its files; if the disk never answers, stopping never finishes, and only
  the bound in `TorrentEngine.DisposeAsync` gets the app out (`BoundedShutdownTests` stalls an
  `IPieceWriter` from `Factories.WithPieceWriterCreator`; without the bound it hangs past 30 s).
- **A busy fast-resume file can fail a stop or half-finish a remove** (3.0.2). MonoTorrent writes it
  with no lock from several places. `StopAsync` saves it after the torrent has already stopped and
  lets a failed write escape; `RemoveAsync`'s default mode deletes the cache files unguarded, after
  unregistering the torrent. This made "Stop Sharing" throw once in CI (probably a virus scanner
  reading the new file; the log can't show it). So stop through `TorrentEngine.StopManagerAsync`,
  and remove with `KeepAllData` and delete the files with `DeleteCacheFileAsync` (tests in
  `ServiceTests`).
- **A busy fast-resume file leaves a starting torrent in Starting (or Hashing) for good** (3.0.2,
  reproduced). `TorrentManager.StartAsync` runs `StartingMode.WaitForStartingToComplete` as a task
  nobody awaits, and that saves a complete torrent's resume file with no try/catch before leaving
  Starting; a torrent that had to be hashed first (no resume file, or an unusable one, as after a
  restart) stays in `Hashing` with `HashChecked` true while it saves. If the write throws, nothing
  sees it and the state never changes: stop and start by hand is the only way out of stock
  MonoTorrent. So every start goes through `TorrentEngine.StartManagerAsync`, which watches the
  torrent (`StaysStartingAsync`: Starting, or Hashing once the check is done, for `StartingGrace`,
  5 s) and, if it sticks, stops it, waits and starts it again, up to 12 times; after that it is left
  Stopped, which the user can see and start. Tests in `ServiceTests` (stop and resume with the file
  held, held for good, and a restart with an unusable resume file) failed on the 3.0.2 behaviour
  (state still Starting/Hashing after 60 s) and pass with the watcher. The Hashing case is
  Windows only: elsewhere MonoTorrent deletes an unusable resume file (allowed while it is open) and
  writes a new one, so on Linux nothing stays busy and the test is skipped there.

### Browser (WebAssembly)

- **Use the latest Majorsilence.Forms**, and fix framework gaps upstream with a pull request.
- GitHub's runners carry the .NET 11 SDK beside the 10 that `setup-dotnet` installs, and `dotnet`
  picks 11, which wants `wasm-tools-net10` for a `net10.0-browser` build (NETSDK1147). The web jobs
  write a `global.json` for SDK 10 first.
- A bundle without `wasm-tools` loads and then stays blank: SkiaSharp's native library isn't linked
  (`TypeInitialization_Type, SkiaSharp.SKImageInfo` in the console). `build-web.sh` checks the size of
  `dotnet.native.wasm` for this.
- Reflection-based JSON is off and trimming strips record constructors: `JsonSerializerIsReflectionEnabledByDefault`
  and `TrimmerRootAssembly P2PShare.Client` keep the client working.
- The framework's accessibility and inserted-text scripts load from `data:` URLs, so the page's
  Content-Security-Policy needs `data:` in `script-src`.
- Up to 26.11.20 the mouse wheel scrolled nothing in a browser and text inserted without a key press
  (emoji picker, dictation, some phone keyboards' digits) never reached a text box. 26.11.21 has the fixes
  (Majorsilence.Forms #764, #765); the wheel was checked in headless Firefox on Linux, the text input not.
- Browser pane phone emulation (width under 768) reports a pixel ratio of 2 but sizes the canvas at 1x,
  so everything looks twice as big. It is the emulation, not the app: check with `devicePixelRatio`
  forced to 1 before the app starts. Touch scrolling can be exercised with synthetic touch
  `PointerEvent`s. To force it: open a same-origin text page (`/app.css`) in the tab, set the mobile
  preset, define `window.devicePixelRatio` as 1 with `Object.defineProperty`, then
  `document.open(); document.write(await (await fetch('/')).text()); document.close()` (an inline
  `<script>` in the page is blocked by its Content-Security-Policy, so it has to be set first).
  Playwright's `device_scale_factor` does the same. With a real forced scale factor
  (`--force-device-scale-factor=2` or `3`, `no_viewport`) the canvas is 2x/3x and the layout is right, so
  high-density phones are not affected.
- Fonts and glyphs in the browser: the framework's built-in fonts have no CJK, so a Chinese or Japanese
  torrent name draws as boxes (not the theme's doing); a font looked up by name that the browser lacks, a
  family list or a bold face, answers with its monospace default (see "The window's look").
- Up to 26.11.20 a browser also drew a box for characters the UI font lacks although a bundled font
  has them (a password box's U+25CF, arrows). Fixed in 26.11.21
  ([#771](https://github.com/majorsilence/Majorsilence.Forms/pull/771)).
- Driving the page from the Browser pane: the `type` action doesn't reach a text box (the inserted-text
  gap above); the `key` action with space-separated keys does, and `ctrl+a` then keys replaces the text.
  The colour scheme (`resize_window` `colorScheme`) is followed live, with no reload.
- **https behind a reverse proxy works** (checked 9 December 2026). The service ran in a Linux container
  (`mcr.microsoft.com/dotnet/sdk:10.0` plus `dotnet workload install wasm-tools` and python3, about
  270 MB, to run `build-web.sh` there), on a scratch `P2PSHARE_HOME` with one `--add-user` login, and
  Caddy (`local_certs`, `reverse_proxy 127.0.0.1:6980`) or nginx ran in containers sharing its network
  namespace (`--network container:NAME`, so 127.0.0.1 is the service as the README says), ports published
  on 127.0.0.1. Use a host name ending in `.localhost` (`p2pshare.localhost`): browsers resolve it to
  loopback, and the service treats only `localhost` itself as local, so the cookie is `Secure` as on a real
  name (on plain `localhost` it isn't). Seen: sign-in, a `Secure; HttpOnly; SameSite=Strict` cookie, 403 for
  a change with no CSRF header, a foreign `Origin`, the upstream's own `Origin` or `Sec-Fetch-Site:
  cross-site`, polling once a second over h2 and no WebSocket (Caddy's access log shows no upgrade), a
  spoofed `X-Forwarded-*` from the client ignored by Caddy, `Prune now` from the real UI (a POST with
  cookie and CSRF header), File > Sign out (cookie gone, back at the sign-in page). Same flow in Edge 158,
  Firefox 159 and Playwright's WebKit build, all on Windows. A plain `http://0.0.0.0:...` is refused
  (exit 2) and starts with `--allow-insecure-remote`; `http://x.localhost` is refused too.
- **nginx's `$host` drops the port**, so the README's snippet answered sign-in with 403 on any port but
  443 (`Origin: https://host:8444` against `Host: host`). It now says `$http_host`; Caddy passes `Host` on
  unchanged. `A_request_is_from_the_page_when_its_origin_is_this_host` has the case.
- **Driving browsers for this:** the built-in browser pane refuses a self-signed certificate
  (ERR_CERT_AUTHORITY_INVALID, no click-through for a tool), and trusting the proxy's CA in the Windows
  store is the owner's call. A scratch venv with `playwright` drove Edge (`channel="msedge"`,
  `ignore_https_errors`) and Playwright's WebKit; the installed Firefox was driven with `selenium` (it
  fetches geckodriver) with `accept_insecure_certs` and a throwaway profile. Playwright's own Firefox build
  would not start here (side-by-side configuration error: a missing VC++ runtime). The WASM app makes its
  requests from a worker, so `page.on("request")` misses them: count in the proxy's access log. The
  canvas is clicked by coordinates (at 1100 px wide: File 25,15; Sign out 57,43; Network tab 255,45;
  Prune now 778,297).

### Majorsilence.Forms

- Status strip items are a fixed 120 px unless the app calls `Application.SetDefaultFont`; the main
  window uses its own two labels instead.
- **Majorsilence.Forms (Avalonia backend) docks children in the order they're added — opposite of
  classic WinForms convention.** A `Dock = DockStyle.Fill` control must be added to `Controls`
  *first*, then `Dock.Top`/`Dock.Bottom` bars added after it — otherwise the fill control's header
  chrome (confirmed specifically: a `TabControl`'s tab-strip) silently fails to render, with no
  error. See `MainForm.cs` for the working order. This cost real time to isolate — don't "fix" it
  back to WinForms order without re-testing under a real display.
- `System.Drawing.Color`/`Point`/`Size`/`Rectangle` are the real cross-platform
  `System.Drawing.Primitives` types and work with a plain `using System.Drawing;`. But
  `ContentAlignment`, `Font`, `Image`, `Bitmap` etc. are **not** — those are Majorsilence's own
  reimplementations (`Majorsilence.Forms.ContentAlignment`, `Majorsilence.Forms.Drawing.Font`, ...).
  Writing `System.Drawing.ContentAlignment` compiles-fails with a forwarded-assembly error; use the
  bare name with `using Majorsilence.Forms;` (or `Majorsilence.Forms.Drawing`) in scope instead.
- `Majorsilence.Forms.Timer` collides with `System.Threading.Timer` the instant `ImplicitUsings` is
  on (it is, by default). Alias it: `using Timer = Majorsilence.Forms.Timer;` in any file that uses
  a UI timer.
- Controls may only be touched from the UI thread, so tabs poll on a UI timer. Refill a list with
  `ListViewSync.Repopulate`: a plain clear-and-refill drops the selection before a button can use it.
- The Settings tab is nearly full at the default window size; check that "Save Settings" is still
  visible after adding anything.
- The headless renderer used by the tests keeps showing what it first drew: a later change to a
  `Label` or `TextBox`, or a tab chosen from code, doesn't appear in the PNG. Assert on properties,
  and judge appearance in the real window.
- The framework is genuinely beta (NuGet `Majorsilence.Forms` 26.11.21 at time of writing). If a
  control behaves oddly, don't assume it's your code first — reflect on the installed assembly
  (`typeof(Majorsilence.Forms.Whatever).Assembly.GetExportedTypes()` / `GetMethods()`) to check the
  real API surface rather than trusting memory of classic WinForms, and sanity-check suspicious
  layout behavior in isolation (a 10-line throwaway Form) before assuming your composition is wrong.
- No visual designer exists yet for this framework — everything is hand-written control composition
  in code, same as this project already does.

### The window's look (theme)

- `src/P2PShare.Desktop/p2pshare.css` is all of it: `@theme "P2PShare" extends Light`, a `:root` palette
  (`--page`, `--bar`, `--paper`, `--ink`, `--brand`, ...) mapped onto the framework's tokens, the same
  names overridden in `@media (prefers-color-scheme: dark)`, then type rules and a few classes. It is an
  embedded resource in `P2PShare.Desktop` and, under the same name, in `P2PShare.Web`
  (`P2PShare.Desktop.p2pshare.css`). `AppTheme.Apply` loads it once, first thing in `MainForm`'s and
  `StartupProblemForm`'s constructors: before the first control exists, and because the Avalonia backend
  only reads the OS's dark setting once Avalonia has started, which constructing a `Form` does. A missing
  resource or a sheet the framework refuses applies nothing, logs one line to stderr and leaves the
  built-in theme (`AppTheme.TryLoad`, tested); it never stops startup.
- **The View menu** (Match the system, Light, Dark) sets `UiState.ColorScheme`, saved with `SaveUi()`. On
  System the window follows the OS live, and a browser follows `prefers-color-scheme` live.
- **To change the look**, start the desktop window with `P2PSHARE_THEME_FILE` set to the sheet's path:
  it is read instead of the embedded copy (not in a browser), so an edit needs only a restart, no
  rebuild. Then run `ThemeTests`, which parses the sheet with the framework's own diagnostics and
  fails on any error or warning. The web build embeds the file at build time like the desktop one.
- What the framework's CSS subset can't do, found by trying it (26.11.20); the sheet works around each:
  - Only `Button`, `LinkLabel` and `TrackBar` take the whole set of state pseudo-classes (`:hover`, `:active`, `:disabled`, `:focus-visible`);
    `TextBox` takes `:focus`. A `Button` state must set `color` itself or the text keeps the last one.
    Tabs, menus and list rows have no `:hover` of their own: `TabStrip::item:hover`,
    `Menu::item:hover`, `ListView::selection`. A tab strip shows hover only with `TabControl.HotTrack`
    (set in `MainForm`).
  - A read-only `TextBox` ignores a rule's background and paints the window colour, so the log
    (`TextBox.console`) sets a text colour only.
  - A `GroupBox`'s frame comes from `--border-low-color` (an etch from `--control-high-color`, set to the
    page colour so it vanishes) and cannot be rounded by a rule. There is no `ListView::header` part:
    the headers take `--control-mid-color`. The title bar takes `--accent-color-2` and
    `--foreground-color-on-accent`; both are neutral here, so the bar matches the menu in light and dark.
  - A rounded border of width 0 drew a one-pixel Skia hairline in 26.11.20, boxing the window's caption
    buttons (they are `Button`s). The sheet's `Button` therefore has a 1 px *transparent* border. Fixed in
    26.11.21 ([#766](https://github.com/majorsilence/Majorsilence.Forms/pull/766)), so `border: none` would
    do again; the sheet still has the transparent border.
  - A `font-family` list is resolved by name, and a browser's font manager answers a name it doesn't know
    with its default face, a monospace one. Naming "Segoe UI" first turned the whole browser UI into
    typewriter text. So the sheet names no family for the window (the framework picks Segoe UI on
    Windows and a built-in font in a browser); `TextBox.mono` names Consolas and friends, and gets
    monospace in a browser, which is what it wants. The window's size is `Form { font-size: 12px }`,
    what `MainForm`'s `Font = Tahoma 9` was before the theme: `Responsive`'s toolbar and column widths
    are measured for it, and 13 px clipped "Copy magnet link" and pushed the fifth tab off a 375 px phone
    (the framework's own default is 14, bigger still). Don't set `--font-size` or `--item-font-size`.
    The sheet has no `font-weight` either: the same by-name lookup finds no bold face in a browser, and
    a bold primary button came out monospace. `ThemeTests` checks all of this.

## Tested on a real network

Seen working on Windows, on a home connection behind a double NAT (so the crawler's port was *not*
reachable from outside):

- Bootstrap, BEP 51 sampling and metadata lookups: a two-day run indexed about 66,000 torrents.
  With the current defaults (48 lookups, 12 s timeout, 96 half-open) a 30-minute run indexed about
  1,630 an hour, against about 720 with the previous 32 / 25 s / 64.
- UDP tracker scrapes from the built-in list.
- Passive `get_peers`/`announce_peer` observation only as a trickle (a couple of dozen entries had a
  "Seen" count above 1). How it behaves with a reachable port is untested.
- **A real download finishing and producing a good file** (6 December 2026). The Debian 13.8.0
  `netinst` ISO (794,820,608 bytes), started by uploading its official `.torrent` to a headless
  service on the default data folder (`POST /api/downloads/torrent`; the window was not involved).
  It took about two minutes (4.4 MB/s a minute in, `AvailablePeers` 84), the transfer reached
  Seeding, and the file's SHA-256 matched the sum Debian publishes. The service then stopped
  cleanly on Ctrl+C. The `.torrent` carries a web seed (`url-list`), and nothing recorded how many
  bytes came from peers and how many from the web seed, so this does not show that peer transfers
  alone work on the public network (the magnet download below does). An earlier attempt on a 2.8 GB
  ISO had reached 58% when the app was closed.
- **A real download from a magnet link alone, from peers only** (9 December 2026). "Big Buck Bunny"
  (Blender Foundation, CC-BY 3.0; info-hash `dd8255ec...6d1c`, 276,445,467 bytes, 3 files, 1,055
  pieces of 256 KB, the WebTorrent demo torrent) was added with `POST /api/downloads` to a headless
  service (`--no-web`) on the default data folder, as `magnet:?xt=urn:btih:<hash>` and nothing else.
  The BEP 9 metadata fetch took under 20 s; a poll every 10 s saw 60 peers and 9.2% at 20 s, then 106
  peers and Seeding at 100% at 40 s (14.5 MB/s at the peak, about 7 MB/s on average), still behind a
  double NAT. A magnet link's metadata is only the info dictionary, so the engine had no web seed to
  use (the saved metadata holds just `announce-list` and `info`, no `url-list`): every byte came over
  peer connections. Checked outside MonoTorrent with a script: the info-hash recomputed from the saved
  metadata matched, all 1,055 piece SHA-1s matched the files on disk, and the mp4 (276,134,947 bytes)
  has SHA-256 `ae51005850b0ff757fe60c3dd7a12d754d3cd2397d87d939b55235e457f97658`. Not recorded: how
  many peers sent data, or whether they were found through the DHT or the built-in trackers (the engine
  adds those to every magnet). The service stopped cleanly on Ctrl+Break (5 s; a script can send it
  with `CREATE_NEW_PROCESS_GROUP` and `CTRL_BREAK_EVENT`). The transfer was removed through the API
  (`settings.json` back to its earlier download list) and the files deleted afterwards.

Not yet confirmed — try these when you can:

- The Linux service on a real server with a real phone (see the next section for the container run).

- Pause, resume and restart of a download against real peers (only tested on loopback between two
  offline services, `TransferTests.cs`), and a download that is much slower or has few peers than the
  two above.
- Whether the crawler's UDP port is reachable from outside when the port mapper maps it on both
  routers: the 6 December run's log shows a mapping created on the upstream device as well as on the
  first router, but reachability was not checked.
- Another machine downloading something shared from this app.
- HTTP tracker scrapes against a real tracker (only tested against a fake).
- The desktop window on Linux or macOS against real traffic.

Port and bandwidth settings only apply at the next start (by design, and the Settings tab says so).

## Tested as a Linux server (Docker, offline)

11 December 2026, from this repository's own scripts (`publish.sh`, `build-packages.sh`, nfpm), two
packages with rising versions. A Debian 13 container running systemd (`--privileged --cgroupns=host`),
outbound traffic dropped with iptables except loopback and replies, so nothing reached the public
network (the DHT bootstraps just failed). `apt-get install` of the `.deb`, `p2pshare-service
--add-user`, Caddy (`local_certs`) sharing the container's network. Two instances found each other
through a small BEP 15 tracker on 127.0.0.1: the packaged service shared 200 MB and downloaded 100 MB
from the second one, byte for byte.

- Edge (Playwright) signed in over https at 375 and 1280 px: cookie `HttpOnly`, `Secure`,
  `SameSite=Strict`; `web-sessions.json` owner-only and without the cookie's value. Both browsers were
  still signed in after `systemctl restart` and after upgrading the package.
- Neither transfer was re-read: after each restart or upgrade the new process had read about 520 KB
  (`rchar` in `/proc/PID/io`) and logged "Resumed seeding". The control, `touch` on one shared file,
  read 200 MB and said so. That is the cheap way to check for re-hashing.
- In the built-in browser pane (http on `localhost`, since it refuses a self-signed certificate), at
  375 px and 1024 px: sign-in, File > Change password (wrong current password refused with the reason;
  the change signed the two Edge browsers out, which stayed out after a restart, while this one stayed
  in), File > Sign out, sign-in with the new password. Neither typed password appeared in the DOM or
  accessibility mirror.
- Not covered: a certificate a browser trusts, a real phone, a real server, the DHT node cache
  against real nodes (there were none), `.rpm` systems.

## Known gaps / not yet built

- **Pruning is new and has only run on test data.** The default cap is 500,000 torrents (about 2 GB),
  so a real index takes about 11 days at 1,630 torrents an hour to reach it, and pruning has not been
  seen working on a real index near the cap. `P2PShareService` keeps every indexed hash in memory
  (estimated 60 MB at the cap).
  "Last seen" moves when a torrent is resolved or a `get_peers`/`announce_peer` query names it, not on
  a sample, so with an age limit most rows are "indexed more than N days ago and not asked about".
  Choosing what goes when over the size cap sorts the whole table (a second or two at 500,000 rows,
  holding the index's lock); it is rare, but it is a pause.
- **Lookups, not discovery, limit how fast the index grows.** The crawler hears of about 70,000
  hashes an hour and the lookups resolve a few thousand; the defaults (48 workers, 12 s, 96 half-open)
  gave about 1,630 an hour in a 30-minute measurement, up from about 720. Faster settings exist but
  risk the DHT-thread spin described in the README.
- Sorting by a column other than the default reads the whole table (about 0.3 s at 66,000 rows, off
  the UI thread).
- Not yet checked by eye in the real window: header-click sorting, the Yes/No box on Remove, the tab
  highlight after Ctrl+F, the restored window size, and the index row on the Network tab (limits,
  "Prune now", "Shrink file"). They are covered only by headless tests, if at all.
- **The theme is new** (`p2pshare.css`, see "The window's look"). Looked at by eye on Windows: the desktop
  window in light and dark, every tab, the View menu, a context menu, hover and selection; and in the
  browser (Chromium pane) at 375, 768 and 1280 px in light and dark, following the pane's colour scheme
  live, with the sign-in page. Not looked at: the "Show files" dialog, the About box and the Remove
  confirmation in the final sheet; macOS and Linux (no Segoe UI there, the framework picks another face);
  Safari, Firefox, a real phone. Everything else about it is covered by `ThemeTests` only, which can't
  judge appearance.
- **Seeder counts go stale in a large index.** One batch of 70 every 15 seconds means a full pass
  over 66,000 rows takes about four hours, far longer than the 30-minute refresh age.
- Search covers torrent names only, not the file names inside a torrent.
- **Peer hints are new and only proven offline** (a test resolves metadata from a hinted seeder with
  no DHT or tracker). Token-checked `announce_peer`s only reach a crawler whose port is reachable,
  so behind a double NAT there are few hints: there, 3.0.2 indexed 1,627 and 2,161 an hour with them
  (48 and 64 workers, 5 December) against 1,630 and 2,160-2,194 before them. With a reachable port
  their effect is unmeasured (`LookupsWithHints` / `HintedLookupsResolved` on the service count it;
  not shown in the UI).
- Categories are a heuristic tuned on a small sample; "Hide adult" is not a safety filter.
- The bounded engine shutdown is tested (a stalled disk, `BoundedShutdownTests`); the abandoned-lookup
  path in `TryFetchMetadataAsync` and the 30 s host bound in `Program.cs` are not.
- **The lookup settings (workers, timeout, connection limits) are not on the Settings tab**, and the
  DHT-thread spin described under MonoTorrent above has no fix in 3.0.2, the version in use. The
  3.9.0-alpha doesn't spin but corrupts resumed downloads (MonoTorrent above), so it can't be used yet.
- Each lookup is given up to four trackers but announces to one (one tier, see MonoTorrent above), so
  at ~4 lookups a second each of the six built-in trackers sees a lookup every second or two (a start
  and a stop announce each).
- Android and iOS heads aren't scaffolded (README "Other platforms").
- **The browser version is new.** Checked in the app's Chromium pane at phone, tablet and desktop
  sizes, with synthetic touch for scrolling, and over https behind Caddy and nginx with a self-signed
  certificate in Edge, Firefox 159 and Playwright's WebKit build on Windows (see "Browser
  (WebAssembly)"). Not checked: a real phone, real Safari (Playwright's WebKit is not Safari), other
  operating systems, a certificate a browser trusts, the service's own https, and a proxy on another
  machine (`--trusted-proxy`). About 8 MB to load (brotli). There are no roles.
- **Headless mode is new and thinly exercised.** Run from a console on Windows it answered a client
  over loopback, indexed real torrents and finished a real download started through the API (see
  "Tested on a real network"); the tests cover the API and the client end to end. Not
  done: the systemd unit has run only in a container (see "Tested as a Linux server"), never on a real
  machine; the Windows and launchd services (the job template in `deploy/`, the `New-Service` commands
  in the README) are untested; https with a certificate a browser trusts, a window on another machine, and
  looking at the window while connected to a service. A force-killed service leaves its UPnP mapping
  until the lease lapses (a graceful stop removes it) and a stale `service.json`, which `FindLocal`
  ignores because it checks the process is alive.
- Headless limits: one token for windows and scripts, and web logins that all have full control; the
  window polls once a second (no push); the service logs one line per indexed torrent only at debug level; `ShareAsync` lets a token holder share any path
  the service's user can read, by design (the token is full control of what the machine shares).
- `DhtCrawler`'s routing table is a flat capped dictionary, not real Kademlia k-buckets — fine for a
  crawler (the goal is maximum exposure to passing traffic, not efficient routing), but worth
  knowing if you extend it.
