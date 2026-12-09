P2PShare
========

A file-sharing client whose search comes from crawling the BitTorrent mainline DHT.
Source, documentation and the full README: https://github.com/majorsilence/p2pshare
License: MIT, Apache-2.0 or BSD-3-Clause, your choice (see LICENSE).

Both programs are self-contained: the .NET runtime is included, nothing else needs installing.

desktop/   The window. Run P2PShare.Desktop (P2PShare.Desktop.exe on Windows). It runs the
           engine itself, unless a service is already running from the same data folder.

service/   The headless engine, for a server or to keep running with no window open. Run
           P2PShare.Service; it listens on http://127.0.0.1:6980 and a window connects to it
           with: P2PShare.Desktop --connect http://127.0.0.1:6980 --token-file <file>
           P2PShare.Service --print-token prints the token.
           It also serves the window as a web page (the files in service/web), behind a login:
           P2PShare.Service --add-user NAME, then open http://127.0.0.1:6980. Other devices need
           https (see the README, "From a browser").
           Windows: install-service.ps1 (from an administrator PowerShell) registers it as a
           Windows service, uninstall-service.ps1 removes it.
           Linux: p2pshare.service is a systemd unit that expects these files in
           /opt/p2pshare/service. The .deb and .rpm packages set all of that up for you.
           macOS: install-service.sh (run it as yourself, from this folder) copies the service to
           ~/Library/Application Support/P2PShare/service and runs it as a launchd job that starts
           when you log in; sudo ./install-service.sh --system starts it at boot instead.
           uninstall-service.sh removes it. Remove the quarantine flag first (below).
           DEPLOYING.md, next to this file, covers every platform.

Settings, the search index and the token live in ~/.p2pshare (set P2PSHARE_HOME to move them).
Downloads go to ~/P2PShare Downloads unless changed in Settings.

macOS: these files are not signed by an Apple developer ID. If macOS refuses to run them, remove
the quarantine flag: xattr -dr com.apple.quarantine <this folder>
