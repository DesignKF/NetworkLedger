## Network Ledger 3.8.5

### Activity View
- Added a unified **Activity** view (`Ctrl+2`) styled natively in Network Ledger’s modern light and dark themes: expand any application to inspect its observed processes (including multiple running and ended PIDs) and live connections with direction (`Out ↑` / `In ↓`), protocol (`TCP` / `UDP`), endpoint, observed DNS hostname when available, estimated country for public IPs (with honest `Local` and `Unknown` labels), and live upload/download rates.
- Added a compact, clickable **Rules** status column with a themed inline quick editor (`Enter` to save, `Esc` to cancel) so you can edit or reverse supported limits and blocks right on the row without leaving the Activity list or cluttering quick edit with advanced options.
- Added a resizable right-hand inspector with a live 60-second traffic chart for the selected app, process, or connection, clearly separating **Connection Properties** from **Rules** grouped by **Block (In/Out)**, **Limit (In/Out)**, **Priority**, and **Quota**.
- Made rule scopes unambiguous (**Application**, **Process (unsupported for per-PID)**, or **This connection**), displayed directly configured rules separately from effective inherited rules (e.g., `No rule on this connection · Inherits ↓ 200 KiB/s from msedge.exe` with **Go to rule**), and explained rule conflicts and active, paused, scheduled, quota-waiting, or unsupported states using the shared Traffic Rules source of truth.
- Kept expansion, selection, keyboard focus (`Up`/`Down`/`Left`/`Right`/`Space`/`Enter`/`Esc`), and scroll position steady across live refreshes.

### Windows x64
Use Settings → Updates to check for the new version. The Setup EXE, MSI and portable ZIP are unsigned. The attached checksum file lists the SHA-256 hashes.
