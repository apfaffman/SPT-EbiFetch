# EbiFetch

Lightweight, deterministic mod synchronization and client log management for **SPT 4.1.6 / Fika**, built around a single atomic server manifest and zero client configuration drift.

## Architecture & Features

- **Single Source of Truth (`data/manifest.json`):** All managed mods, tiers (`enforced`, `optional`, `headless`), Forge versions, config policies (`seed_if_missing`, `overwrite`), file sizes, and SHA-256 hashes live in one atomically updated manifest.
- **Unified Mod Identity:** Server (`SPT_Runtime/user/mods/...`) and client (`BepInEx/{plugins,config,patchers}/...`) files from the same `.zip` or `.7z` archive stay under one canonical `modId`.
- **Safe Archive Normalization:** Automatically converts Windows `\` separators to `/`, strips arbitrary top-level wrapper folders down to tracked roots, canonicalizes root casing (safe on Linux servers), discards non-runtime clutter (`README*`, `LICENSE*`, `*.md`, `.git*`, `.DS_Store`, `__MACOSX`), and rejects symlinks, path traversal, zip bombs, and untracked roots before writing to disk.
- **Atomic Updates & Clean Removal:** Extracts to staging, diffs against `manifest.json`, removes orphaned files from older versions, stages locked server DLLs into `data/pending-delete/` for next-boot sweep, and flags a **Server Restart Required** warning whenever server-side files change.
- **Integrated SPT `:6969` SIC Admin UI (`/ebifetch`):**
  - Native MudBlazor page registered on the `:6969` SIC landing page via `IModBlazorMetadata`, inheriting SPT's `Administrator` authentication.
  - Install mods from **Forge (`sp-mod.com`)** by URL or numeric Mod ID, or upload `.zip`/`.7z` archives directly (streamed via `/ebifetch/admin/upload` to support multi-GB packs).
  - Batch-check Forge updates (with `4.1.x` minor-series fallback), apply one-click updates, switch mod tiers (`enforced` / `optional` / `headless`) and config policies (`seed_if_missing` / `overwrite`), and delete mods cleanly.
  - Browse, preview, and download uploaded client logs (`LogOutput.log`, `Player.log`) organized by `profileId` (retaining the 5 most recent uploads per profile).
- **Client Sync & Log Upload API (`/ebifetch/api/*`):**
  - `GET /ebifetch/api/health` — server & SPT version check
  - `GET /ebifetch/api/manifest` — authoritative `manifest.json`
  - `GET /ebifetch/api/files/{*relativePath}` — manifest-allowlisted `side == "client"` file streaming (with gzip negotiation, `X-File-Sha256`, and `X-Uncompressed-Length`)
  - `POST /ebifetch/api/logs/{profileId}` — profile-scoped (+ optional token) multipart gzipped log upload
- **Client Components *(Phases 4–5, in progress)*:**
  - `EbiFetch.Client` (`BepInEx/plugins/EbiFetch.dll`): startup SHA-256 sync, `.ebifetch-ledger.json` cleanup, dynamic `F12` ConfigurationManager toggles synced with `BepInEx/config/ebifetch-prefs.json`, and async gzipped `LogOutput.log` + `Player.log` uploader.
  - `ebifetch-ui`: single-binary Go local web helper sharing the exact same `ebifetch-prefs.json` and `.ebifetch-ledger.json` for fast pre-flight mod staging.

## Repository Layout

```text
SPT-EbiFetch/
├── EbiFetch.sln              # C# solution (Server, Client, Tests)
├── Server/                   # EbiFetch.Server (.NET 10, SPT 4.1.6 + :6969 SIC Blazor UI)
├── Client/                   # EbiFetch.Client (netstandard2.1 BepInEx plugin)
├── Tests/                    # xUnit automated test suite
├── ebifetch-ui/              # Standalone Go pre-flight helper (Phase 5)
└── SPEC.md                   # Authoritative functional specification
```

## Prerequisites

- **SPT 4.1.6** (server + client)
- **.NET 10 SDK** (to build `Server`, `Client`, and `Tests`)
- **Go 1.24+** (for `ebifetch-ui`)

## Build & Test

```sh
# Run all C# unit tests
dotnet test EbiFetch.sln

# Build Release and generate EbiFetch.zip at the repository root
# (pass -p:SptDir=/path/to/SPT if your client install is not at /home/apfaffman/Games/SPT)
dotnet build EbiFetch.sln -c Release -p:SptDir=/path/to/SPT
```

To copy `EbiFetch.dll` directly into your local SPT `BepInEx/plugins/` folder during development:
```sh
dotnet build Client/EbiFetch.Client.csproj -p:DeployToSpt=true -p:SptDir=/path/to/SPT
```

## Installation

1. Build `EbiFetch.zip` (`dotnet build EbiFetch.sln -c Release`) and extract it into your SPT root directory:
   - Server files land in `SPT_Runtime/user/mods/EbiFetch/` (`EbiFetch.dll`, `SharpCompress.dll`, `config.json`).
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
   - Leave `uploadToken` empty to scope log uploads purely by valid SPT `profileId` (ideal for LAN/Tailscale). Set a non-empty secret to also require `X-EbiFetch-Token` on `POST /ebifetch/api/logs/{profileId}`.
3. Start the SPT server.

## Usage (Server Admin `:6969` SIC UI)

1. Open your SPT Server Interface Console at `https://<server-ip>:6969` and sign in as an administrator.
2. Click the **EbiFetch** card on the landing page (or navigate directly to `/ebifetch`).
3. **Install Mods:** Open the **Install Mod** tab to either:
   - Paste a `sp-mod.com` URL or numeric Forge Mod ID, click **Lookup**, pick a version, tier, and config policy, and click **Download & Install**; or
   - Upload a `.zip` or `.7z` archive directly.
4. **Manage Tiers, Policies & Updates:** In **Installed Mods**, change any mod's tier (`enforced`, `optional`, `headless`) or config policy (`seed_if_missing`, `overwrite`) inline, click **Check Forge Updates** to scan all Forge-linked mods, and use **Update** or **Delete** per mod.
5. **Server Restarts:** If the yellow **Server Restart Required** banner appears (indicating files under `SPT_Runtime/user/mods` changed), restart the SPT server so newly installed, updated, or deleted server mods take effect.
6. **Inspect Client Logs:** Open the **Client Logs** tab, choose a `profileId`, and preview or download any of the 5 most recent `LogOutput.log` / `Player.log` uploads.

## License

MIT
