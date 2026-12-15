## What's new in 3.6.0

- **Minimize to Tray, Logon Auto-Start & Faster Launch**:
  - Closing the window (`X`) minimizes cleanly to the system tray (single-click or double-click the tray icon to reopen anytime; toggleable in **Settings → Monitoring**).
  - Setup automatically registers elevated Windows logon tray startup (`--tray`) alongside the `NetworkLedgerCollector` Windows Service — and when the tray app is actively recording, the service cooperatively yields its duplicate ETW buffer to minimize idle RAM and CPU.
  - Switched manifest activation to `asInvoker` with per-user ACL wake signaling + ReadyToRun AOT compilation + non-blocking async startup, eliminating redundant UAC prompts when opening from shortcuts while already in the tray.
- **Persistent Speed & Latency Header + Collapsible Sidebar**:
  - Top bar across every menu now displays live total **Download speed**, **Upload speed**, and **Ping latency** (`ms` with status dot; click to jump to Ping & Latency). Latency polling pauses automatically when minimized to tray unless continuous background monitoring is enabled in Settings.
  - Collapse or expand the sidebar into a sleek icon rail via the hamburger toggle (`☰`) or `Ctrl+B` (state persists across launches).
- **Dedicated Network Tools Suite (No CMD Needed)**:
  - **DNS & Speed**: Live parallel response-time benchmark across major DNS providers (Cloudflare, Google, Quad9, OpenDNS, AdGuard, Control D, CleanBrowsing + current ISP DNS), custom IPv4 DNS switcher, and 1-click Automatic (DHCP) reset.
  - **IP & Repair**: Adapter details, Public IP lookup, and 1-click **Auto-Fix Connectivity** (Flush DNS, Clear ARP, Renew IP, Gateway/Internet/DNS check), Reset Winsock, Reset TCP/IP, and Restart Adapter.
  - **File Sharing Doctor**: Checks Network Profile (Private/Public), `FDResPub`, `fdPHost`, `SSDPSRV`, `LanmanServer`, `LanmanWorkstation`, Firewall Discovery/SMB rules, and SMB 2/3 — with individual **Fix** and **Fix All Issues** buttons plus remote `\\host` SMB reachability testing.
  - **Printers Helper**: Lists installed & network printers, status, and queued jobs, with **Restart Print Spooler**, **Clear Stuck Print Queue**, **Enable Printer Discovery**, and TCP 9100/631/515 connectivity testing.
  - Plus **Ping & Latency**, visual **Traceroute**, **WHOIS / RDAP Info**, **Port Scanner & DNS Lookup (`nslookup`)**, and **Wi-Fi Signal & Path MTU Finder**.
- **Sleek Fluent Installer**:
  - New `NetworkLedger-3.6.0-Setup-win-x64.exe` matching the app's Fluent Mica theme with custom install folder picker, **Install / Upgrade / Modify / Repair / Uninstall** modes, a single determinate progress bar with live background status info, and full Add/Remove Programs integration.

## Windows x64

Update directly from **Settings → Updates → Check now** (upgrading cleanly from `3.5.1`), run `NetworkLedger-3.6.0-Setup-win-x64.exe` (recommended), use the `.msi`, or extract the portable `.zip`. All packages include the self-contained `.NET 10` runtime and preserve your existing history and settings.

This release is unsigned. Verify your download against the attached SHA-256 checksum file.
