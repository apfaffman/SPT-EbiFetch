package main

import (
	"context"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"testing"
)

func TestAuditPreserveExistingFile(t *testing.T) {
	root := t.TempDir()
	const rel = "BepInEx/plugins/MyPlugin.dll"
	path := filepath.Join(root, rel)
	if err := os.MkdirAll(filepath.Dir(path), 0755); err != nil {
		t.Fatal(err)
	}
	data := []byte("preexisting")
	if err := os.WriteFile(path, data, 0644); err != nil {
		t.Fatal(err)
	}
	manifest := ManifestDocument{SchemaVersion: 1, Mods: map[string]ManifestMod{"x": {Tier: "optional", Files: []ManifestFile{{RelativePath: rel, Side: "client", Sha256: sha256Hex(data), Size: int64(len(data))}}}}}
	ts := httptest.NewTLSServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) { json.NewEncoder(w).Encode(manifest) }))
	defer ts.Close()
	engine := NewSyncEngine(root, NewStateStore(root), ts.Client())
	for _, opt := range [][]string{{"x"}, {}} {
		if _, err := engine.Sync(context.Background(), ClientPrefs{ServerUrl: ts.URL, EnabledOptionalMods: opt}, func(SyncEvent) {}); err != nil {
			t.Fatal(err)
		}
	}
	if _, err := os.Stat(path); err != nil {
		t.Fatalf("preexisting DLL missing after opt-out: %v", err)
	}
}

func TestOptOutOriginalAndLocalEdit(t *testing.T) {
	for _, edited := range []bool{false, true} {
		root := t.TempDir()
		const rel = "BepInEx/plugins/Local.dll"
		path := filepath.Join(root, rel)
		if err := os.MkdirAll(filepath.Dir(path), 0755); err != nil {
			t.Fatal(err)
		}
		if err := os.WriteFile(path, []byte("original"), 0644); err != nil {
			t.Fatal(err)
		}
		data := []byte("installed")
		manifest := ManifestDocument{SchemaVersion: 1, Mods: map[string]ManifestMod{"x": {Tier: "optional", Files: []ManifestFile{{RelativePath: rel, Side: "client", Sha256: sha256Hex(data), Size: int64(len(data))}}}}}
		ts := httptest.NewTLSServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
			if r.URL.Path == "/ebifetch/api/manifest" {
				json.NewEncoder(w).Encode(manifest)
			} else {
				w.Write(data)
			}
		}))
		defer ts.Close()
		store := NewStateStore(root)
		engine := NewSyncEngine(root, store, ts.Client())
		syncMod := func(opts []string) {
			if _, err := engine.Sync(context.Background(), ClientPrefs{ServerUrl: ts.URL, EnabledOptionalMods: opts}, nil); err != nil {
				t.Fatal(err)
			}
		}
		syncMod([]string{"x"})
		syncMod([]string{"x"})
		ledger, err := store.LoadLedger()
		if err != nil || ledger.SchemaVersion != 2 || len(ledger.OriginalHashes) != 1 {
			t.Fatalf("ledger %v %v", ledger, err)
		}
		if b, err := os.ReadFile(path); err != nil || string(b) != "installed" {
			t.Fatal("install failed")
		}
		want := "original"
		if edited {
			want = "edited"
			if err := os.WriteFile(path, []byte(want), 0644); err != nil {
				t.Fatal(err)
			}
		}
		syncMod(nil)
		if b, err := os.ReadFile(path); err != nil || string(b) != want {
			t.Fatalf("got %s, want %s, %v", b, want, err)
		}
	}
	if isAllowedClientRelPath("BepInEx/config/.ebifetch-originals/abc", false) {
		t.Fatal("originals exposed")
	}
}

func TestPluginHandoff(t *testing.T) {
	root := os.Getenv("EBIFETCH_HANDOFF_ROOT")
	if root == "" {
		root = t.TempDir()
	}
	const rel = "BepInEx/plugins/Handoff.dll"
	data := []byte("helper")
	manifest := ManifestDocument{SchemaVersion: 1, Mods: map[string]ManifestMod{"x": {Tier: "optional", Files: []ManifestFile{{RelativePath: rel, Side: "client", Sha256: sha256Hex(data), Size: int64(len(data))}}}}}
	ts := httptest.NewTLSServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Path == "/ebifetch/api/manifest" {
			json.NewEncoder(w).Encode(manifest)
		} else {
			w.Write(data)
		}
	}))
	defer ts.Close()
	store := NewStateStore(root)
	engine := NewSyncEngine(root, store, ts.Client())
	if _, err := engine.Sync(context.Background(), ClientPrefs{ServerUrl: ts.URL, EnabledOptionalMods: []string{"x"}}, nil); err != nil {
		t.Fatal(err)
	}
	ledger, err := store.LoadLedger()
	if err != nil || ledger.InstalledHashes["bepinex/plugins/handoff.dll"] != sha256Hex(data) {
		t.Fatalf("unexpected ledger %v %v", ledger, err)
	}
}

