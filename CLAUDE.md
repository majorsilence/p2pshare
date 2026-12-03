# P2PShare

A file-sharing client in the spirit of Napster/Kazaa/eMule, but search is powered by crawling the
BitTorrent mainline DHT instead of any central server. Full design rationale is in `README.md` —
read that first for the "how search actually works" section.

## Status

The MVP is built, has an offline test suite and CI, and runs against the real public network on
Windows: the crawler joins the DHT, the search index fills and tracker seeder counts appear. A real
download completing end-to-end has still not been confirmed — see "Tested on a real network" below.

## Build / run / test

Requires the **.NET 10 SDK** (`dotnet --version` should show `10.x`). On Ubuntu/Debian, `apt-get
install dotnet-sdk-10.0` works if the Microsoft package feed isn't registered; otherwise use the
official install script.

```bash
dotnet build
dotnet run --project src/P2PShare.Desktop
dotnet test
```

Settings, the search database, and MonoTorrent's cache (fast-resume, DHT node cache) live under
`~/.p2pshare/`; set `P2PSHARE_HOME` to put them somewhere else (use this to try things without
touching real data). Downloaded/shared files default to `~/P2PShare Downloads/`.

On Windows a running copy of the app locks its build output, so rebuilding the same configuration
fails until it is closed.

**Tests must stay offline** — no public DHT, real tracker or real router. Use
`new P2PShareService(settings, enableNetwork: false)`, give `DhtCrawler` an empty bootstrap list,
bind port 0, and use the loopback fakes (`FakeTrackers.cs`, the fake NAT device in
`PortMapperTests.cs`). Both `src` projects expose internals to their test project. The UI tests
render the real forms on Majorsilence.Forms' headless backend; set `P2PSHARE_UI_SNAPSHOTS` to a
folder to keep the PNGs. CI (`.github/workflows/ci.yml`) runs the core tests on Windows and Ubuntu
and the UI tests on Windows.

## Architecture

- `src/P2PShare.Core/` — no UI dependency, this is where almost all the interesting logic is.
  - `Dht/DhtCrawler.cs` — a from-scratch, minimal Mainline DHT (BEP 5) node using
    `MonoTorrent.BEncoding` for message encode/decode. It bootstraps from public routers, does
    `find_node` random walks, and learns info-hashes two ways: by asking nodes for samples (BEP 51
    `sample_infohashes`, which works behind NAT) and by recording the info-hash in each
    `get_peers`/`announce_peer` query other nodes send it (which mostly needs a reachable UDP port).
    This is deliberately a separate DHT implementation from MonoTorrent's own (see below).
  - `Engine/TorrentEngine.cs` — wrapper around `MonoTorrent.Client.ClientEngine`: metadata lookups
    (BEP 9) for hashes the crawler found, using peers from MonoTorrent's *own* DHT and optionally
    some trackers; real downloads; creating and seeding torrents from local files.
    `Engine/DownloadSource.cs` parses magnet / info-hash / `.torrent` input.
  - `Net/PortMapper.cs` — asks the router (UPnP / NAT-PMP, via Mono.Nat) to forward the crawler's
    UDP port, renews it, removes it on exit, and warns about double NAT / CGNAT.
  - `Net/TrackerList.cs` — built-in, user-editable tracker URLs. `Net/TrackerScraper.cs` — seeder
    and leecher counts from UDP (BEP 15) and HTTP (BEP 48) scrapes.
  - `Search/SearchIndex.cs` — SQLite + FTS5 (falls back to `LIKE` if FTS5 isn't compiled into the
    SQLitePCLRaw provider in use) local index. `Search/ContentClassifier.cs` — guesses a category.
  - `Settings/AppSettings.cs` — JSON settings, saved atomically; remembers downloads and shares.
    `LookupWorkers`, `LookupTimeoutSeconds`, `MaxHalfOpenConnections` and `MaxConnections` set how
    hard the background lookups work (defaults 48 / 12 s / 96 / 400; JSON only, not on the Settings
    tab; clamped in `P2PShareService`, workers to 64).
  - `Util/ExpiringSet.cs` — size-capped, time-limited "already tried" set.
  - `P2PShareService.cs` — the only class the UI talks to. Wires crawler → bounded-channel resolver
    worker pool → search index, runs the scrape loop and port mapper, and restores downloads and
    shares on startup. A hash shed from the full queue (DropOldest) is removed from `_attempted`
    again via the channel's `itemDropped` callback, so it is queued anew when seen again.
