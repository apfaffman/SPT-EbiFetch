# EbiFetch

EbiFetch is a mod manager and client sync suite for **SPT 4.1.6 / Fika**. Admins install, update, and organize mods from the built-in `:6969` SPT web interface, and players automatically stay in sync with zero manual file juggling.

## Features

### Server (`SPT_Runtime/user/mods/EbiFetch`)
- **Web Mod Manager (`/ebifetch`):** Manage mods directly inside SPT's `:6969` Server Information Center (SIC) using your existing admin login.
- **Forge, Archive & Existing-Disk Installs:** Install mods and addons straight from `sp-mod.com` by URL or ID, upload `.zip` / `.7z` archives (with fast bundled native 7-Zip `7zzs` / `7za.exe`), or use **Scan Disk** to adopt mods already installed on your server without re-downloading.
- **One-Click & Batch Updates:** Check Forge for updates, upgrade individual mods or click **Update All** for safe non-blocked updates (with automatic orphan cleanup), and delete mods cleanly with a **Server Restart Required** banner when server files change.
- **Fast Organization & Inline Editing:** Filter and sort large mod lists by **Type** (`Server`, `Client`, `Hybrid`), quick filter chips (`Enforced`, `Optional`, `Headless`, `Updates`), set **Config Policy** (`seed_if_missing` or `overwrite`), or click the **Edit** pencil to tweak metadata, Forge links, and tracked disk paths (with server-disk autocomplete).
- **Client Compliance Dashboard (`Clients`):** Track whether players and Fika headless clients are **Compliant**, **Out of Date**, **Restart Pending**, or **Never Checked In** against the live server manifest, including client version, enabled optional mods, and last sync activity.
- **Activity Log & Opt-In Client Logs:** Review recent server changes in **Activity Log** (with configurable local display timezone) and optionally enable **Client Log Uploads** (off by default, with a one-click randomized Upload Token, 2 MiB compressed cap, and rate limiting).
- **Backup, Restore & Disk Reconciliation:** Export your mod list, file hashes, and server options to JSON; importing onto an existing server automatically adopts matching mods from disk and preserves existing server configs.

### Client (`BepInEx/plugins/EbiFetch.dll`)
- **Automatic Startup Sync & Self-Updates:** Downloads required mods and your selected optional mods on launch, verifies file integrity, reports sync compliance to the server, keeps `EbiFetch.dll` and any existing `ebifetch-ui` binary up to date, and prompts for a restart only when `.dll` / patcher files change.
- **Safe Cleanup:** Removes mods you opt out of without touching your own unmanaged mods (optional **Strict Client Pruning** can be toggled on the server).
- **In-Game `F12` Menu:** Toggle optional mods, enable automatic log uploads, or click **Upload Logs Now** directly from BepInEx's `F12` menu.
- **Fika Headless Aware:** Automatically detects `Fika.Headless.dll`, syncs only headless-flagged mods, and exits after DLL updates so the headless client can restart with the new plugins.
- **Single-File Pre-Flight Helper (`ebifetch-ui`):** Standalone portable app (Windows & Linux, zero prerequisites) you drop in your SPT folder to browse optional mods with live download size summaries, pre-stage large packs, self-update, and bootstrap `BepInEx/plugins/EbiFetch.dll` directly from the server—sharing the exact same settings as `F12`.

---

## Installation

### Server
1. Extract `EbiFetch-v*.zip` into your SPT server root so server files land in `SPT_Runtime/user/mods/EbiFetch/` (includes bundled `client/EbiFetch.dll`, `client/ebifetch-ui{,.exe}`, and 7-Zip tools).
2. Start the SPT server.

### Players (Two Ways)
- **Easiest (1 file):** Drop `ebifetch-ui.exe` (Windows) or `ebifetch-ui` (Linux) into your SPT root folder (next to `EscapeFromTarkov.exe` and `BepInEx/`) and run it. Enter the server URL and click **Save & Sync Now** — it automatically pulls `BepInEx/plugins/EbiFetch.dll` and all server mods.
  - *Windows note:* `ebifetch-ui.exe` is unsigned, so Windows SmartScreen may ask you to click **More info → Run anyway** on first launch. Close EFT before running it.
- **Manual plugin install:** Copy `BepInEx/plugins/EbiFetch.dll` from the release zip into your SPT `BepInEx/plugins/` folder and launch SPT.

### Headless Clients (Fika Headless)
1. Copy `BepInEx/plugins/EbiFetch.dll` from the release zip into your headless client's `BepInEx/plugins/` folder.
2. In the server SIC UI (**Installed Mods**), check **Headless** on every enforced mod the headless client should receive.
3. Start or restart the headless client. EbiFetch auto-detects `Fika.Headless.dll`, reads the server URL from SPT/Fika automatically, syncs only headless-flagged mods, and exits after a detected DLL update so your restart loop, headless manager, or container can relaunch it with the updated plugins.
   - *Optional:* If your headless setup does not populate `RequestHandler.Host`, create `BepInEx/config/ebifetch-prefs.json` with `{"serverUrl": "https://<server-ip>:6969"}`.