func TestBadDownloadLeavesLiveFilesAndLedgerUntouched(t *testing.T) {
	root := t.TempDir()
	const a = "BepInEx/plugins/a.dll"
	const b = "BepInEx/plugins/b.dll"
	path := filepath.Join(root, a)
	if err := os.MkdirAll(filepath.Dir(path), 0755); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(path, []byte("original"), 0644); err != nil {
		t.Fatal(err)
	}
	data := []byte("new")
	files := []ManifestFile{{RelativePath: a, Side: "client", Sha256: sha256Hex(data), Size: 3}, {RelativePath: b, Side: "client", Sha256: sha256Hex(data), Size: 3}}
	manifest := ManifestDocument{SchemaVersion: 1, Mods: map[string]ManifestMod{"x": {Tier: "enforced", Files: files}}}
	ts := httptest.NewTLSServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		switch r.URL.Path {
		case "/ebifetch/api/manifest":
			json.NewEncoder(w).Encode(manifest)
		case "/ebifetch/api/files/" + a:
			w.Write(data)
		default:
			w.Write([]byte("bad"))
		}
	}))
	defer ts.Close()
	store := NewStateStore(root)
	engine := NewSyncEngine(root, store, ts.Client())
	if _, err := engine.Sync(context.Background(), ClientPrefs{ServerUrl: ts.URL}, nil); err == nil {
		t.Fatal("accepted invalid download")
	}
	if content, err := os.ReadFile(path); err != nil || string(content) != "original" {
		t.Fatal("live file changed")
	}
	for _, p := range []string{filepath.Join(root, b), store.LedgerPath()} {
		if _, err := os.Stat(p); !os.IsNotExist(err) {
			t.Fatalf("unexpected file %s", p)
		}
	}
}

func TestLegacyLedgerPreservesFiles(t *testing.T) {
	root := t.TempDir()
	store := NewStateStore(root)
	path := filepath.Join(root, "BepInEx/plugins/legacy.dll")
	for _, dir := range []string{filepath.Dir(path), store.configDir} {
		if err := os.MkdirAll(dir, 0755); err != nil {
			t.Fatal(err)
		}
	}
	if err := os.WriteFile(path, []byte("legacy"), 0644); err != nil {
		t.Fatal(err)
	}
	if err := writeJSONAtomically(store.LedgerPath(), ClientLedger{SchemaVersion: 1, ManagedFiles: []string{"BepInEx/plugins/legacy.dll"}}); err != nil {
		t.Fatal(err)
	}
	ts := httptest.NewTLSServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		json.NewEncoder(w).Encode(ManifestDocument{SchemaVersion: 1, Mods: map[string]ManifestMod{}})
	}))
	defer ts.Close()
	if _, err := NewSyncEngine(root, store, ts.Client()).Sync(context.Background(), ClientPrefs{ServerUrl: ts.URL}, nil); err != nil {
		t.Fatal(err)
	}
	if _, err := os.Stat(path); err != nil {
		t.Fatal(err)
	}
}

