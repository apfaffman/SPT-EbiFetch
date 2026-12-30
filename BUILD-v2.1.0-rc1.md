# EbiFetch v2.1.0-rc1 build and handoff

**Local candidate for SPT 5.0.x** built on main at aca9ce3794fd7a33597b6843cda07255aaeee082 plus the working tree changes. No tag, commit, deployment or publication. The SPT 4.1 branch was untouched.

| Item | Value |
| --- | --- |
| Package | EbiFetch-v2.1.0-rc1-spt5.0.zip |
| Size | 11,608,797 bytes, 14 entries |
| SHA-256 | `cc5f0f94e04dc2c35577cc21bd907338b3aff91745f4b7fd76d3fb9f303142c9` |
| Build host | macOS arm64, .NET SDK 10.0.300, Go 1.27.5 |
| Targets | .NET 10 server and BepInEx plugin, Linux amd64 and Windows amd64 helpers |

The ZIP is ignored by Git. Keep it separately when moving between machines. The hash identifies this particular archive. Repackaging may change timestamps and bytes. See [SPEC.md](SPEC.md) for the intended behavior and [README.md](README.md) for user-facing changes. The earlier [roadmap](CODEX-RECOMMENDATIONS.md) remains a historical baseline.

## What changed

### Archive review and shared documents

- `Server/Services/ArchiveNormalizer.cs` removes automatic document and filename cleanup. After wrapper normalization, safe files in tracked folders stay in the plan. Disk scans, adoption, folder expansion and reconciliation follow the same policy. An in-scope README, changelog, dotfile or license is ordinary payload.
- Safe files outside the supported destinations require approval to exclude them or cancellation. This includes root README and LICENSE files. There is no install-anywhere option. The original archive stays intact. Entry size and ratio checks precede exclusion, with overflow-safe size accounting. Approval cannot rescue an empty plan, unsafe path, link, duplicate destination or protected target.
- `Server/Web/Pages/EbiFetchAdmin.razor` uses the existing review flow for uploads, Forge and Git. Repair, batch or individual updates and imports now request confirmation per affected archive instead of silently setting `IgnoreUntrackedFiles`. The latter dialog previews up to 20 paths. Declining skips that install. Earlier successful batch items remain installed. A paused dependency queue can require resubmitting the parent after review.
- `DiscardedClutter` and `DiscardedClutterCount` remain for compatibility and count approved exclusions. The legacy field names no longer describe a filename filter.
- `ModInstallerService` allows sharing for the same canonical path and SHA-256, with matching disk contents when present. Recognized names are LICENSE, optionally followed by -MIT, -APACHE, -BSD or -GPL, optionally ending in .txt, .md or .rst. Recognition ignores case, but both owners must agree on path spelling. Differing notices, LICENSE.dll and unrelated overlaps go through conflict resolution. An explicit replacement can remove a conflicting mod. Single deletion, bulk deletion and orphan cleanup retain surviving owners. Rehashing reuses one changed digest for all owners.

### Forge, repair and updater

- `ForgeClient.cs` no longer probes other patches to turn a failed semver range into a match. Parsed explicit SPT lists take precedence. A same-series entry alone is ineligible. Build-specific lists are honored. The secondary lookup for incompatible results can promote an exact match only. Update recommendations with incompatible metadata stay blocked. The admin update path resolves the requested version again even when given a direct link.
- `SelectRepairVersion` enforces pins before downloading mods and addons. Missing pins stop repair. Unpinned repair can use another compatible version and records the selected version. Addons can have only parent-mod metadata, so their existing unknown-SPT allowance remains. Explicit patch exclusions still apply.
- `Server/EbiFetch.Server.csproj` includes `SPT_Runtime/user/mods/EbiFetch/ebifetch-release.json`. Self-update checks the staged descriptor before live changes, requires the server and client DLLs, rejects unrelated destinations and runtime data, preserves existing config and removes legacy DLLs. The descriptor is limited to 4096 bytes. Its RC1 contents are below.

```json
{"product":"EbiFetch","sptSeries":"5.0","version":"2.1.0-rc1"}
```

