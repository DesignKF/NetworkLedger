## What's new

- **Dashboard, units & floating tools**: Switch display units across binary bytes, decimal bytes, and bit/s; toggle logarithmic scaling on charts; inspect **1m / 5m / 15m / 1h / 24h** intervals with an app traffic overlay and hover rate readout; detach persistent widgets; and toggle a frameless **Mini speed bar**.
- **History, budgets & backups**: Inspect lazy-loaded hourly and per-adapter history, enforce retention pruning, configure billing-cycle reset days (1–28), 75%/90%/100% milestones, daily/weekly/metered adapter limits, and export or restore full ZIP backups.
- **Live connections, DNS & inspection**: Trace live DNS queries via ETW alongside a listening/bound ports viewer, close active IPv4 TCP sockets, inspect Authenticode signatures, SHA-256 hashes, command lines, and parent processes, and run reverse DNS / RDAP / VirusTotal lookups.
- **Traffic shaping & granular Firewall**: Create multiple independent caps per app with pause/resume toggles, Mon–Sun schedules, Day/Week/Month quotas, network-profile scopes, and Kbps/KiB/s/MiB/s units; configure directional and profile-scoped program rules, persistent IP/CIDR/port endpoint blocks, interactive connection prompts, and an on-demand Windows Firewall rules viewer.
- **LAN discovery, routers & health monitor**: Connect **Home Assistant**, **OpenWrt** (`ubus`), **UniFi**, **OPNsense**, or **MikroTik RouterOS** with DPAPI-encrypted credentials; scan subnets with ARP, listen passively for mDNS/SSDP/NetBIOS hints, monitor ping latency/jitter/loss/outages on demand, and send Ping or Wake-on-LAN actions.
- **Alerts, remote management & headless service**: Filter, search, snooze, mute, or export alerts with quiet hours and custom IOC/HTTPS feeds; manage remote instances over pinned TLS named pipes; run `--cli` reports (`--json`); or install the optional headless `--service` collector, with idle CPU, memory, and disk-write optimizations throughout.

## Windows x64

Update directly from **Settings → Updates → Check now** or quit the running version from **Settings → Quit Network Ledger** before switching manually. Run the MSI to install or extract the entire portable ZIP. Both editions include the .NET 10 runtime and preserve your existing history and settings.

This release is unsigned. Verify your download against the attached SHA-256 checksum file.