func TestFailedActivationPreservesPriorInstalledHashAndRestoresOriginal(t *testing.T) {
	root := t.TempDir()
	const blocked = "BepInEx/plugins/AaaBlocked.dll"
	const local = "BepInEx/plugins/Local.dll"
	localPath := filepath.Join(root, local)
	if err := os.MkdirAll(filepath.Dir(localPath), 0755); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(localPath, []byte("orig"), 0644); err != nil {
		t.Fatal(err)
	}

	v1 := []byte("v1")
	v2 := []byte("v2")
	currentManifest := ManifestDocument{
		SchemaVersion: 1,
		Mods: map[string]ManifestMod{
			"x": {Tier: "optional", Files: []ManifestFile{{RelativePath: local, Side: "client", Sha256: sha256Hex(v1), Size: int64(len(v1))}}},
		},
	}
	payloads := map[string][]byte{"/ebifetch/api/files/" + local: v1}
	ts := httptest.NewTLSServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Path == "/ebifetch/api/manifest" {
			json.NewEncoder(w).Encode(currentManifest)
			return
		}
		w.Write(payloads[r.URL.Path])
	}))
	defer ts.Close()

	store := NewStateStore(root)
	engine := NewSyncEngine(root, store, ts.Client())
	if _, err := engine.Sync(context.Background(), ClientPrefs{ServerUrl: ts.URL, EnabledOptionalMods: []string{"x"}}, nil); err != nil {
		t.Fatal(err)
	}
	if b, err := os.ReadFile(localPath); err != nil || string(b) != "v1" {
		t.Fatalf("expected v1, got %q %v", b, err)
	}

	// Block activation of the first file in the v2 batch with a directory at the destination path.
	if err := os.MkdirAll(filepath.Join(root, blocked), 0755); err != nil {
		t.Fatal(err)
	}
	currentManifest = ManifestDocument{
		SchemaVersion: 1,
		Mods: map[string]ManifestMod{
			"x": {
				Tier: "optional",
				Files: []ManifestFile{
					{RelativePath: blocked, Side: "client", Sha256: sha256Hex(v2), Size: int64(len(v2))},
					{RelativePath: local, Side: "client", Sha256: sha256Hex(v2), Size: int64(len(v2))},
				},
			},
		},
	}
	payloads["/ebifetch/api/files/"+blocked] = v2
	payloads["/ebifetch/api/files/"+local] = v2
	if _, err := engine.Sync(context.Background(), ClientPrefs{ServerUrl: ts.URL, EnabledOptionalMods: []string{"x"}}, nil); err == nil {
		t.Fatal("expected activation failure")
	}

	// Opting out must still recognize v1 on disk as ours and restore "orig".
	if _, err := engine.Sync(context.Background(), ClientPrefs{ServerUrl: ts.URL, EnabledOptionalMods: nil}, nil); err != nil {
		t.Fatal(err)
	}
	if b, err := os.ReadFile(localPath); err != nil || string(b) != "orig" {
		t.Fatalf("expected orig restored after failed update + opt-out, got %q %v", b, err)
	}
}

func TestStrictPruningRemovesEditedManagedDllOnFirstRun(t *testing.T) {
	root := t.TempDir()
	const rel = "BepInEx/plugins/Edited.dll"
	path := filepath.Join(root, rel)
	data := []byte("v1")
	manifest := ManifestDocument{
		SchemaVersion: 1,
		StrictPruning: true,
		Mods: map[string]ManifestMod{
			"x": {Tier: "optional", Files: []ManifestFile{{RelativePath: rel, Side: "client", Sha256: sha256Hex(data), Size: int64(len(data))}}},
		},
	}
	ts := httptest.NewTLSServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Path == "/ebifetch/api/manifest" {
			json.NewEncoder(w).Encode(manifest)
			return
		}
		w.Write(data)
	}))
	defer ts.Close()

	store := NewStateStore(root)
	engine := NewSyncEngine(root, store, ts.Client())
	if _, err := engine.Sync(context.Background(), ClientPrefs{ServerUrl: ts.URL, EnabledOptionalMods: []string{"x"}}, nil); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(path, []byte("tampered"), 0644); err != nil {
		t.Fatal(err)
	}
	res, err := engine.Sync(context.Background(), ClientPrefs{ServerUrl: ts.URL, EnabledOptionalMods: nil}, nil)
	if err != nil {
		t.Fatal(err)
	}
	if _, err := os.Stat(path); !os.IsNotExist(err) {
		t.Fatalf("expected edited DLL to be pruned on first run under strictPruning, stat err=%v", err)
	}
	if res.UnmanagedCount != 0 {
		t.Fatalf("expected 0 unmanaged, got %d", res.UnmanagedCount)
	}
}

func TestSaveOwnershipInitializesNilMaps(t *testing.T) {
	store := NewStateStore(t.TempDir())
	if err := store.saveOwnership(ClientLedger{}, []string{"BepInEx/plugins/a.dll"}); err != nil {
		t.Fatal(err)
	}
	raw, err := os.ReadFile(store.LedgerPath())
	if err != nil {
		t.Fatal(err)
	}
	var doc map[string]any
	if err := json.Unmarshal(raw, &doc); err != nil {
		t.Fatal(err)
	}
	if _, ok := doc["installedHashes"].(map[string]any); !ok {
		t.Fatalf("installedHashes must serialize as object, got %#v", doc["installedHashes"])
	}
	if _, ok := doc["originalHashes"].(map[string]any); !ok {
		t.Fatalf("originalHashes must serialize as object, got %#v", doc["originalHashes"])
	}
}