The descriptor checks package identity and target. It provides no signature or publisher authentication. Missing descriptors are refused, including both historical 2.0.4 packages. Future builds need to keep emitting the correct descriptor. A 4.1 backport must set its own target. The old updater cannot retroactively acquire these checks. Use a backed-up test installation and verify the RC1 ZIP hash before upgrading.

### Server recovery

- `Server/Services/InstallTransaction.cs` extends `ManifestStore`. The installer operation lock serializes file operations. The manifest writer gate protects the write and rollback window. Archive install, update, repair, conflict replacement, single and bulk delete, and self-update use this mechanism. Metadata-only changes continue through the manifest store.
- `data/rollback-preparing/` receives copies of existing affected files, the prior manifest and `journal.json`. Each entry records the canonical path and whether it existed. A null path identifies the manifest. The zero-based entry index names the corresponding backup. Previously absent paths have no copy. Allow space for extraction plus the prior contents of every affected file.
- The server drains active file readers and refuses new sync requests with HTTP 503 during the change. A directory rename to `rollback-active` precedes live writes. Installs verify placed hashes before publishing the manifest by atomic file replacement. Self-update verifies placed files and leaves the mod registry alone. Renaming active to `rollback-done` commits the operation. Cleanup can be retried. Recovery uses the same backups if interrupted during restoration.
- Failure before commit restores prior bytes, recreates deleted paths, removes newly created files and restores the prior manifest. Recovery runs in `LoadAsync` before startup debris cleanup. If it fails, the active directory is retained and writes and sync remain blocked. Empty directories may remain. Extra copying and hashing trade disk usage and elapsed time for recoverability.
- If startup fails, stop SPT and preserve a copy of the entire EbiFetch directory including `data/`. Resolve disk space, file locks or permissions and restart. If the server DLL cannot load, restore a known-good compatible RC1 server bundle while preserving config, data and the active journal, then restart to let recovery run. If manual recovery is unavoidable, use the indexed copies and restore the manifest last. Never discard an active journal to bypass the error. A done directory represents a committed operation.
- Tests simulate interruption at filesystem boundaries. There is no guarantee against storage corruption, lost writes during sudden power loss, or another program modifying the same paths. Each mod is a separate transaction.

### Shared client ownership

- `Client/Models/ClientLedger.cs`, `PrefsStore.cs`, `SyncEngine.cs` and `ebifetch-ui/state.go` and `sync.go` share `BepInEx/config/.ebifetch-ledger.json` schema 2. `managedFiles` retains path spelling. `installedHashes` and `originalHashes` use normalized lowercase paths and SHA-256 hex values. Protected client state is excluded from server adoption and incoming sync.
- Both clients stage bounded parallel downloads under the config directory, verify them before live placement and checkpoint the ledger before activation. A failed download leaves live files and ownership untouched. Originals are stored by verified digest under `BepInEx/config/.ebifetch-originals/` separately from five-run removal backups. Keep that directory with the ledger. Missing or damaged originals stop restoration. Original blobs are retained and can accumulate.
- A pre-existing match stays unowned. Unchanged files introduced by EbiFetch use rolling removal backups on opt-out. Replaced files regain the saved original. Locally edited files are left in place on opt-out and released from ownership. Such files may remain active. Strict pruning can still remove unmanaged plugins and patchers. Keep it off for conservative migration.
- V1 paths lack proof of ownership. The migration leaves ambiguous files on disk and drops unsupported ownership claims. Previously installed v1 mods can therefore require manual cleanup. Upgrade the plugin and helper together. An older writer can discard the additional ledger fields.
- This release covers ownership and download staging. Client activation, ledger publication and removal do not yet form a crash-recoverable batch. Run one sync tool at a time. A failure during activation can leave a partial install, so preserve backups and resync before playing. Do not assume server rollback covers a player machine or the separate Go SPT updater.

### Attribution and packaging

The packaged `THIRD-PARTY-NOTICES.txt` contains the full original MIT texts from the local NarcoNet checkout a2766e0 and ModGod checkout 3f0c0a1, including urgrannyonfent, flir and Bewa. Existing credits remain. The verification compared the full texts against both LICENSE files. This is limited to the requested upstream notices. Separate dependency redistribution review remains open.

## Validation

