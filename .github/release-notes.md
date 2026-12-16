## Network Ledger 3.8.4

### Updater
- Added real **Pause / Resume** controls during in-app update downloads, preserving partial progress on disk when the server supports HTTP Range with matching identity and validator checks (`ETag` / `Last-Modified` + `If-Range`), and safely restarting from 0% when Range or validators are unsupported or changed.
- Made paused time completely exempt from stall handling and download timeouts, and switched throughput/ETA reporting to track active transfer time only.
- Kept **SHA-256 verification** mandatory on every fresh and resumed download, preserved full **Cancel** cleanup of `.part`, `.state.json`, and empty staging folders, and disabled Pause/Cancel once Windows Installer starts.
- Aligned segmented Range chunks to clean 1–4 MiB boundaries starting at byte 0 and added automatic signed-URL refresh when CDN links expire across long downloads or pauses.
- Clearly distinguished all updater states in Settings → Updates: **Tagged, no Windows installer**, **Update check failed**, **Download ready**, **Downloading** (parallel vs single-stream), **Paused**, **Verifying**, and **Installing**.

### Windows x64
Use Settings → Updates to check for the new version. The Setup EXE, MSI and portable ZIP are unsigned. The attached checksum file lists the SHA-256 hashes.
