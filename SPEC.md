# Project Specification: EbiFetch (SPT ModSync Server + Client)

Build **EbiFetch**, a lightweight, deterministic mod synchronization system for Single Player Tarkov (SPT) / Fika. Prioritize simplicity, atomic state management, and zero configuration drift.

> **Credits & Acknowledgements:** EbiFetch builds upon ideas and implementation patterns established by **Corter's ModSync**, **Bewa's ModGod**, and **madmanbeavis & flir063's NarcoNet** (which was used as reference material during early development). See `README.md` and `THIRD-PARTY-NOTICES.txt` for full credits and upstream license notices.

## Core Architecture & Guiding Principles
- **Archive fidelity:** Preserve all safe files within supported destinations, including documentation, dotfiles and licenses. Never infer usefulness from a name or extension. After wrapper normalization, present safe out-of-scope paths for explicit exclusion or cancel the installation. Reject unsafe entries, protected targets, duplicate destinations and archives without installable files regardless of approval.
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
  - Apply the same scope rules to uploads, Forge, Git releases, repairs, updates and restores. Scanning and reconciliation retain in-scope documents. Only recognized license documents at the same canonical path with identical SHA-256 may share ownership. Different content requires conflict resolution. Remove a shared path only after its last owner leaves.
  - Record every extracted file's normalized path and SHA-256 hash into `manifest.json`.
- **Versioning, Updates, Self-Update & Clean Removal:**
  - Exclude builds that omit the running patch from an explicit SPT version list or exclude it by range. A shared major and minor version alone cannot authorize an automatic install. Check Forge for newer versions against the stored `version` field (respecting semver compatibility ranges and per-mod `pinVersion` locks).
  - Before modifying live files, persist rollback copies and an operation journal. Publish the manifest atomically after file placement. Restore the prior state on failure and recover interrupted operations before startup cleanup or serving sync. The journal is transient. Drain active downloads and return HTTP 503 to new sync requests during changes or unresolved recovery.
  - Self-update requires an exact running-version compatibility match and a package descriptor for EbiFetch, the requested version and the current SPT series. Preserve config.json and data/, reject foreign destinations, remove obsolete DLLs and prompt for restart. Never substitute a pinned release during repair.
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
    - Both clients use schema 2 of .ebifetch-ledger.json for ownership history. Matching pre-existing files remain unowned. Record installed hashes and preserve replaced originals outside rolling cleanup. On opt-out remove only unchanged owned files and restore originals. Preserve ambiguous legacy or locally edited files by default. Strict pruning remains an explicit exception for unmanaged plugins and patchers. Protect SPT core, configs and EscapeFromTarkov_Data from strict pruning.
  - **BepInEx `F12` ConfigurationManager Support:** Dynamically registers a boolean toggle (`ConfigEntry<bool>`) under the `EbiFetch - Optional Mods` category for every `optional` mod in `manifest.json` (with the mod's description and Forge URL in the tooltip). Toggling a setting in-game updates `ebifetch-prefs.json` immediately and displays a notification prompting the user to restart SPT to apply the file changes.
  - If any `.dll`, patcher, or `EscapeFromTarkov_Data/` file was added, updated, or removed during startup sync, display a clear UI/console prompt instructing the user to exit and restart SPT.
  - Optionally gzip-compress and upload client logs (`LogOutput.log`, `Player.log`) tagged with `profileId` (configurable via both `F12` and `ebifetch-ui`).
- **Standalone Local Client Go WebApp (`ebifetch-ui`):**
  - Single-binary Go executable placed in the user's SPT root directory for fast pre-flight staging before launching SPT.
  - Launches a local browser UI (`localhost:<port>`) showing `enforced` mods (read-only) and searchable/filterable `optional` mods (with descriptions, Forge links, file sizes, and checkboxes).
  - Writes selections directly to `ebifetch-prefs.json` and executes the exact same SHA-256 sync and `.ebifetch-ledger.json` cleanup immediately—allowing users to pre-stage large mods (e.g., WTT Content Backport) before booting the game.