| Check | RC1 result |
| --- | --- |
| Release build | 0 errors, 0 warnings |
| Server tests | 132 passed, 1 Linux x64 native test skipped |
| Plugin tests | 24 passed, including an actual helper handoff |
| Go race suite | 23 top-level tests passed, 30 including subtests, no skips |
| Static and dependency checks | go vet, go mod verify, git diff --check passed |
| Release inspection | CRC, case-insensitive uniqueness, target descriptor, one client DLL, both helpers, server DLL, SharpCompress, config, native tools and license texts checked. No runtime data. |
| Updater smoke test | Applied this ZIP in an isolated root and preserved config. Rejected both v2.0.4 release ZIPs and synthetic 4.1, mismatched version and missing descriptor packages. |

Regression tests cover range boundaries, explicit lists, pins, ownership conflicts, surviving owners, scope prompts at the installer boundary, archive limits, server path selection, a blocked manifest path, failed file placement, cancelled manifest write, recovery after simulated interruption, read draining and retry. Client coverage includes identical local DLLs, restored originals, local edits, legacy ledgers, failed downloads, strict pruning and protected paths. The plugin installed over a local file, a Go test executable updated it and the plugin restored the original from the shared ledger.

macOS bsdtar produced real 7z archives for managed extraction and the Go updater. The bundled Linux x64 executable cannot run on this Mac. Docker was stopped. Run `InstallSevenZip_UsesBundledNative7zzsAndParallelHashes` on Linux x64. No live game, Windows DLL-lock, Fika headless runtime, live Forge or interactive browser session was exercised. NuGet vulnerability auditing was disabled for the cached .NET test restores.

## Rebuild and repeat

From the repository root, use Bash with .NET 10, Go 1.25 or newer, and the native test prerequisites. Place both original `EbiFetch-v2.0.4-spt4.1.zip` and `EbiFetch-v2.0.4-spt5.0.zip` in the directory named by `EBIFETCH_AUDIT_ZIPS`. The package test is optional when this variable is absent. Without `EBIFETCH_HELPER_TEST` the plugin test exercises local restoration only.

```bash
set -e
export EBIFETCH_AUDIT_ZIPS="$PWD/release-fixtures"
export EBIFETCH_HELPER_TEST="$(mktemp -d)/helper.test"
(
  cd ebifetch-ui
  mkdir -p bin
  go mod verify
  go vet ./...
  go test -race -count=1 ./...
  go test -c -o "$EBIFETCH_HELPER_TEST" .
  GOOS=linux GOARCH=amd64 go build -trimpath -ldflags="-s -w" -buildvcs=false -o bin/ebifetch-ui .
  GOOS=windows GOARCH=amd64 go build -trimpath -ldflags="-s -w" -buildvcs=false -o bin/ebifetch-ui.exe .
)
dotnet build Server/EbiFetch.Server.csproj -c Release
cp EbiFetch-v2.1.0-rc1-spt5.0.zip "$EBIFETCH_AUDIT_ZIPS/"
dotnet test Tests/EbiFetch.Tests.csproj -c Release -p:SkipModPackaging=true
dotnet test Tests/Client/EbiFetch.Client.Tests.csproj -c Release -p:SkipModPackaging=true
unzip -t EbiFetch-v2.1.0-rc1-spt5.0.zip
shasum -a 256 EbiFetch-v2.1.0-rc1-spt5.0.zip
git diff --check
```

## Next agent priorities before stable release

1. Exercise native extraction on Linux x64 and loaded DLL replacement on Windows. Use disposable SPT 5.0 roots. Confirm restart behavior for both regular and headless clients.
2. Exercise the review dialogs in a live admin session for upload, Git, Forge, dependency queues, repair, update and import. Verify cancellation leaves the affected mod unchanged and confirm pin behavior against a real multi-build listing.
3. Kill a test server during replacement, orphan removal, manifest swap and cleanup. Restart twice. Include low disk space, a blocked restore, active downloads and a large modpack. Measure the staging, backup and hash costs.
4. Add interprocess client coordination and recoverable activation before claiming full client transaction safety. Consider explicit reporting for local files that remain active and safe garbage collection for unused original blobs.
5. Keep the target descriptor in packaging and rerun both legacy ZIP checks. Confirm helper and plugin versions in a live session and review dependency notices before distribution.
