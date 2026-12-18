# Network Ledger

Network Ledger shows which Windows apps are using your connection, how much data they transfer and when traffic changes. Switch between Internet and local activity, inspect a connection or set a bandwidth limit for an app.

[Download the latest release](https://github.com/DesignKF/NetworkLedger/releases/latest) · [All versions](https://github.com/DesignKF/NetworkLedger/releases) · [User guide](START%20HERE.txt)

![Network Ledger dashboard with sample data](screenshots/dashboard.png)

## Run on Windows x64

The Setup EXE, MSI and portable ZIP include the .NET 10 desktop runtime. Choose the **MSI** for a Start menu shortcut and Windows Installer support. Choose the **portable ZIP** to run without installing. Extract the complete ZIP before launching `NetworkLedger.exe`.

Windows requests administrator access for network events and firewall rules. Compare the SHA-256 of your download with the checksum on the release page. Closing the main window keeps the app in the tray. Use **Settings → Quit Network Ledger** before switching versions.

## Features

- **Application access** — Select an app or use its Rules menu to block, allow or reset All, LAN, Internet or Local (loopback) traffic. A named Windows connection overrides the network category, then the global setting. Specific scopes override All at the same level. Access rules run while the administrator app is open. Separate Windows Firewall blocks and speed limits still apply.
- **Traffic rules** — Review modified applications, including inactive and paused rules. Select an app to manage network exceptions, permanent blocks and transfer limits.
- **Layout** — Select the sidebar pencil to rearrange pages or right-click a page to move it. Dashboard stays first. Drag column headers to reorder them. Right-click a header to show, hide or reset columns.

- **Flexible dashboard & floating tools**: Choose **Edit layout** to move and resize each widget independently. Use the arrows on a focused handle to preview changes, then press Enter. Choose **Save layout** to keep changes or **Cancel** to discard them. Drag floating widgets over the dashboard to dock them. Use **•••** for layout presets and floating tools, toggle a floating **Mini speed bar**, switch display units (binary bytes, decimal bytes, bit/s), use **Log scale**, view **1m / 5m / 15m / 1h / 24h** intervals with an **app overlay**, and customize Fluent themes/backdrops.
- **History & flexible data budgets**: Inspect daily, monthly, or lazy-loaded hourly usage filtered by network adapter; configure billing-cycle reset days (1–28), 75%/90%/100% milestones, daily/weekly/metered adapter limits, automatic retention pruning, and ZIP backup export/import.
- **Real-time connections & deep inspection**: Trace live DNS queries via ETW (`Microsoft-Windows-DNS-Client`), sort rich connection columns, view active listening ports and close TCP sockets, inspect Authenticode signatures, SHA-256 hashes, command lines, parent processes, VirusTotal hash/IP lookups, and rDNS/RDAP endpoint registration.
- **Multi-rule traffic shaping**: Create multiple independent rules per app with pause/resume toggles, Mon–Sun schedules, Day/Week/Month quotas with progress bars & resets, network-profile scopes, and Kbps / KiB/s / MiB/s rate units.
- **Granular Firewall**: Add program rules scoped by direction and Windows Firewall profile (`Domain`/`Private`/`Public`), persistent IP/CIDR/port endpoint blocks, interactive signature-aware prompts for new connections (including optional Public-network lockdown), and an on-demand Windows Firewall audit viewer.
- **Router & LAN device discovery**: Connect **Home Assistant**, **OpenWrt** (`ubus`), **UniFi**, **OPNsense**, or **MikroTik RouterOS** with DPAPI-encrypted credentials; scan the active subnet via ARP, listen passively for mDNS/SSDP/NetBIOS hints, monitor gateway/internet health on demand (ping latency, jitter, loss, outages), and run Ping, Wake-on-LAN, Web UI, or Forget actions.
- **Actionable notifications & allowlists**: Filter/search the inbox, persist alerts across restarts, configure quiet hours, snooze popups, export CSV, customize watched ports & custom IOC/HTTPS threat feeds, schedule threat/GeoIP updates, and inspect or mute alerts inline.
- **Remote management, CLI & Windows Service**: Inspect remote **Apps, Connections, Alerts, and Firewall** tabs over pinned TLS named pipes with vault-saved hosts, run `--cli` reports (`--json`), or install the headless `--service` Windows collector (`NetworkLedgerCollector`).

![Theme editor with a custom purple accent and automatic checks turned off](screenshots/theme.png)

![Rounded application selection with a custom accent](screenshots/selection.png)

![Notification center with sample events](screenshots/notifications.png)

## Updates, storage, and headless modes

Starting with 3.1, **Settings → Updates** checks GitHub weekly by default. Change the interval or disable automatic checks. Downloads require confirmation. **Revert to previous version** selects the previous stable package for your edition. If the app cannot start, choose an older version from [Releases](https://github.com/DesignKF/NetworkLedger/releases).

Both editions use `%LOCALAPPDATA%\NetworkLedger` for settings, DPAPI-encrypted credentials (`vault.json`), and history. Endpoint history and remote access are off by default. Use **Settings → Local history & backup** to export or restore settings and history archives before switching versions. Remove persistent firewall blocks and disable sign-in startup or the optional Windows Service before uninstalling.

- **CLI mode**: `NetworkLedger.exe --cli summary|history|rules|devices [--period 30d] [--scope external] [--json]` (or live remote pipe queries `status|snapshot|connections|alerts|firewall --host . --pin <sha256>`).
- **Windows Service**: Place the folder in `C:\Program Files\Network Ledger` and install/start the headless `NetworkLedgerCollector` service from **Settings → Monitoring**.

## Build and test

See the [build instructions](Source/BUILD%20AND%20TEST.txt) and [third-party notices](THIRD-PARTY.txt). The bundled WinDivert components have separate [distribution notices](Source/app/WinDivert/NOTICE.txt) and [license terms](Source/app/WinDivert/LICENSE).

### Optional local AI reports (Windows x64)

In AI Access, review the disclosure, then enable access. In a desktop MCP host that supports local stdio, add a server named NetworkLedger. Choose the Claude Desktop or VS Code format and merge the generated NetworkLedger entry into the client configuration. For other local stdio clients choose Manual, copy the executable path into Command and leave Arguments empty. The helper is launched by the client. Keep the configuration out of chat. The following example uses the Claude Desktop format.

```json
{"mcpServers":{"NetworkLedger":{"command":"C:\\Program Files\\Network Ledger\\MCP\\NetworkLedger.Mcp.exe","args":[]}}}
```

Restart the client and ask “Use NetworkLedger’s usage tool. How many apps appear in yesterday’s report? Return only the count.” Refresh activity on AI Access and check for a new usage read. The log records report generation across clients and cannot confirm delivery to a particular client. Only the bundled protocol harness has been tested. No named desktop client has been verified. Browser-only and remote clients are unsupported. No API key, admin rights or network listener is needed. Use a trusted client as your normal user. All local clients under your account can read reports while enabled. They may send results to their provider. Uncheck access to revoke future calls and rotate aliases on next enable. Remove the client entry and disconnect before upgrading. Revocation cannot recall results already shared.

* Ask for `usage` to review yesterday's top 20 apps in bytes. Compare with up to seven previous local dates. Missing days are excluded, and recording may be incomplete.
* Ask for `devices` to review up to 40 recent events from up to eight stored network books. Gaps limit conclusions about outages.
* Ask for `access` to explain up to 40 conditional saved access decisions and scope inheritance. This cannot verify live firewall enforcement or current network membership.
* Ask for `limits` to compare up to 40 direct app limits and broader user or machine constraints. Quotas, endpoint matches and actual throughput are unverified.

Reports use aliases instead of names, paths and addresses. The same app alias links usage and rules until revoked. Paste it into AI Access and choose Identify app locally to see its path on your PC. Timing and totals may still identify activity. Reports accept no parameters. Up to 12 attempts per minute are admitted across clients. AI Access shows the latest ten of up to 200 timestamped outcomes in %LOCALAPPDATA%\\NetworkLedger\\mcp.activity. No query content is logged. Treat suggestions as drafts for manual review. There are no apply tools.
