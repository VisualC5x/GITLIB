# GITLIB

Push ZIPs/folders to GitHub, browse any repo's Releases and Artifacts, manage repositories.
Android (`GITLIB.apk`) and Windows 64-bit (`GITLIB-Setup.exe`, a modern installer).

## Build
Upload this whole project to a GitHub repo (keep `.github/workflows/build.yml`).
Every push to `main` builds the APK and the Windows installer and publishes one release named after `version.json`.

**To ship a new version:** edit `version.json` (version, added, fixed) and push.
The release notes list the exact version, what was added and what was fixed.
Both apps check the latest release and offer the update by themselves.

## Layout
- `app/` Android app (Kotlin WebView host) and the shared web UI in `app/src/main/assets`
- `windows/GITLIB/` Windows host (WinForms + WebView2) that runs the same UI
- `windows/Installer/` the installer (embeds the app, installs per user, update and uninstall modes)

Windows needs the Microsoft WebView2 Runtime (already part of Windows 11). The installer adds it when missing.
The installer is unsigned, so Windows SmartScreen may ask you to click "More info, Run anyway".
