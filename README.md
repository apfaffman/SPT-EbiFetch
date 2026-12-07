# EbiFetch

Lightweight, deterministic mod synchronization and client log management for **SPT 4.1.6 / Fika**, built around a single atomic server manifest and zero client configuration drift.

## Architecture & Features

### 1. Server & `:6969` SIC Admin UI (`EbiFetch.Server`)
- **Single Source of Truth (`data/manifest.json`):** Stores all managed mods, Sync Types (`enforced`, `optional`), per-mod `syncToHeadless` flags, Forge versions, config policies (`seed_if_missing`, `overwrite`), server sync toggles (`strictPruning`, `syncServerModsToClients`), and SHA-256 hashes in one atomic file. Automatically rehashes tracked files modified on disk before serving `/ebifetch/api/manifest`.
- **Unified Mod Identity & Tracked Roots:** Keeps server (`SPT_Runtime/user/mods/...`) and client (`BepInEx/{plugins,config,patchers}/...`, `EscapeFromTarkov_Data/...`) files from one archive under a single canonical `modId` (Forge addons use `addon-{id}` so they never collide with mod IDs).
- **Safe Archive Normalization:** Detects `.zip`/`.7z` by magic bytes (handles misnamed archives), streams solid `.7z` archives in single-pass O(N), strips wrapper folders, canonicalizes root casing, discards clutter (`README*`, `LICENSE*`, `*.md`, `.git*`, `.DS_Store`, `__MACOSX`), and rejects symlinks, path traversal, zip bombs, and untracked roots before writing.
- **Atomic Updates & Clean Removal:** Extracts to staging, diffs against `manifest.json`, removes orphaned files, stages locked server DLLs to `data/pending-delete/`, and shows a **Server Restart Required** banner when server files change.
- **Integrated SPT `:6969` SIC Management Page (`/ebifetch`):**
  - Native MudBlazor page inheriting SPT's `Administrator` auth, with live download/extraction progress bars and periodic server log reporting.
  - **Installed Mods:** Sortable table with inline `Sync Type` (`enforced` / `optional`), `Headless` checkbox, `Config Policy`, expandable **Files** drill-down (root filter chips + path search), and **Version** column updates (batched Forge check with `4.1.x` fallback, addon checks, and inline override confirmation showing Forge's `block_reason` for blocked updates).
  - **Install Mod:** Install via Forge (`sp-mod.com`) `/mod/{id}` or `/addon/{id}` URL/ID lookup (with automatic addon discovery) or streamed `.zip`/`.7z` upload (`/ebifetch/admin/upload`).
  - **Client Logs:** Browse, preview, and download current + previous client logs (`LogOutput.log`, `LogOutput-prev.log`, `Player.log`, `Player-prev.log`) grouped by `profileId` (5 most recent batches retained).
  - **Options:** Toggle `Strict Client Pruning` and `Sync Server Mods to Clients`, plus **Backup & Restore** (`GET /ebifetch/admin/export` and resumable sequential Forge config import).
- **Client Sync & Log Upload API (`/ebifetch/api/*`):**
  - `GET /ebifetch/api/health` — server & SPT version check
  - `GET /ebifetch/api/manifest` — authoritative `manifest.json` (auto-rehashes modified files)
  - `GET /ebifetch/api/files/{*relativePath}` — manifest-allowlisted streaming (gzip, `X-File-Sha256`, `X-Uncompressed-Length`)
  - `POST /ebifetch/api/logs/{profileId}` — profile-scoped (+ optional `X-EbiFetch-Token`) gzipped multipart log upload

### 2. BepInEx Client Plugin (`EbiFetch.Client` -> `EbiFetch.dll`)
- **Zero-Drift Shared State:** Reads/writes `<SPT_ROOT>/BepInEx/config/ebifetch-prefs.json` and `.ebifetch-ledger.json` — identical schema and files used by `ebifetch-ui`.
- **Startup Sync & Headless Mode:** Auto-fills `serverUrl`/`profileId` from SPT's `RequestHandler`, accepts SPT's self-signed `:6969` TLS cert, auto-detects Fika headless (`Fika.Headless.dll` / `com.fika.headless`, syncing only `enforced` + `syncToHeadless` mods), verifies SHA-256 hashes, respects `seed_if_missing` for `.cfg` and `BepInEx/config/*`, and optionally mirrors `SPT_Runtime/user/mods/` when enabled on the server.
- **Ledger Cleanup & Strict Pruning:** Removes deselected managed files via `.ebifetch-ledger.json`. When `strictPruning` is enabled on the server, also removes untracked `.dll`/`.exe` files and unmanaged mod folders under `BepInEx/{plugins,patchers}` while protecting SPT core, `EbiFetch.dll`, `Fika.Headless*`, `BepInEx/config/`, co-located server files, and `EscapeFromTarkov_Data/` (always ledger-only).
- **Restart Prompt & `F12` Integration:** Scrollable IMGUI restart modal on `.dll`, `BepInEx/patchers/*`, or `EscapeFromTarkov_Data/*` changes. Dynamically registers `EbiFetch - Optional Mods` toggles and an **Upload Logs Now** button in `F12` ConfigurationManager.
- **Cross-Platform Log Uploader:** Snapshots `LogOutput.log` -> `LogOutput-prev.log` on quit and uploads current + `-prev` BepInEx and Unity `Player.log` files (resolving Windows `AppData\LocalLow`, `LauncherSettings.json` `LinuxSettings.PrefixPath`, and Proton prefixes).

### 3. Standalone Pre-Flight Go Helper (`ebifetch-ui`)
- Single stdlib-only binary placed in the client's SPT root for fast pre-flight staging before launching SPT.
- Auto-populates `serverUrl`, `profileId`, and Linux Wine `PrefixPath` from `SPT_Runtime/user/Launcher/LauncherSettings.json`, and auto-detects Fika headless mode (or via `-headless`).
- Local browser UI (`127.0.0.1:<port>`) for viewing enforced/optional mods, saving `ebifetch-prefs.json`, running SHA-256 sync + ledger/strict cleanup with live progress, and uploading untouched logs via **Upload Logs**.

## Repository Layout

```text
SPT-EbiFetch/
├── EbiFetch.sln              # C# solution (Server, Client, Server Tests, Client Tests)
├── Server/                   # EbiFetch.Server (.NET 10, SPT 4.1.6 + :6969 SIC Blazor UI)
├── Client/                   # EbiFetch.Client (netstandard2.1 BepInEx plugin)
├── Tests/                    # Server xUnit tests
│   └── Client/               # Client xUnit tests
├── ebifetch-ui/              # Standalone Go pre-flight web helper
└── SPEC.md                   # Authoritative functional specification
```

## Prerequisites

- **SPT 4.1.6** (server + client)
- **.NET 10 SDK** (to build `Server`, `Client`, and `Tests`)
- **Go 1.24+** (to build `ebifetch-ui`)

## Build & Test

### C# Server, Client & Tests
```sh
# Run all C# unit tests (server + client)
dotnet test EbiFetch.sln

# Build Release and generate EbiFetch.zip at the repository root
# (pass -p:SptDir=/path/to/SPT if your client install is not at /home/apfaffman/Games/SPT)
dotnet build EbiFetch.sln -c Release -p:SptDir=/path/to/SPT
```

To copy `EbiFetch.dll` directly into your local SPT `BepInEx/plugins/` folder during development:
```sh
dotnet build Client/EbiFetch.Client.csproj -p:DeployToSpt=true -p:SptDir=/path/to/SPT
```

### Standalone Go Helper (`ebifetch-ui`)
```sh
cd ebifetch-ui

# Run Go unit & TLS integration tests
go test -v -race ./...

# Build Linux binary
go build -buildvcs=false -o ebifetch-ui .

# Cross-compile Windows binary
GOOS=windows GOARCH=amd64 go build -buildvcs=false -o ebifetch-ui.exe .
```

## Installation

### Server & Client Plugin
1. Extract `EbiFetch.zip` into your SPT root directory:
   - Server mod files land in `SPT_Runtime/user/mods/EbiFetch/` (`EbiFetch.dll`, `config.json`, plus bundled archive dependencies).
   - Client plugin lands in `BepInEx/plugins/EbiFetch.dll`.
2. *(Optional)* Edit `SPT_Runtime/user/mods/EbiFetch/config.json`:
   ```json
   {
     "uploadToken": "",
     "maxLogUploadMb": 50,
     "maxRetainedLogsPerProfile": 5,
     "forgeApiBaseUrl": "https://sp-mod.com/api/v0",
     "forgeSiteUrl": "https://sp-mod.com"
   }
   ```
   - Leave `uploadToken` blank to scope log uploads purely by valid SPT `profileId` (ideal for LAN/Tailscale). Set a non-empty secret to also require `X-EbiFetch-Token` (configured under `General -> Upload Token` in client `F12`).
3. Start the SPT server.

### Pre-Flight Go Helper (`ebifetch-ui`)
1. Copy `ebifetch-ui` (Linux) or `ebifetch-ui.exe` (Windows) into your SPT root folder (alongside `EscapeFromTarkov.exe` and `BepInEx/`).
2. Run it (double-click on Windows or `./ebifetch-ui` on Linux). Optional CLI flags:
   - `-root /path/to/SPT` — override SPT root auto-detection
   - `-port 8765` — bind a specific localhost port (default `0` = automatic free port)
   - `-no-browser` — start local server without auto-opening a browser
   - `-headless` — force Fika headless sync mode (auto-detected if `Fika.Headless.dll` exists)
   - `-strict-tls` — require CA-verified TLS instead of accepting SPT's default self-signed `:6969` certificate

## Usage

### Server Admin (`:6969` SIC UI)
1. Open `https://<server-ip>:6969`, sign in as an administrator, and click **EbiFetch** (or visit `/ebifetch`).
2. **Install Mods & Addons:** Open **Install Mod** to look up a `sp-mod.com` mod or addon URL/ID (base mod lookups also list available addons), or upload a `.zip`/`.7z` archive.
3. **Manage Mods:** In **Installed Mods**, change `Sync Type` (`enforced` / `optional`), `Headless`, or `Config Policy` inline; click a mod's **Files** count to inspect tracked paths; click **Check Forge Updates** and apply updates directly from the **Version** column.
4. **Options & Backup/Restore:** Open **Options** to toggle `Strict Client Pruning` or `Sync Server Mods to Clients`, export your server config (`ebifetch-config-*.json`), or import a backup onto a fresh server.
5. **Client Logs:** Open **Client Logs**, select a `profileId`, and preview or download recent `LogOutput` / `Player` logs.

### Players (Pre-Flight + In-Game)
1. **Pre-Flight Staging:** Launch `ebifetch-ui` (`serverUrl` and `profileId` auto-populate from `LauncherSettings.json` when available), choose **Optional Mods**, and click **Save & Sync Now** (or **Upload Logs**).
2. **In-Game (`F12`):** Press `F12` -> **EbiFetch** to toggle optional mods, toggle log uploads, or click **Upload Logs Now**; restart SPT to apply added/removed mod files.

## License

MIT
