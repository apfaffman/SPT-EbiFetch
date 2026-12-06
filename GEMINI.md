# Project Context: EbiFetch

## Overview & Specification
- **EbiFetch** is a deterministic SPT / Fika mod synchronization system consisting of:
  1. `EbiFetch.Server`: SPT 4.x C# server mod + `:6969` SIC management web interface.
  2. `EbiFetch.Client`: BepInEx C# startup sync plugin + `F12` ConfigurationManager integration + profile-tagged log uploader.
  3. `ebifetch-ui`: Single-binary Go local web helper for pre-flight optional mod selection and staging.
- Always treat `SPEC.md` in the repository root as the authoritative functional specification.

## Directory Boundaries & Reference Material
- **Read-Only Reference (`SPT-narconet`):** If `SPT-narconet` is mounted in the workspace context, treat it as **strictly read-only reference material** (for inspecting SPT `:6969` SIC web hooks, Forge API calls, and BepInEx ConfigurationManager patterns). Never modify, delete, or commit files inside `SPT-narconet`.
- **Target Workspace:** Write all new source files, tests, and build artifacts exclusively inside this `EbiFetch` repository.

## Core Architectural Rules
- **Single Source of Truth:** Never split server mod state across multiple JSON files. All managed mods, tiers (`enforced`, `optional`, `headless`), Forge versions, and SHA-256 file manifests live in one atomic `manifest.json` on the server.
- **Unified Mod Identity:** Server-side (`SPT/user/mods/...`) and client-side (`BepInEx/...`) files extracted from the same archive belong to a single canonical `modId` entry—never split into separate server/client mod entries.
- **Zero Client Drift:** Both `EbiFetch.Client` and `ebifetch-ui` read and write the exact same `ebifetch-prefs.json` schema (`serverUrl`, `profileId`, `uploadLogs`, `enabledOptionalMods`). Local file cleanup must strictly reference `.ebifetch-ledger.json` so unmanaged user mods are never touched.
- **Path Normalization:** Always normalize Windows backslashes (`\`) to POSIX forward slashes (`/`), strip arbitrary top-level archive wrapper folders down to `BepInEx/` or `user/`, and discard non-runtime clutter (`LICENSE*`, `*.md`, `README*`).

## Workflow & Verification
- Before implementing multi-file features, explore existing scaffolded project files and present a concise plan for approval.
- Verify every component compiles cleanly (`dotnet build` for C# server/client projects; `go build` / `go test` for `ebifetch-ui`) before marking tasks complete.
- Keep `bin/`, `obj/`, local test SPT directories, and temporary archives excluded via `.gitignore`.
