## What's new in 3.6.1

- **Collapsible Sidebar Polish & Smooth Animation**:
  - Replaced the hamburger icon (`☰`) with a dedicated sidebar collapse/expand panel icon (`SidebarToggle`) and removed the redundant header logo for a cleaner navigation rail.
  - Added smooth 220 ms width, chevron rotation, and label fade animations when collapsing or expanding the sidebar (`Ctrl+B` or toggle button).
- **Wi-Fi Switch Notifications**:
  - Added real-time Wi-Fi network switch detection using non-location-gated Windows connectivity profiles (`NetworkInformation.GetConnectionProfiles()`), raising Windows toast notifications and **Notifications** inbox alerts when your PC switches Wi-Fi networks (configurable under **Notification settings → Wi-Fi network changes**, with a dedicated **Wi-Fi** filter in the alert inbox).
- **Last Seen Wi-Fi in Devices**:
  - The **Devices** table **Last seen** column now displays the Wi-Fi (or network) name where each device was last confirmed, alongside the Device Details pane and CSV export (`Last seen network`).

## Windows x64

Update directly from **Settings → Updates → Check now** (upgrading cleanly from `3.6.0`), run `NetworkLedger-3.6.1-Setup-win-x64.exe` (recommended), use the `.msi`, or extract the portable `.zip`. All packages include the self-contained `.NET 10` runtime and preserve your existing history and settings.

This release is unsigned. Verify your download against the attached SHA-256 checksum file.
