# Project Specification: EbiFetch (SPT ModSync Server + Client)

Build **EbiFetch**, a lightweight, deterministic mod synchronization system for Single Player Tarkov (SPT) / Fika. Prioritize simplicity, atomic state management, and zero configuration drift.

> **Credits & Acknowledgements:** EbiFetch builds upon ideas and implementation patterns established by **Corter's ModSync**, **Bewa's ModGod**, and **madmanbeavis & flir063's NarcoNet** (which was used as reference material during early development). See `README.md` and `THIRD-PARTY-NOTICES.txt` for full credits and upstream license notices.

## Core Architecture & Guiding Principles
- **Single Source of Truth:** Do NOT split server state across multiple JSON files. Maintain a single `manifest.json` on the server as the authoritative registry for all managed mods, their file trees, SHA-256 hashes, and deployment tiers.
- **Unified Mod Identity:** Treat server-side (`SPT_Runtime/user/mods/...`) and client-side (`BepInEx/...`) components from a single archive as **one unified mod entry** under a single ID and version, never split into separate entries.
- **No Desired-State Caching on Client:** Clients always fetch the current desired manifest live from the server rather than caching server manifests. Clients persist minimal local preferences (`ebifetch-prefs.json`: server URL, `profileId`, log-upload toggle, optional `uploadToken`, and opted-in optional mod IDs) plus a local sync ledger (`.ebifetch-ledger.json`) tracking managed file paths for cleanup.

---

## 1. Server Component (`EbiFetch.Server` + `:6969` SIC Management UI)
- **Tracked Directories:** Manage non-vanilla files exclusively within:
  - `SPT_Runtime/user/mods`
  - `BepInEx/plugins`
  - `BepInEx/config`
  - `BepInEx/patchers`
  - `EscapeFromTarkov_Data` (strictly ledger-only on clients — never subject to Strict Client Pruning so vanilla game files are never touched)
- **Unified `manifest.json` Schema:**
  - Keyed by canonical `modId` (Forge ID or slug).
  - Fields per mod: `name`, `tier` (`"enforced" | "optional"`), `syncToHeadless` (bool, valid on `enforced` mods to also deliver them to Fika headless hosts), `version` (Forge version string or manual override), `pinVersion` (bool, skips **Update All** and locks individual Forge Status update clicks until unpinned; optional/nullable in exported backups so legacy exports preserve existing pins), `forgeUrl`, `description`, `configPolicy` (`"seed_if_missing" | "overwrite"`), and `files` (array of `{ relativePath, sha256, side: "server" | "client" }`).
