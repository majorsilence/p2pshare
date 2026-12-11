# Deploying P2PShare

How to install and run P2PShare on Windows, Linux and macOS, in the two ways it runs:

- **With a window** (the *window*, also called the desktop app): you open it, and it runs the whole
  engine itself (the DHT crawler, the search index, downloads and shares) while it is open. Closing the
  window stops everything.
- **Headless** (the *service*): the same engine with no window, started by the operating system and
  kept running. A window on the same machine or another one connects to it, and a browser can use it
  too (the same window compiled to WebAssembly, behind a login).

The two can be mixed: install both, run the service all the time, and open the window when you want to
look. A window started on the same machine, as the same user, finds a running service by itself and
shows it instead of starting a second engine.

Everything below is about *installing*. How the engine works is in [README.md](README.md); the
commands for the service's logins and https are in its sections
[Running headless](README.md#running-headless) and [From a browser](README.md#from-a-browser).

## Which package

Every package is self-contained (no .NET to install). They are attached to each
[GitHub release](https://github.com/majorsilence/p2pshare/releases); `SHA256SUMS.txt` is there too.

| | Window | Service (headless) |
| --- | --- | --- |
| **Windows** x64, arm64 | `p2pshare-<version>-win-<arch>-setup.exe` (or the zip) | The same installer, with its "Run the engine as a Windows service" option ticked; or `service\install-service.ps1` from the zip |
| **Linux** x64, arm64 | `p2pshare_<version>_<arch>.deb` or `p2pshare-<version>.<arch>.rpm` (or the zip) | `p2pshare-service_<version>_<arch>.deb` or `p2pshare-service-<version>.<arch>.rpm`; or `deploy/p2pshare.service` with the zip |
| **macOS** Apple silicon only | `p2pshare-<version>-osx-arm64.dmg` | `install-service.sh` in the `service` folder of `p2pshare-<version>-osx-arm64.zip` |

The zip (`p2pshare-<version>-<runtime>.zip`) holds both programs, `desktop/` and `service/`, and
installs nothing. Nothing is signed with a certificate a platform trusts, so each platform warns once
(see below).

## Where things end up

| | Data (settings, search index, token, logins) | Downloads and shares | Log |
| --- | --- | --- | --- |
| **Window**, any platform | `~/.p2pshare` | `~/P2PShare Downloads` | the Network tab |
| **Windows service** | `C:\ProgramData\P2PShare` (administrators and SYSTEM only) | `C:\Users\Public\Downloads\P2PShare` | the Network tab; warnings and errors in the Windows event log |
| **Linux service** | `/var/lib/p2pshare/.p2pshare` (the `p2pshare` user) | `/var/lib/p2pshare/P2PShare Downloads` | `journalctl -u p2pshare` |
| **macOS service** | `~/.p2pshare` (it runs as you) | `~/P2PShare Downloads` | `~/Library/Logs/P2PShare/service.log` (`/Library/Logs/P2PShare` for a system service) |

`P2PSHARE_HOME` moves the data folder, and the downloads folder is a setting. One engine at a time uses
a data folder: a second window or service on the same folder is refused with a message. A window that
finds no service in its own data folder starts an engine of its own, and next to a *system* service
(Windows, Linux) that is a second engine with its own index, competing for the same ports; connect the
window to the service instead (see "Connecting a window to the service").

## Windows

**Window.** Run `p2pshare-<version>-win-x64-setup.exe` (or `-win-arm64-`). It installs to
`C:\Program Files\P2PShare` with a Start-menu entry. The installer isn't code-signed, so SmartScreen
shows "Windows protected your PC": More info, then Run anyway. From the zip, unpack it anywhere and run
`desktop\P2PShare.Desktop.exe`.

**Service.** Tick "Run the engine as a Windows service" in the installer. Unattended:

```powershell
.\p2pshare-<version>-win-x64-setup.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /TASKS=service
```

or, from the zip, in an administrator PowerShell:

```powershell
.\service\install-service.ps1
```

This registers an automatic service named `P2PShare` (the engine, `P2PShare.Service.exe`), puts its
data in `C:\ProgramData\P2PShare` with access for SYSTEM and Administrators only (the token is kept
there), sends downloads to `C:\Users\Public\Downloads\P2PShare`, and restarts it after a crash. It
listens on `http://127.0.0.1:6980`.

```powershell
Get-Service P2PShare                                    # is it running
Get-Content C:\ProgramData\P2PShare\service-token       # the token (administrator PowerShell)
Restart-Service P2PShare
```

**Upgrade:** run the newer installer; it stops the service before replacing its files, and with the
service option ticked it registers and starts it again. **Uninstall:** Apps & features (or `service\uninstall-service.ps1` for the
service alone). Data and downloads stay.

## Linux

**Window.**

```bash
sudo apt install ./p2pshare_<version>_<arch>.deb        # Debian, Ubuntu (note the ./)
sudo dnf install ./p2pshare-<version>.<arch>.rpm        # Fedora
```

This installs the window in `/opt/p2pshare/desktop`, a `p2pshare` command and a menu entry. It needs a
graphical session.

**Service.**

```bash
sudo apt install ./p2pshare-service_<version>_<arch>.deb
sudo dnf install ./p2pshare-service-<version>.<arch>.rpm
```

This installs the engine in `/opt/p2pshare/service` and the systemd unit `p2pshare.service`, creates a
`p2pshare` system user whose home and data are in `/var/lib/p2pshare`, and enables and starts the service
at once (when systemd is running). The unit runs it with no way to write outside its data folder
(`ProtectSystem=strict`, `ProtectHome`, `NoNewPrivileges`) and restarts it after a crash. It listens on
`http://127.0.0.1:6980`.

```bash
systemctl status p2pshare
journalctl -u p2pshare -f
sudo cat /var/lib/p2pshare/.p2pshare/service-token         # the token
sudo p2pshare-service --add-user alice                     # a login for the web interface
```

From the zip instead (no package), the steps are at the top of `deploy/p2pshare.service`.

**Upgrade:** install the newer package; it stops the service first and starts it again afterwards (unless
you had disabled it). Browsers stay signed in, and shares and downloads resume without being read again
(a share whose files changed while the service was down is read again). **Uninstall:** `sudo apt remove p2pshare-service` (or `dnf remove`). The `p2pshare`
user and `/var/lib/p2pshare` stay, even on purge, because downloads live there:
`sudo rm -rf /var/lib/p2pshare && sudo userdel p2pshare` removes them too.

## macOS

**Window.** Open `p2pshare-<version>-osx-arm64.dmg` and drag `P2PShare` to Applications. The app is only
signed ad hoc and not notarized, so the first time macOS says it can't check it for malware. Either try
to open it once and then use System Settings, Privacy & Security, Open Anyway, or:

```bash
xattr -dr com.apple.quarantine /Applications/P2PShare.app
```

Apple silicon only; there is no Intel build.

**Service.** There is no installer package. Unpack `p2pshare-<version>-osx-arm64.zip`, remove the
quarantine flag from the folder (as above, but for the unpacked folder), and run the script in its
`service` folder, as yourself:

```bash
xattr -dr com.apple.quarantine ~/Downloads/p2pshare-<version>-osx-arm64
cd ~/Downloads/p2pshare-<version>-osx-arm64/service
./install-service.sh
```

This copies the service to `~/Library/Application Support/P2PShare/service` (so it keeps working when you
tidy your Downloads folder), writes a launchd job to `~/Library/LaunchAgents`
(`io.github.majorsilence.p2pshare.service.plist`, made from [`deploy/`](deploy/io.github.majorsilence.p2pshare.service.plist))
and loads it. It starts when you log in, is started again after a crash, and runs as you, so it uses the
same `~/.p2pshare` as the window, and a window started by you finds it by itself. It listens on
`http://127.0.0.1:6980`.

For a Mac with nobody logged in (a server, a Mac mini), install it as a LaunchDaemon, which starts at boot:

```bash
sudo ./install-service.sh --system
```

It still runs as the account that ran `sudo` (not as root, and no account is created). With FileVault on,
the disk stays locked after a restart until someone unlocks it, and nothing starts before that.

```bash
launchctl print gui/$(id -u)/io.github.majorsilence.p2pshare.service     # is it loaded (system: system/<label>)
tail -f ~/Library/Logs/P2PShare/service.log
cat ~/.p2pshare/service-token                                            # the token
```

`./install-service.sh -h` lists the options (`--data-dir`, `--no-start`, and `--print-plist`, which shows
the job file without installing anything). To change what the job does (another port, a certificate),
edit the installed `.plist` and run `launchctl bootout` and `launchctl bootstrap` on it again, or edit
the template and re-run the script.

**Upgrade:** unpack the new zip and run `./install-service.sh` again (add `--system` if you installed
the daemon); it stops the job, replaces the copy and loads it again. **Uninstall:**
`~/Library/Application Support/P2PShare/service/uninstall-service.sh` (`sudo ... --system` for the
daemon). Data and downloads stay.

## Connecting a window to the service

- **Same machine, and the service uses your data folder** (the macOS service, or one you started
  yourself): nothing to do. The status bar says "Connected to ...".
- **Same machine, a system service** (the Windows service, the Linux package): the service's data
  folder isn't yours, so the window doesn't find it. Copy the token into a file of your own and start
  the window with `--connect`:

  ```bash
  P2PShare.Desktop --connect http://127.0.0.1:6980 --token-file token.txt
  ```

  Without that, the window starts a second engine beside the service.
- **Another machine:** the service must listen on an https address (or sit behind a reverse proxy that
  does). Plain http to another machine is refused by both the service and the window. See "Reaching it
  from another machine".

## The web interface

The service also serves the window as a web page. Make a login first (a browser can't sign in without
one), then open `http://127.0.0.1:6980`:

| | Make a login |
| --- | --- |
| Linux package | `sudo p2pshare-service --add-user alice` |
| Windows service | in an administrator PowerShell: `$env:P2PSHARE_HOME = 'C:\ProgramData\P2PShare'; & 'C:\Program Files\P2PShare\service\P2PShare.Service.exe' --add-user alice` |
| macOS service | `~/Library/Application\ Support/P2PShare/service/P2PShare.Service --add-user alice` |

It asks for the password twice (at least 10 characters). The command works while the service runs.
`--set-password NAME` and `--remove-user NAME` end that user's browser sessions; a signed-in user can
also change their own password from the page, with **File > Change password**, which signs their other
browsers out. `--no-web` turns the web side off.

## Reaching it from another machine

The service listens on `127.0.0.1:6980` only. To use it from a phone, another computer or a browser
elsewhere, give it https, by either of these (details and proxy snippets in README,
[From a browser](README.md#from-a-browser)):

1. **A reverse proxy on the same machine** (Caddy, nginx) that ends https and forwards to
   `http://127.0.0.1:6980`. The service stays on loopback. The proxy must pass the `Host` header on with
   its port (nginx: `$http_host`, not `$host`).
2. **The service's own https**: `--urls https://0.0.0.0:7443` with a certificate in
   `Kestrel__Certificates__Default__Path` (and `__Password`). Set these in the systemd unit's
   `Environment=` lines, the Windows service's `Environment` registry value, or the launchd job's
   `EnvironmentVariables`.

A tunnel (`ssh -L 6980:127.0.0.1:6980 server`) needs neither.

## Ports and firewalls

Nothing needs opening for the engine to run, search and download. Outbound traffic only is enough to
crawl the DHT, look up metadata and download. What opening ports adds is *inbound* traffic, which helps
the numbers more than it matters for use:

| Port (default) | Used for | If it is blocked |
| --- | --- | --- |
| UDP 6969 (`CrawlerPort`) | the DHT crawler | the search index still fills (sampling works behind NAT); "Seen" popularity counts stay near zero, because they come from queries other nodes send this port |
| 51413 (`ListenPort`) | peers connecting in to your downloads and shares | peers can't connect in to you; downloads still work over the connections you open |
| UDP 51414 (`DhtPort`) | the DHT used to find peers for downloads | fewer peers found |
| TCP 6980 | the service's own API and web page, on 127.0.0.1 | not reachable from outside by design |

At start the engine asks the router to forward the crawler's UDP port (UPnP and NAT-PMP) and removes the
mapping when it stops. Behind a double NAT or CGNAT that can't work; the Network tab's log says so. The
port settings are on the Settings tab and apply at the next start.

## What has been checked

Honest status, so you know what to watch for:

- **Packages** (every platform above) are built, installed and started on fresh GitHub runners by the
  release workflow: Ubuntu x64 and arm64 and Fedora (including the service under systemd: enabled,
  answering, restarted by an upgrade, stopped by removal), Windows Server (the installer with the service
  option, then uninstalled) and Windows 11 on arm64, and macOS on arm64 (the disk image is checked and
  its window opens). The service's web page is checked inside the Linux packages.
- **The Linux service used from a browser** was run end to end in a Debian 13 container with systemd
  (December 2026), with outbound traffic blocked: the `.deb`, a login, Caddy with its own internal
  certificate in front, sign-in at phone and desktop sizes (Edge, over https), a share and a download
  from a second instance, then a restart and an upgrade to a newer package. The browsers stayed signed
  in and neither the share nor the download was read again. A changed password signed the other
  browsers out, also after a further restart.
- **Not yet done on someone's own machine:** the systemd unit and the Windows service on a normal
  installation, the macOS window beyond that start-up check, and any https setup with a certificate a
  browser trusts (the reverse-proxy setup was tried with a self-signed one).
- **The macOS service is the least tested.** The scripts and the job file were written and tried with
  stand-ins for `launchctl`; on a Mac, only the validity of the job file is checked automatically, and
  nothing has loaded it into launchd. The LaunchDaemon (`--system`) path is untested beyond its job
  file. Report what happens on a real Mac, with `~/Library/Logs/P2PShare/service.log`.
- **Signing:** the Windows installer is not code-signed; the macOS app is ad hoc signed and not
  notarized; Linux packages are not signed.
- **Intel Macs** have no build.