- `src/P2PShare.Desktop/` — Majorsilence.Forms UI (desktop/Avalonia backend only so far — see
  README's "Other platforms" section for how to add Android/WASM/iOS heads from the same code).
  One file per tab in `Tabs/`, dialogs in `Dialogs/`, shared formatting, status notices and shell
  calls in `UiHelpers.cs`.
- `tests/P2PShare.Core.Tests/`, `tests/P2PShare.Desktop.Tests/` — xunit.v3.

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
- A sampled hash only proves a torrent exists, so it must not raise the "Seen" popularity count.
- Bump `ContentClassifier.Version` when the classification rules change, so stored labels are redone.
- A new database column goes in both `CREATE TABLE` and `AddMissingColumns`; `ReadResult` depends on
  the column order in `SelectColumns`.
- Hold `Settings.SyncRoot` while reading or changing the settings lists.
- **Keep the UI thread off the database.** The index reaches hundreds of megabytes. `SearchTab` runs
  queries in a task and picks the result up on a UI timer; `TotalIndexed()` is a cached count.
- A magnet link copied for a *download* must not include trackers: a private tracker's address holds
  the user's passkey.
- Hand the shell folders only (`Shell.OpenFolder`), never a file path built from torrent contents.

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
- **Intermittent DHT-thread spin.** With 128 lookups at once the engine twice went to 100% of one core
  with memory climbing and `Dispose()` never returning; 4 of ~20 runs at 64-128 spun in all (one at 64,
  about 12 minutes into a 30-minute run; lookups kept working), none at 48 (one 30-minute run).
  Runs that spin have much higher memory (400-550 MB against ~100 MB) from early on. A ClrMD stack of the spinning thread (the process was
  attached from a second one, ClrMD 3.1 from the local NuGet cache) showed MonoTorrent's own DHT
  message-loop thread (`MainLoop.Loop` → `MessageLoop.ReceiveMessage` → `DhtEngine.SendQueryAsync` →
  `GetPeersTask.ExecuteAsync` → `SendQueryAsync` → `ObjectEqualityComparer.Equals`) inside one long
  synchronous continuation chain: the single DHT thread is saturated by the iterative `get_peers`
  tasks the concurrent lookups start. It is inside MonoTorrent 3.0.2, not our code; lowering the
  concurrency is the only mitigation found. `AppSettings.MaxLookupWorkers` caps workers at 64, and
  `TorrentEngine.DisposeAsync` and `Program.cs` bound the shutdown (8 s for the engine, 30 s for the
  host) so a spinning engine can't keep the window's process alive.
- It won't unregister a manager that is still running, throws on adding the same torrent twice, and
  `StopAllAsync` can throw while a torrent is still starting or hashing.

### Majorsilence.Forms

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
- The framework is genuinely beta (NuGet `Majorsilence.Forms` 26.11.18 at time of writing). If a
  control behaves oddly, don't assume it's your code first — reflect on the installed assembly
  (`typeof(Majorsilence.Forms.Whatever).Assembly.GetExportedTypes()` / `GetMethods()`) to check the
  real API surface rather than trusting memory of classic WinForms, and sanity-check suspicious
  layout behavior in isolation (a 10-line throwaway Form) before assuming your composition is wrong.
- No visual designer exists yet for this framework — everything is hand-written control composition
  in code, same as this project already does.

## Tested on a real network

Seen working on Windows, on a home connection behind a double NAT (so the crawler's port was *not*
reachable from outside):

- Bootstrap, BEP 51 sampling and metadata lookups: a two-day run indexed about 66,000 torrents.
  With the current defaults (48 lookups, 12 s timeout, 96 half-open) a 30-minute run indexed about
  1,630 an hour, against about 720 with the previous 32 / 25 s / 64.
- UDP tracker scrapes from the built-in list.
- Passive `get_peers`/`announce_peer` observation only as a trickle (a couple of dozen entries had a
  "Seen" count above 1). How it behaves with a reachable port is untested.

Not yet confirmed — try these when you can:

- A real download finishing and producing a good file. The furthest seen: a 2.8 GB ISO with 58% of
  its pieces verified when the app was closed (it had restarted by itself after a relaunch).
- Another machine downloading something shared from this app.
- HTTP tracker scrapes against a real tracker (only tested against a fake).
- The desktop window on Linux or macOS against real traffic.

Port and bandwidth settings only apply at the next start (by design, and the Settings tab says so).

## Known gaps / not yet built

- **The index grows without limit** — nothing is ever pruned. After two days: about 66,000 rows and
  280 MB. `P2PShareService` also keeps every indexed hash in memory.
  **Backlog: add pruning.** Open points when it is built:
  - Settings for a maximum size or row count and a maximum age (by `last_seen_utc`, which has an
    index); a "Prune now" button and a count of what was removed on the Network tab.
  - Never prune a hash that is a download or a share.
  - Deleting a row already keeps the FTS table right (the `torrents_ad` trigger), but `_count` in
    `SearchIndex` only goes up, and `P2PShareService._indexed` is filled once at start. Both must
    follow a prune, or `Indexed: N` is wrong and a pruned hash can never be looked up again.
  - A pruned hash that the crawler samples again will just be looked up and re-added unless the
    pruner remembers it (for example by leaving it in `_attempted` longer); decide that on purpose.
  - Run it off the UI thread in small batches; the file only shrinks after a `VACUUM`, so say so in
    the UI instead of promising freed disk space.
- **Lookups, not discovery, limit how fast the index grows.** In a five-minute measurement the
  crawler found about 16 new hashes a second but ran about 1.5 lookups a second (32 workers, 25 s
  timeout, roughly one in six succeeding). The 1,000-slot queue stayed full, so most hashes were
  never looked up - and ones dropped from it are still marked "already tried" for 6 hours. A two-day
  run settled at about 1,300 indexed an hour.
- Sorting by a column other than the default reads the whole table (about 0.3 s at 66,000 rows, off
  the UI thread).
- Not yet checked by eye in the real window: header-click sorting, the Yes/No box on Remove, the tab
  highlight after Ctrl+F, the restored window size. They are covered only by headless tests, if at all.
- **Seeder counts go stale in a large index.** One batch of 70 every 15 seconds means a full pass
  over 66,000 rows takes about four hours, far longer than the 30-minute refresh age.
- Search covers torrent names only, not the file names inside a torrent.
- The address in `announce_peer` isn't passed to the engine as a peer hint, which would resolve more
  torrents.
- Shares are re-hashed at every start.
- Categories are a heuristic tuned on a small sample; "Hide adult" is not a safety filter.
- The shutdown-hang fix and the bounded engine shutdown have no automated test.
- **The lookup settings (workers, timeout, connection limits) are not on the Settings tab**, and the
  DHT-thread spin described under MonoTorrent above has no fix (a newer MonoTorrent might; 3.0.2 is
  the version in use).
- Lookups ask up to four trackers each, so at ~4 lookups a second the six built-in trackers see about
  three announces a second apiece (it was about one). Consider fewer trackers per lookup if that is a
  concern.
- Android/iOS/WebAssembly heads aren't scaffolded (README explains how to add them via
  `dotnet new majorsilenceforms --IncludeAndroid --IncludeWasm --IncludeiOS`).