- **Archive Ingestion & Normalization:**
  - Support `.zip` and `.7z` archives via direct file upload or Forge Mod ID / URL fetch.
  - Normalize Windows backslashes (`\`) to POSIX forward slashes (`/`).
  - Auto-detect and strip arbitrary top-level wrapper folders until reaching standard `BepInEx/`, `EscapeFromTarkov_Data/`, or `user/` roots.
  - Discard non-runtime clutter (`*.md`, `README*`, `.git*`, `.DS_Store`, `__MACOSX`), while preserving `LICENSE*` files inside tracked mod directories.
  - Record every extracted file's normalized path and SHA-256 hash into `manifest.json`.
- **Versioning, Updates, Self-Update & Clean Removal:**
  - Check Forge for newer versions against the stored `version` field (respecting semver compatibility ranges and per-mod `pinVersion` locks).
  - On update: extract to a staging directory, diff against the existing `files` list in `manifest.json`, delete orphaned files from the previous version, install new files, and swap `manifest.json` atomically via temp-file replacement. *(Limitation: `manifest.json` itself is written atomically, but multi-file live writes/removals and self-updates do not yet provide full transactional rollback after a mid-operation failure or crash; crash recovery is planned for v2.1.0.)*
  - On EbiFetch self-update (Forge `#3711`): validates archive targets strictly within EbiFetch server/client paths, preserves `data/` and `config.json`, stages locked Windows DLL swaps, cleans legacy `EbiFetch.dll`, and flags a server restart.
  - On mod deletion: remove all files associated with that `modId` from disk and `manifest.json`, flagging if a server restart is required.
- **Admin Web Interface (Integrated with SPT `:6969` SIC interface):**
  - Install mods via Forge link/ID or archive upload.
  - View all installed mods with Forge links, descriptions, current vs. available Forge versions, and a one-click update button.
  - Change mod tier (`enforced` in blue, `optional` in green) via dropdown selectors, with a per-mod `Headless` checkbox beside `enforced` mods.
  - Delete mods with a server-restart warning banner when server-side files were modified.
  - Configure server-wide sync options (`strictPruning`, `syncServerModsToClients`, `autoSyncClientPlugin`, `clientLogUploadsEnabled`, optional `logUploadToken`, and `displayTimeZone`, persisted in `manifest.json`) and Backup & Restore (with disk reconciliation and existing-config preservation) in the Options tab, plus **Scan Disk** adoption of existing unmanaged mods in Install Mod.
- **Client Log Receiver Endpoint:**
  - Disabled by default until enabled in SIC Options; enforces valid SPT `profileId`, optional shared `X-EbiFetch-Token`, 2 MiB compressed request size cap, and per-profile rate limiting.
  - Store logs on the server organized by `logs/<profileId>/<timestamp>/`, retaining the 5 most recent uploads per profile, viewable/downloadable in the admin UI.

---

## 2. Client Component (`EbiFetch.dll` + `ebifetch-ui` Local Go Helper)
- **Shared Preference File (`ebifetch-prefs.json`):**
  - Both `EbiFetch.dll` and `ebifetch-ui` read and write the exact same `ebifetch-prefs.json` file in the client's SPT root/BepInEx config directory, preventing any split-brain state between the external web UI and in-game `F12` settings.
  - Stores only: `serverUrl`, `profileId`, `uploadLogs` (bool), optional `uploadToken`, and `enabledOptionalMods` (array of canonical `modId` strings).
- **Startup Sync & In-Game `F12` Integration (`EbiFetch.dll`):**
  - Runs at SPT launch before game initialization completes.
  - Fetches the server's `manifest.json` and computes the desired client state: on standard player clients, all `side == "client"` files for `tier == "enforced"` mods PLUS `tier == "optional"` mods whose `modId` is present in `ebifetch-prefs.json`; on Fika headless hosts (auto-detected via `Fika.Headless.dll` / `com.fika.headless`), only `tier == "enforced"` mods with `syncToHeadless: true` (protecting `Fika.Core.dll` and `Fika.Headless.dll` from Strict Pruning and auto-exiting cleanly after DLL updates so process managers restart automatically).
  - Compares local files against desired SHA-256 hashes:
    - Downloads missing or mismatched files (respecting `configPolicy: "seed_if_missing"` for existing config/data files under `BepInEx/`).
    - Removes previously synced managed files no longer in the desired set using a local `.ebifetch-ledger.json` so unmanaged user mods are never touched when `strictPruning` is off (note: current ledger entries track synced paths without distinguishing pre-existing user files whose SHA-256 already matched an opted-in mod; full file-ownership history is planned for v2.1.0); when `strictPruning` is enabled in `manifest.json`, also prunes unmanaged `.dll`/`.exe` files and untracked mod folders under `BepInEx/plugins/` and `BepInEx/patchers/` while preserving SPT core files, `EbiFetch.dll`, `BepInEx/config/`, and runtime data inside approved mod folders.
  - **BepInEx `F12` ConfigurationManager Support:** Dynamically registers a boolean toggle (`ConfigEntry<bool>`) under the `EbiFetch - Optional Mods` category for every `optional` mod in `manifest.json` (with the mod's description and Forge URL in the tooltip). Toggling a setting in-game updates `ebifetch-prefs.json` immediately and displays a notification prompting the user to restart SPT to apply the file changes.
  - If any `.dll`, patcher, or `EscapeFromTarkov_Data/` file was added, updated, or removed during startup sync, display a clear UI/console prompt instructing the user to exit and restart SPT.
  - Optionally gzip-compress and upload client logs (`LogOutput.log`, `Player.log`) tagged with `profileId` (configurable via both `F12` and `ebifetch-ui`).
- **Standalone Local Client Go WebApp (`ebifetch-ui`):**
  - Single-binary Go executable placed in the user's SPT root directory for fast pre-flight staging before launching SPT.
  - Launches a local browser UI (`localhost:<port>`) showing `enforced` mods (read-only) and searchable/filterable `optional` mods (with descriptions, Forge links, file sizes, and checkboxes).
  - Writes selections directly to `ebifetch-prefs.json` and executes the exact same SHA-256 sync and `.ebifetch-ledger.json` cleanup immediately—allowing users to pre-stage large mods (e.g., WTT Content Backport) before booting the game.
