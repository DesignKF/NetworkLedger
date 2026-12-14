## What's new in 3.5.0

- **Traffic rules crash fix & diagnostics**: Fixed the crash when opening **Traffic rules** with saved rules (`ProgressBar.Value` defaulting to two-way binding against read-only `QuotaPercent`), fixed the `INetworkConnectionCost.GetCost` COM `[PreserveSig]` signature, hardened rule loading/quota refresh guards, and added `%LOCALAPPDATA%\NetworkLedger\crash.log` with graceful UI error recovery.
- **Native Windows interactive toasts**: Replaced legacy tray balloon tips with native Windows 10/11 WinRT interactive toast notifications (`DesignKF.NetworkLedger` AUMID registered on the Start Menu shortcut and user profile) featuring quick action buttons (**Inspect**, **Mute app**, **Block app**, **View devices**, **View history**, **Open updates**), with automatic fallback to tray balloons when unavailable.
- **Per-adapter hourly history**: Added lazy per-adapter hourly sidecar storage (`.adapter-hours.json`) with automatic pruning and backup support, keeping the **Adapter filter** active across **Daily**, **Monthly**, and **Hourly** history views.
- **Overhauled LAN Device discovery & plain-English inventory**:
  - Automatically identifies device names, brands, models, and categories on-demand when viewing **Devices** using active **UPnP/SSDP XML** descriptors, **mDNS / DNS-SD** service & model browsing (with Apple model mapping such as `iPhone 14 Pro`, `MacBook Pro`, `Apple TV`), **reverse DNS**, **NetBIOS**, **ARP reachability verification**, and lightweight LAN service hints — with zero idle background CPU when closed.
  - Replaced cryptic labels (`Local MAC`, `Observed`, `Unknown / Set type`) with a clean, user-friendly table featuring **Type** icons and plain categories (`Desktop`, `Laptop`, `Mobile`, `Tablet`, `TV`, `Printer`, `Camera`, `Smart Home`, `Speaker`, `Router`, `Server`), **Device / Model** names, **Type filter counts**, and colored **Online** / **Limited** / **Offline** / **Blocked** status pills.

## Windows x64

Update directly from **Settings → Updates → Check now** or quit the running version from **Settings → Quit Network Ledger** before switching manually. Run the MSI to install or extract the entire portable ZIP. Both editions include the self-contained `.NET 10` runtime and preserve your existing history and settings.

This release is unsigned. Verify your download against the attached SHA-256 checksum file.