---

## Using the SIC Server UI

> **Security recommendation:** Unlike some SIC mod tiles, EbiFetch enforces SIC Administrator login (`https://<server-ip>:6969/credentials`). Before opening your server to others, **strongly consider creating a non-default Administrator account** (and removing or changing any default credentials) on SIC's **User Credentials** page.

1. Open `https://<server-ip>:6969`, click the **EbiFetch** tile, and sign in with an **Administrator** account from SIC's **User Credentials** page (`https://<server-ip>:6969/credentials`).
2. **Install or Adopt Mods:** Go to **Install Mod** to install from `sp-mod.com`, upload a `.zip` / `.7z` archive, or click **Scan Disk** to adopt existing unmanaged mods already on your server.
3. **Manage Mods:** On **Installed Mods**, use the **Type** column and quick filter chips to navigate large lists, set each mod's **Sync Type** (`enforced` / `optional`), **Headless** checkbox, and **Config Policy**, click **Files** to inspect paths or the **Edit** pencil to tweak attributes/paths, and click **Check Forge Updates** (plus **Update All** when multiple safe updates are available).
4. **Monitor Clients:** Open **Clients** to see which players and headless clients are **Compliant**, **Out of Date**, **Restart Pending**, or **Never Checked In**, along with their EbiFetch version and enabled optional mods.
5. **Logs & Activity:** Check **Activity Log** for recent server changes and **Client Logs** to inspect or download player logs by profile (once enabled in **Options**).
6. **Options & Backups:** Open **Options** to configure **Strict Client Pruning**, **Sync Server Mods to Clients**, **Auto-Sync EbiFetch Client Plugin**, **Client Log Uploads** (off by default, with one-click randomized **Use Token**), **Display Timezone**, and **Backup & Restore**.

---

## Using the Pre-Flight Helper & `F12`

- **Pre-Flight (`ebifetch-ui`):** Launch the helper—your server URL and profile auto-fill from `LauncherSettings.json` when present. Check the **Optional Mods** you want, then click **Save & Sync Now** to download everything before booting the game (or click **Upload Logs** to send logs to your server admin).
  - Optional CLI flags: `-root /path/to/SPT`, `-port 8765`, `-no-browser`, `-headless`, `-strict-tls`.
- **In-Game (`F12`):** Press `F12` → **EbiFetch** to toggle optional mods or upload logs. Restart SPT after changing optional mods so BepInEx loads or unloads them cleanly.

---

<details>
<summary><strong>Developer &amp; Build Details</strong></summary>

### Prerequisites
- **SPT 4.1.6** (server + client)
- **.NET 10 SDK** (for `Server`, `Client`, and `Tests`)
- **Go 1.24+** (for `ebifetch-ui`)

### Repository Layout
```text
SPT-EbiFetch/
├── EbiFetch.sln              # C# solution (Server, Client, Server Tests, Client Tests)
├── Server/                   # EbiFetch.Server (.NET 10, SPT 4.1.6 + :6969 SIC Blazor UI + tools/)
├── Client/                   # EbiFetch.Client (netstandard2.1 BepInEx plugin)
├── Tests/                    # Server & Client (Tests/Client/) xUnit suites
├── ebifetch-ui/              # Standalone Go pre-flight web helper (stdlib only)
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
go build -trimpath -ldflags="-s -w" -buildvcs=false -o bin/ebifetch-ui .
GOOS=windows GOARCH=amd64 go build -trimpath -ldflags="-s -w" -buildvcs=false -o bin/ebifetch-ui.exe .
cd ..

# Build Release and generate EbiFetch-v*.zip at the repo root
# The Release target packages ebifetch-ui/bin/ebifetch-ui and ebifetch-ui/bin/ebifetch-ui.exe
dotnet build EbiFetch.sln -c Release -m:1 -p:SptDir=/path/to/SPT
```

</details>

## Credits & Inspiration

EbiFetch is a ground-up build inspired by the SPT mod-sync projects that came before it:
- **Corter's ModSync** — for pioneering the first practical SPT mod sync solution.
- **Bewa's ModGod** — for showing how usable a full-featured web management UI can be.
- **NarcoNet** — for carrying Corter's ModSync torch forward and introducing a practical pre-flight sync tool.

EbiFetch tries to blend the best ideas from each, and it wouldn't exist without them.

## AI Disclosure

I am not a software engineer—the code and documentation in this repository were written primarily with AI (LLM) tools. My role was defining the features and requirements, steering the design, and testing builds hands-on against live SPT and Fika servers, clients, and headless setups.

## License

[MIT](LICENSE)
