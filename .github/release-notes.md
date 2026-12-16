## Network Ledger 3.8.3

### Updates
- Rebuilt the in-app release downloader with 8 concurrent HTTP Range workers, work-stealing chunks, pre-allocated random-access disk writes, and a single-stream fallback so in-app updates saturate available bandwidth while keeping full SHA-256 verification.

### Scheduling
- Added a unified schedule engine (`RuleSchedule`) supporting multiple daily windows (including overnight spans), day-of-week masks, **Outside scheduled hours** inversion, optional expiry dates, and quick presets (Work hours, Outside work hours, Night, Weekends, and 1h/4h/24h durations).
- App access rules (All / LAN / Internet / Local and per-network targets) can now be scheduled directly from the rule inspector.
- Traffic speed & transfer rules now support presets, extra time windows, outside-hours inversion, and optional expiry timestamps.
- Devices now include a visual schedule picker for router schedules plus local automatic pause / allow-only schedules for managed devices.

### Sidebar & Dashboard
- Added an inline **Speed and transfer limits** editor directly in the application inspector sidebar (`+ Add limit`, unit switcher, block toggles, quota, schedule preset, Edit, and Remove) so you no longer need to leave the current page to add limits.
- Improved Dashboard **Edit** mode with Windows-Snap-style translucent drop-zone previews, subtle edge and corner resize grips, and 1:1 magnetic row-height snapping.
- Scoped the shared `Flat` button style at the application level so all panes and themes resolve it cleanly.

### Windows x64
Use Settings → Updates to check for the new version. The Setup EXE, MSI and portable ZIP are unsigned. The attached checksum file lists the SHA-256 hashes.
