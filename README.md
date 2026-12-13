# Network Ledger

Network Ledger shows which Windows apps are using your connection, how much data they transfer and when traffic changes. Switch between Internet and local activity, inspect a connection or set a bandwidth limit for an app.

[Download the latest release](https://github.com/DesignKF/NetworkLedger/releases/latest) · [All versions](https://github.com/DesignKF/NetworkLedger/releases) · [User guide](START%20HERE.txt)

![Network Ledger dashboard with sample data](screenshots/dashboard.png)

## Run on Windows x64

Both editions include the .NET 10 desktop runtime. Choose the **MSI** for a Start menu shortcut and Windows Installer support. Choose the **portable ZIP** to run without installing. Extract the complete ZIP before launching `NetworkLedger.exe`.

Windows requests administrator access for network events and firewall rules. Version 3.3.0 is unsigned. Compare the SHA-256 of your download with the checksum on the release page. Closing the main window keeps the app in the tray. Use **Settings → Quit Network Ledger** before switching versions.

## Features

- Resize panels or detach them into independent windows. Choose light, dark or system mode and customize the accent, chart colors and surface tint.
- Open the bell or press Ctrl+8 to review up to 200 notifications from the current session. Choose **Notification settings** to adjust alerts.
- Review app totals, network usage history and recent TCP and UDP traffic. Save searches and export filtered data as CSV.
- Set speed limits, weighted shares, time schedules, quotas and directional blocks. Short connections and shared ports can escape shaping.
- Receive a first-use notice once per executable path and Windows network profile. Review possible RDP, gateway changes and traffic spikes. Threat lists and offline country data are optional downloads.
- Find and name devices across saved networks. Filter the timeline, review recording gaps and export activity. Windows sees only some devices. Per-device internet controls require a compatible provider.
- Right-click a connection to open its file location, search by filename or upload the executable to VirusTotal. Uploads require an API key and may share files with others.
- Review Windows firewall decisions. Optional remote sessions use Windows account permissions and pinned TLS.

![Theme editor with a custom purple accent and automatic checks turned off](screenshots/theme.png)

![Rounded application selection with a custom accent](screenshots/selection.png)

![Notification center with sample events](screenshots/notifications.png)

## Updates and storage

Starting with 3.1, **Settings → Updates** checks GitHub weekly by default. Change the interval or disable automatic checks. Downloads require confirmation. **Revert to previous version** selects the previous stable package for your edition. If the app cannot start, choose an older version from [Releases](https://github.com/DesignKF/NetworkLedger/releases).

Both editions use `%LOCALAPPDATA%\NetworkLedger` for settings and history. Endpoint history and remote access are off by default. Back up this folder before a downgrade. Older versions can have different settings. Remove persistent firewall blocks and disable sign-in startup before uninstalling.

## Build and test

See the [build instructions](Source/BUILD%20AND%20TEST.txt) and [third-party notices](THIRD-PARTY.txt). The bundled WinDivert components have separate [distribution notices](Source/app/WinDivert/NOTICE.txt) and [license terms](Source/app/WinDivert/LICENSE).
