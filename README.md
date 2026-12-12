# EbiFetch

EbiFetch is a mod manager and client sync suite for **SPT 4.1.6 / Fika**. Admins install, update, and organize mods from the built-in `:6969` SPT web interface, and players automatically stay in sync with zero manual file juggling.

## Features

### Server (`SPT_Runtime/user/mods/EbiFetch`)
- **Web Mod Manager (`/ebifetch`):** Manage mods directly inside SPT's `:6969` Server Information Center (SIC) using your existing admin login.
- **Forge & Archive Installs:** Install mods and addons straight from `sp-mod.com` by URL or ID, or upload `.zip` / `.7z` archives directly—fast native 7-Zip (`7zzs` / `7za.exe`) is bundled for multi-GB packs.
- **One-Click Updates & Clean Removal:** Batch-check Forge for updates, upgrade mods with automatic orphan cleanup, and delete mods cleanly with a **Server Restart Required** banner when server files change.
- **Per-Mod Sync Rules:** Mark mods as **enforced** or **optional**, choose which enforced mods sync to **Fika headless** hosts, and pick whether configs are seeded once (`seed_if_missing`) or overwritten.
- **Activity Log & Client Logs:** Review recent installs, updates, deletions, and option changes in **Activity Log**, and view or download players' uploaded `LogOutput` / `Player` logs in **Client Logs**.
- **Backup & Restore:** Export your mod list and server sync options to JSON, then restore or migrate to a new server with one click.

### Client (`BepInEx/plugins/EbiFetch.dll`)
- **Automatic Startup Sync:** Downloads required mods and your selected optional mods on launch, verifies file integrity, and prompts for a restart only when `.dll` / patcher files change.
- **Safe Cleanup:** Removes mods you opt out of without touching your own unmanaged mods (optional **Strict Client Pruning** can be toggled on the server).
- **In-Game `F12` Menu:** Toggle optional mods, enable automatic log uploads, or click **Upload Logs Now** directly from BepInEx's `F12` menu.
- **Fika Headless Aware:** Automatically detects `Fika.Headless.dll` and syncs only mods flagged for headless hosts.
- **Pre-Flight Helper (`ebifetch-ui`):** Optional standalone app you can drop in your SPT folder to browse optional mods, sync large packs, and upload logs from a local browser window before launching the game—sharing the exact same settings as `F12`.

---

## Installation

### Server & Client
1. Extract `EbiFetch.zip` into your SPT root folder:
   - Server files go to `SPT_Runtime/user/mods/EbiFetch/`.
   - Client plugin goes to `BepInEx/plugins/EbiFetch.dll`.
2. *(Optional)* Edit `SPT_Runtime/user/mods/EbiFetch/config.json` if you want to set an `uploadToken` for client log uploads (leave blank for LAN/Tailscale).
3. Start the SPT server.

### Pre-Flight Helper (`ebifetch-ui`)
1. Copy `ebifetch-ui` (Linux) or `ebifetch-ui.exe` (Windows) into your SPT root folder (next to `EscapeFromTarkov.exe` and `BepInEx/`).
2. Double-click `ebifetch-ui.exe` on Windows or run `./ebifetch-ui` on Linux.

---

## Using the SIC Server UI

1. Open `https://<server-ip>:6969`, sign in as an admin, and click the **EbiFetch** card.
2. **Install Mods:** Go to **Install Mod** to look up a `sp-mod.com` mod or addon URL/ID, or upload a `.zip` / `.7z` archive.
3. **Manage Mods:** On **Installed Mods**, set each mod's **Sync Type** (`enforced` / `optional`), **Headless** checkbox, and **Config Policy**, click **Files** to inspect tracked paths, or click **Check Forge Updates** to update mods inline.
4. **Logs & Activity:** Check **Activity Log** for recent server changes and **Client Logs** to inspect or download player logs by profile.
5. **Options & Backups:** Open **Options** to toggle **Strict Client Pruning** or **Sync Server Mods to Clients**, or to export/import your server configuration.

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

# Build Release and generate EbiFetch.zip at repo root
dotnet build EbiFetch.sln -c Release -m:1 -p:SptDir=/path/to/SPT

# Optional: copy client DLL directly to a local SPT install
dotnet build Client/EbiFetch.Client.csproj -p:DeployToSpt=true -p:SptDir=/path/to/SPT
```

```sh
# Test and build ebifetch-ui (Linux & Windows)
cd ebifetch-ui
go test -v -race ./...
go build -buildvcs=false -o ebifetch-ui .
GOOS=windows GOARCH=amd64 go build -buildvcs=false -o ebifetch-ui.exe .
```

</details>

## Credits & Inspiration

EbiFetch is a ground-up build inspired by the SPT mod-sync projects that came before it:
- **Corter's ModSync** — for pioneering the first practical SPT mod sync solution.
- **Bewa's ModGod** — for showing how usable a full-featured web management UI can be.
- **NarcoNet** — for carrying Corter's ModSync torch forward and introducing a practical pre-flight sync tool.

EbiFetch tries to blend the best ideas from each, and it wouldn't exist without them.

## License

[MIT](LICENSE)
