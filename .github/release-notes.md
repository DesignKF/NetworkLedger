## Network Ledger 3.8.6

### Accurate Device Identification, Details & Table Layout
- **Improved background identification pipeline**: Enriches devices asynchronously with per-device `(Network, MAC, IP)` caching and bounded timeouts using Windows and local-network evidence (UPnP device XML, mDNS/DNS-SD friendly names & TXT models, NetBIOS names, Windows DNS cache/lookup, Windows printer ports, and router links/imports) without credential probing, traffic interception, router bypasses, or external identifier uploads.
- **Strict Name, Type & Model accuracy**:
  - **Device Name** uses saved friendly name → detected friendly name → hostname → `Unnamed device`, and never uses a model or IP address as a name.
  - **Type** shows the best supported category or `Unknown` when evidence is insufficient (vendor/MAC prefix alone is no longer guessed as a category).
  - **Model** shows an exact model only when supported by device/service evidence, or `Unknown` when only a vendor or MAC prefix is known.
  - **Offline & IP-reuse safety**: Reliable MAC-bound identity is preserved when a device goes offline, while IP ownership changes invalidate IP-keyed caches so a different device reusing the same IP never inherits another device’s identity.
- **New Identification section in Device Details**: Displays Name, Type, and Model with plain-language sources (`Set by you`, `Reported by the device`, `Inferred from a local service`, or `Unknown`) and brief reasons, honestly flagging older saved records that lack source metadata.
- **Independent Type & Model overrides**: Edit Type and Model independently (including from `Unknown`), stored by device identity (MAC), labeled `Set by you`, preserved across rescans, restarts, and upgrades while background detection continues underneath. Each overridden field has its own **Reset to detected value** button without modifying Name, Trust, or History.
- **Cleaner Devices table & layout migration**: Removed the obsolete `Device / Model` column and set default column order to **Device Name, Type, Model, Status, IP Address, Last Seen, MAC Address, Last Seen Network, Trust** with visual priority on the first three columns, Model shown once, Status unchanged, and `Last Seen Network` retained offline. Saved layouts in `view.json` migrate automatically on upgrade without losing unrelated preferences.

### Windows x64
Use Settings → Updates to check for the new version. The Setup EXE, MSI and portable ZIP are unsigned. The attached checksum file lists the SHA-256 hashes.
