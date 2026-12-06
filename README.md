# EbiFetch

Lightweight, deterministic mod synchronization and client log management for **SPT 4.1.6 / Fika**, built around a single atomic server manifest and zero client configuration drift.

## Architecture & Features

### 1. Server & `:6969` SIC Admin UI (`EbiFetch.Server`)
- **Single Source of Truth (`data/manifest.json`):** All managed mods, tiers (`enforced`, `optional`, `headless`), Forge versions, config policies (`seed_if_missing`, `overwrite`), file sizes, and SHA-256 hashes live in one atomically updated manifest.
- **Unified Mod Identity:** Server (`SPT_Runtime/user/mods/...`) and client (`BepInEx/{plugins,config,patchers}/...`) files from the same `.zip` or `.7z` archive stay under one canonical `modId`.
- **Safe Archive Normalization:** Normalizes Windows `\` separators to `/`, strips arbitrary top-level wrapper folders down to tracked roots, canonicalizes root casing (Linux-safe), discards non-runtime clutter (`README*`, `LICENSE*`, `*.md`, `.git*`, `.DS_Store`, `__MACOSX`), and rejects symlinks, path traversal, zip bombs, and untracked roots before writing to disk.
- **Atomic Updates & Clean Removal:** Extracts to staging, diffs against `manifest.json`, removes orphaned files from older versions, stages locked server DLLs into `data/pending-delete/` for next-boot sweep, and displays a persistent **Server Restart Required** warning banner whenever server-side files change.
- **Integrated SPT `:6969` SIC Management Page (`/ebifetch`):**
  - Native MudBlazor page registered via `IModBlazorMetadata`, inheriting SPT's `Administrator` authentication.
  - Install mods via **Forge (`sp-mod.com`)** URL/ID lookup or direct `.zip`/`.7z` upload (streamed via `/ebifetch/admin/upload` for multi-GB archives).
  - Batch-check Forge updates (with `4.1.x` minor-series fallback), apply one-click updates, change tiers (`enforced` / `optional` / `headless`) and config policies (`seed_if_missing` / `overwrite`), and delete mods cleanly.
  - Browse, preview, and download uploaded client logs (`LogOutput.log`, `Player.log`) grouped by `profileId` (retaining the 5 most recent uploads per profile).
- **Client Sync & Log Upload API (`/ebifetch/api/*`):**
  - `GET /ebifetch/api/health` — server & SPT version check
  - `GET /ebifetch/api/manifest` — authoritative `manifest.json`
  - `GET /ebifetch/api/files/{*relativePath}` — manifest-allowlisted `side == "client"` streaming (gzip, `X-File-Sha256`, `X-Uncompressed-Length`)
  - `POST /ebifetch/api/logs/{profileId}` — profile-scoped (+ optional `X-EbiFetch-Token`) gzipped multipart log upload

### 2. BepInEx Client Plugin (`EbiFetch.Client` -> `EbiFetch.dll`)
- **Zero-Drift Shared State:** Reads and writes `<SPT_ROOT>/BepInEx/config/ebifetch-prefs.json` (`serverUrl`, `profileId`, `uploadLogs`, `enabledOptionalMods`) and `.ebifetch-ledger.json` — the exact same files used by `ebifetch-ui`.
- **Startup Sync:** Auto-fills `serverUrl` and `profileId` from SPT's `RequestHandler`, accepts SPT's default self-signed `:6969` TLS certificate, syncs `enforced` + opted-in `optional` client files (ignoring `headless`), verifies SHA-256 hashes before atomic install, preserves existing local configs under `seed_if_missing`, and deletes only removed managed files tracked in `.ebifetch-ledger.json` (never touching unmanaged user mods).
- **Restart Prompt:** Displays an IMGUI restart-required modal (`Exit SPT Now` / `Dismiss`) whenever any `.dll` or `BepInEx/patchers/*` file is added, updated, or removed.
- **BepInEx `F12` ConfigurationManager Integration:** Dynamically registers a boolean toggle under `EbiFetch - Optional Mods` for each `optional` mod (with description, version, and Forge URL in the tooltip). Toggling immediately updates `ebifetch-prefs.json` and notifies the player to restart SPT.
- **Cross-Platform Log Uploader:** When enabled in `F12` or `ebifetch-ui`, asynchronously gzips and uploads `BepInEx/LogOutput.log` and Unity `Player.log` (resolving native Windows `AppData\LocalLow\...` as well as Linux/Proton Wine prefixes relative to the SPT install path).

### 3. Standalone Pre-Flight Go Helper (`ebifetch-ui`)
- Single self-contained binary (stdlib only, zero runtime dependencies) placed in the client's SPT root directory.
- Opens a local browser UI (`127.0.0.1:<port>`) showing read-only **Enforced Mods** and searchable/filterable **Optional Mods** (descriptions, Forge links, client file sizes, status pills, checkboxes).
- Saves selections directly to `BepInEx/config/ebifetch-prefs.json` and executes the exact same SHA-256 sync + `.ebifetch-ledger.json` cleanup with live streaming progress — ideal for pre-staging large mods before launching SPT.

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
   - `-strict-tls` — require CA-verified TLS instead of accepting SPT's default self-signed `:6969` certificate

## Usage

### Server Admin (`:6969` SIC UI)
1. Open `https://<server-ip>:6969`, sign in as an administrator, and click the **EbiFetch** card (or navigate to `/ebifetch`).
2. **Install Mods:** Open **Install Mod** to look up a `sp-mod.com` URL/ID and install directly, or upload a `.zip`/`.7z` archive.
3. **Manage Mods:** In **Installed Mods**, switch `tier` (`enforced`, `optional`, `headless`) or `configPolicy` (`seed_if_missing`, `overwrite`) inline, click **Check Forge Updates**, and apply one-click **Update** or **Delete**.
4. **Server Restarts:** If the **Server Restart Required** warning banner appears, restart the SPT server so server-side changes under `SPT_Runtime/user/mods` take effect.
5. **Client Logs:** Open **Client Logs**, select a `profileId`, and preview or download any of the 5 most recent `LogOutput.log` / `Player.log` uploads.

### Players (Pre-Flight + In-Game)
1. **Pre-Flight Staging:** Launch `ebifetch-ui`, enter the server URL (`https://<server>:6969`), check desired **Optional Mods**, toggle **Upload client logs** if requested, and click **Save & Sync Now**.
2. **In-Game (`F12`):** Press `F12` -> **EbiFetch** to toggle optional mods under **EbiFetch - Optional Mods** or toggle **Upload Logs** under **General**. Changes immediately write to `BepInEx/config/ebifetch-prefs.json`; restart SPT to apply added/removed mod files.

## License

MIT
