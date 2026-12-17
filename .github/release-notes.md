## Network Ledger 3.8.8

### Network Tools fixes for Windows

- Connection Drop Recorder now resets failure counts when the network changes and keeps private targets and raw errors out of redacted reports. Running totals reduce work during long recordings.
- Nearby Device Diagnostics defaults to ping only. Choose a TCP service to test it. The tool checks one local IPv4 address and distinguishes direct replies from discovery and sharing settings.
- LAN Speed checks the peer before sending data and verifies the uploaded byte count. Receiver Mode requires a Windows Private network, limits concurrent work and closes active connections on Stop. Leaving the transfer tab stops transfers.
- Latency Under Load blocks metered or unknown-cost connections, uses one resolved target throughout and stops probes when a transfer fails. Empty phases no longer produce a latency grade.

### Windows x64

Use Settings → Updates to check for this release. The Setup EXE, MSI and portable ZIP are unsigned. The attached checksum file lists their SHA-256 hashes.
