## What's new in 3.5.1

- **Live update download & installation progress**:
  - Replaced the infinite looping update bar with a real determinate progress bar (`0% → 100%`) showing **percentage**, **downloaded bytes / total size**, **live download speed**, **estimated time remaining**, and a **Cancel** button.
  - Fixed a 35-second `HttpClient.Timeout` bottleneck that could stall or fail large downloads on slower connections — now uses a 256 KiB streaming buffer with per-read stall detection (`45s`) so dropped connections report cleanly instead of hanging forever.
  - Shows step-by-step progress across **Step 1: Downloading**, **Step 2: Verifying SHA-256 checksum**, and **Step 3: Installing** — including live file-by-file extraction progress (`%` and file count) for Portable builds, and clean file release before launching Windows Installer's visible progress dialog (`/qb`) for MSI installs (saving installers under `%LOCALAPPDATA%\NetworkLedger\Updates` instead of inside `Program Files`).
- Includes all `3.5.0` improvements: Traffic rules crash fix, native Windows 10/11 WinRT interactive toasts, per-adapter hourly history, and overhauled LAN device discovery & plain-English inventory.

## Windows x64

Update directly from **Settings → Updates → Check now** or quit the running version from **Settings → Quit Network Ledger** before switching manually. Run the MSI to install or extract the entire portable ZIP. Both editions include the self-contained `.NET 10` runtime and preserve your existing history and settings.

This release is unsigned. Verify your download against the attached SHA-256 checksum file.