- **Backlog: headless mode, and a client that connects to it.** Run the engine without a window, as a
  systemd service on Linux or a Windows service, and let the desktop app attach to a running service
  instead of running everything itself. Open points when it is built:
  - A new host project (for example `P2PShare.Service`, using `UseSystemd` / `UseWindowsService`)
    that starts `P2PShareService`, with a log to the journal or event log instead of the Network tab.
    `P2PShare.Core` already has no UI dependency, so this part is mostly wiring.
  - The tabs take the concrete `P2PShareService` and some reach through `service.Engine`. Put an
    interface in front of exactly what the UI uses, with a local implementation and a remote one, so
    the tabs don't care which they have.
  - The remote side needs request/response calls plus live updates (transfer progress, the activity
    log, crawler counters), so pick one transport that does both (HTTP with a streaming or SignalR
    channel, or gRPC).
  - Security comes first: listen on loopback only by default, require a token, and need TLS before
    it may listen on anything else. It exposes downloads and file sharing, so it must never be open.
  - Start-up must tell "a service is already running" apart from "start my own". Two copies on one
    data folder would fight over the database, the DHT port and the listen port, so use a lock or a
    pidfile and have the desktop app connect when it finds one.
  - Things that only make sense on the machine running the engine: "Open folder", the share-folder
    and `.torrent` pickers, and the clipboard-prefill. When connected remotely they must be hidden or
    changed (for example upload the `.torrent`), and `Shell.OpenFolder` must never be sent a path
    that came from the server.
  - Settings that apply at the next start need a "restart the service" path, and the service needs a
    config location that doesn't depend on a logged-in user's home folder.
  - The rule "a search never leaves the machine" becomes "never leaves the user's own service";
    keep seeder scraping on its own schedule, not triggered by a client's search.
  - Tests stay offline: the remote client should be testable against an in-process service on
    loopback.
- `DhtCrawler`'s routing table is a flat capped dictionary, not real Kademlia k-buckets — fine for a
  crawler (the goal is maximum exposure to passing traffic, not efficient routing), but worth
  knowing if you extend it.
