# EbiFetch

EbiFetch is a mod manager and client sync suite for **SPT 5.0+ / Fika** (BepInEx 6 IL2CPP & Unity 6). Admins install, update, and organize mods from the built-in `:6969` SPT web interface, and players automatically stay in sync with zero manual file juggling.

> **Using SPT 4.1.x?** Grab the SPT 4.1 build (`EbiFetch-v2.0.4-spt4.1.zip` from the [`spt-4.1`](https://github.com/apfaffman/SPT-EbiFetch/tree/spt-4.1) branch) — SPT 5.0 requires a fresh install and is incompatible with 4.1.x mods.

**Clip of EbiFetch in action:**

https://github.com/user-attachments/assets/c7509a5d-70f6-431d-8cc9-67755e589a03

## Features

### Server (`SPT_Runtime/user/mods/EbiFetch`)
- **Native `:6969` SIC integration** — manage everything in-browser with your existing SPT admin login
- **Manifest-based allowlisting** — one `manifest.json` (written atomically via temp-file swap) as the authoritative server registry, with no fragile exclusion lists
- **Forge, GitHub/GitLab, archive & disk installs** — pull mods/addons from `sp-mod.com` (with automatic required-dependency detection and one-click **Install Mod + Dependencies**), pull release archives from GitHub or GitLab, upload `.zip`/`.7z` (bundled native 7-Zip), keep safe in-scope documentation, review files outside tracked directories and choose to exclude them or cancel, or **Scan Disk** to adopt existing mods
- **File conflict protection & replacement** — blocks accidental file overlaps across mods and offers one-click **Replace Conflicting Mod(s) & Install** with config preservation and orphan cleanup. Identical license documents can have multiple owners. Server installs, updates and deletions journal affected files and roll back on failure. Interrupted writes recover on the next successful server startup.
- **Missing-file detection & Forge repair** — flags tracked manifest files missing on server disk (with alert banner, **Missing Files** quick filter, and per-file badges) and offers one-click **Repair** from Forge while preserving existing server configs and requiring the exact pinned version
- **Server-coordinated SPT client updates** — caches official SPT release metadata (SHA-256 + EFT build) via `/ebifetch/api/health` so clients only upgrade to match the server's SPT version
- **One-click updates, version pins & self-update** — Forge update checker, **Update All**, per-mod version pinning (pinned mods are skipped by **Update All** and locked against individual update clicks until unpinned; backup imports preserve existing pins when older exports omit the field and pause for review if a pinned release is unavailable), one-click **EbiFetch self-update** (requires a matching release descriptor, preserves `data/` and `config.json`, requires server restart), automatic orphan cleanup, and inline metadata/path editing
- **Built for big modpacks** — filter/sort by `Server` / `Client` / `Hybrid`, quick filter chips, per-mod config policies (`seed_if_missing` or `overwrite`), row-level **Unmanage**, and checkbox bulk actions (**Set Enforced/Optional**, **Unmanage**, **Delete**)
- **Live Clients compliance dashboard** — see every player and headless client's last reported compliance status against the current server policy, EbiFetch version, and check-in timestamp at a glance
- **Activity Log & opt-in Client Logs** — audit server changes and browse player logs by `Username (Profile ID)` (rate-limited, optional Upload Token)
- **Backup & Restore** — export your mod list, pins, and options to JSON, with automatic mod installation/reconciliation on import

### Client (`EbiFetch.dll` + `ebifetch-ui`)
- **Automatic startup sync** — live file-check progress and status banner, SHA-256 verification, and restart prompt when `.dll`, patcher, or `EscapeFromTarkov_Data/` files change
- **Self-updating client & helper binaries** — keeps `EbiFetch.dll` and `ebifetch-ui` up to date automatically, and auto-fetches `ebifetch-ui` / `ebifetch-ui.exe` on first client sync if neither is present
- **One-click SPT client updater** — `ebifetch-ui` checks local SPT & EFT versions, verifies the official release SHA-256 and EFT build match, and updates SPT files in-place via Pure-Go `.7z` extraction while preserving `BepInEx/config/` and `SPT_Runtime/user/`
- **~8.5 MB single-binary Go pre-flight helper (`ebifetch-ui`)** — portable Linux & Windows app with live download sizes, SPT updates, and one-click client bootstrap
- **Ownership and cleanup** — with strict pruning off, matching pre-existing files stay yours. On opt-out, unchanged files installed by EbiFetch move to rolling backups or give way to your saved original. Locally edited files and ambiguous v1 entries stay in place and may remain active. Keep both clients on the same release and preserve the ledger and `BepInEx/config/.ebifetch-originals/` together. Original backups can grow over time.
- **In-game `F12` menu** — toggle optional mods or upload logs in-game (shares settings with `ebifetch-ui`)
- **Fika Headless & Docker aware** — syncs only headless-flagged mods, holds past Docker's 30s crash-park threshold on DLL updates, and guards against restart loops

---

## Installation

### Server
1. Extract `EbiFetch-v*.zip` into your SPT server root so server files land in `SPT_Runtime/user/mods/EbiFetch/` (includes bundled `client/ebifetch-ui{,.exe}` and 7-Zip tools) and the client plugin lands in `BepInEx/plugins/EbiFetch.dll`.
2. Start the SPT server.

### Players (Two Ways)
- **Easiest (1 file):** Grab `ebifetch-ui.exe` (Windows) or `ebifetch-ui` (Linux) from the server's `SPT_Runtime/user/mods/EbiFetch/client/` folder, drop it into your SPT root (next to `EscapeFromTarkov.exe` and `BepInEx/`), and run it. Enter the server URL and click **Save & Sync Now** — it automatically pulls `BepInEx/plugins/EbiFetch.dll` and all server mods.
  - *Windows note:* `ebifetch-ui.exe` is unsigned, so Windows SmartScreen may ask you to click **More info → Run anyway** on first launch. Close EFT before running it.
- **Manual plugin install:** Copy `BepInEx/plugins/EbiFetch.dll` from the release zip into your SPT `BepInEx/plugins/` folder and launch SPT once — EbiFetch will auto-fetch `ebifetch-ui` and `ebifetch-ui.exe` into your SPT root (on Linux, run `chmod +x ebifetch-ui` once before launching it).

### Headless Clients (Fika Headless)
1. Copy `BepInEx/plugins/EbiFetch.dll` from the release zip into your headless client's `BepInEx/plugins/` folder.
2. In the server SIC UI (**Mods**), check **Headless** on every enforced mod the headless client should receive.
3. Start or restart the headless client. EbiFetch auto-detects `Fika.Headless.dll`, reads the server URL from SPT/Fika automatically, syncs only headless-flagged mods, and exits after a detected DLL update so your restart loop, headless manager, or container can relaunch it with the updated plugins.
   - *Optional:* If your headless setup does not populate `RequestHandler.Host`, create `BepInEx/config/ebifetch-prefs.json` with `{"serverUrl": "https://<server-ip>:6969"}`.

---

## Using the SIC Server UI

> **Security recommendation:** Unlike some SIC mod tiles, EbiFetch enforces SIC Administrator login (`https://<server-ip>:6969/credentials`). Before opening your server to others, **strongly consider creating a non-default Administrator account** (and removing or changing any default credentials) on SIC's **User Credentials** page.

1. Open `https://<server-ip>:6969`, click the **EbiFetch** tile, and sign in with an **Administrator** account from SIC's **User Credentials** page (`https://<server-ip>:6969/credentials`).
2. **Install or Adopt Mods:** Go to **Install Mod** to install from `sp-mod.com` (with automatic required-dependency prompts and one-click bundle install), pull `.zip` / `.7z` archives from GitHub or GitLab, upload an archive, or click **Scan Disk** to adopt existing unmanaged mods already on your server.
3. **Manage Mods:** On **Mods**, use the **Type** column and quick filter chips to navigate large lists, set each mod's **Sync Type** (`enforced` / `optional`), **Headless** checkbox, and **Config Policy**, click **Files** to inspect paths or the **Edit** pencil to tweak attributes/paths, use the yellow **Repair** wrench if tracked files for a Forge mod go missing on disk, use **Unmanage** to untrack a mod without deleting server files, select multiple rows for bulk actions (**Set Enforced/Optional**, **Unmanage**, **Delete**), and click **Check Forge Updates** (plus **Update All** when multiple safe updates are available).
4. **Monitor Clients:** Open **Clients** to see which players and headless clients are **Compliant**, **Out of Date**, **Restart Pending**, or **Never Checked In**, along with their EbiFetch version and enabled optional mods.
5. **Logs & Activity:** Check **Activity Log** for recent server changes and **Client Logs** to inspect or download player logs by profile (once enabled in **Options**).
6. **Options & Backups:** Open **Options** to configure **Strict Client Pruning**, **Sync Server Mods to Clients**, **Auto-Sync EbiFetch Client Plugin**, **Require Valid SPT Profile ID to Sync** (optional `PHPSESSID` cookie gate), **Client Log Uploads** (off by default, with one-click randomized **Use Token**), **Display Timezone**, and **Backup & Restore**.

---

## Using the Pre-Flight Helper & `F12`

- **Pre-Flight (`ebifetch-ui`):** Launch the helper—your server URL and profile auto-fill from `LauncherSettings.json` when present. If your server is running a newer compatible SPT release (same EFT build), an **Update SPT** banner lets you download, SHA-256 verify, and apply it in one click. Check the **Optional Mods** you want, then click **Save & Sync Now** to download everything before booting the game (or click **Upload Logs** to send logs to your server admin).
  - Optional CLI flags: `-root /path/to/SPT`, `-port 8765`, `-no-browser`, `-headless`, `-strict-tls`.
- **In-Game (`F12`):** Press `F12` → **EbiFetch** to toggle optional mods or upload logs. Restart SPT after changing optional mods so BepInEx loads or unloads them cleanly.

---

<details>
<summary><strong>Developer &amp; Build Details</strong></summary>

### Prerequisites
- **SPT 5.0+** (server + client; builds standalone via `nuget.config` / SP-Tushonka NuGet feed without needing a local game install)
- **.NET 10 SDK** (for `Server`, `Client`, and `Tests`)
- **Go 1.25+** (for `ebifetch-ui`)

### Repository Layout
```text
SPT-EbiFetch/
├── EbiFetch.sln              # C# solution (Server, Client, Server Tests, Client Tests)
├── nuget.config              # SP-Tushonka + NuGet.org package source mapping
├── Server/                   # EbiFetch.Server (.NET 10, SPT 5.0+ + :6969 SIC Blazor UI + tools/)
├── Client/                   # EbiFetch.Client (.NET 10, BepInEx 6 IL2CPP plugin)
├── Tests/                    # Server & Client (Tests/Client/) xUnit suites
├── ebifetch-ui/              # Standalone Pure-Go pre-flight web helper + SPT updater
└── SPEC.md                   # Functional specification
```

### Build & Test

```sh
# Run all C# tests (server + client)
dotnet test EbiFetch.sln

# Optional: copy client DLL directly to a local SPT install
dotnet build Client/EbiFetch.Client.csproj -p:DeployToSpt=true -p:SptDir=/path/to/SPT
```

```sh
# Test and build ebifetch-ui (Linux & Windows) before packaging the C# Release
cd ebifetch-ui
go test -v -race ./...
mkdir -p bin
GOOS=linux GOARCH=amd64 go build -trimpath -ldflags="-s -w" -buildvcs=false -o bin/ebifetch-ui .
GOOS=windows GOARCH=amd64 go build -trimpath -ldflags="-s -w" -buildvcs=false -o bin/ebifetch-ui.exe .
cd ..

# Build Release and generate EbiFetch-v*.zip at the repo root
# The Release target packages ebifetch-ui/bin/ebifetch-ui and ebifetch-ui/bin/ebifetch-ui.exe
dotnet build EbiFetch.sln -c Release -m:1 -p:SptDir=/path/to/SPT
```

</details>

## Credits & Acknowledgements

EbiFetch was developed with substantial assistance from Google's Gemini and builds upon ideas and implementation patterns established by other members of the SPT modding community.

I would particularly like to acknowledge:
- **Corter — ModSync**, for pioneering practical mod synchronization within SPT.
- **Bewa — ModGod**, for its web-based mod management experience and Forge integration.
- **madmanbeavis and flir063 — NarcoNet**, for their work on mod synchronization, pre-flight tooling, archive handling, and SPT server integration.

NarcoNet was made available as reference material during EbiFetch's early development. Subsequent review identified implementation similarities with both NarcoNet and ModGod.

I am grateful to these developers for making their work available to the community under open-source licenses. Their contributions are acknowledged here and in the accompanying [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt).

## AI Disclosure

I am not a software engineer—the code and documentation in this repository were written primarily with AI (LLM) tools. My role was defining the features and requirements, steering the design, and testing builds hands-on against live SPT and Fika servers, clients, and headless setups.

## License

[MIT](LICENSE) — see [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt) for upstream and bundled third-party license notices.
