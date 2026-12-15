## Network Ledger 3.7.1

This patch fixes a Windows Setup failure when the WinDivert driver is already loaded. Setup now compares file contents and skips identical files, including drivers and runtime libraries. It checks changed files for locks before replacing them and rolls back file replacements if the copy fails.

Setup displays the full error and file path. Select **Retry** to repeat a failed installation or upgrade with the same options.

If a previous upgrade stopped midway, run the **3.7.1 Setup EXE** and choose Upgrade with your existing installation folder. If Setup reports that a changed driver is still in use, restart Windows and run Setup again. Existing usage history, rules and preferences stay in place.

The Windows x64 downloads are unsigned. Check your download against the attached SHA-256 file.
