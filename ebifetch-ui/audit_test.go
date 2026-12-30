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
