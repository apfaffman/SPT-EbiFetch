package main

import (
	"bytes"
	"compress/gzip"
	"context"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

func sha256Hex(b []byte) string {
	sum := sha256.Sum256(b)
	return hex.EncodeToString(sum[:])
}

func TestStateStore_ExactSharedSchemaParity(t *testing.T) {
	root := t.TempDir()
	store := NewStateStore(root)

	err := store.SavePrefs(ClientPrefs{
		ServerUrl:           "https://127.0.0.1:6969/",
		ProfileId:           "670000000000000000000001",
		UploadLogs:          true,
		EnabledOptionalMods: []string{"opt-b", "opt-a", "opt-b"},
	})
	if err != nil {
		t.Fatalf("SavePrefs: %v", err)
	}

	raw, err := os.ReadFile(store.PrefsPath())
	if err != nil {
		t.Fatalf("ReadFile prefs: %v", err)
	}

	var keys map[string]any
	if err := json.Unmarshal(raw, &keys); err != nil {
		t.Fatalf("Unmarshal raw prefs: %v", err)
	}
	for _, want := range []string{"serverUrl", "profileId", "uploadLogs", "enabledOptionalMods"} {
		if _, ok := keys[want]; !ok {
			t.Errorf("missing expected key %q in ebifetch-prefs.json", want)
		}
	}
	if len(keys) != 4 {
		t.Errorf("expected exactly 4 keys in ebifetch-prefs.json, got %d: %v", len(keys), keys)
	}

	loaded, err := store.LoadPrefs()
	if err != nil {
		t.Fatalf("LoadPrefs: %v", err)
	}
	if loaded.ServerUrl != "https://127.0.0.1:6969" || loaded.ProfileId != "670000000000000000000001" || !loaded.UploadLogs {
		t.Fatalf("unexpected loaded prefs: %+v", loaded)
	}
	if len(loaded.EnabledOptionalMods) != 2 || loaded.EnabledOptionalMods[0] != "opt-a" || loaded.EnabledOptionalMods[1] != "opt-b" {
		t.Fatalf("unexpected normalized enabledOptionalMods: %v", loaded.EnabledOptionalMods)
	}
}

func TestSyncEngine_SelfSignedTLS_Gzip_SeedIfMissing_LedgerCleanup(t *testing.T) {
	sptRoot := t.TempDir()
	mustMkdir := func(rel string) {
		if err := os.MkdirAll(filepath.Join(sptRoot, filepath.FromSlash(rel)), 0o755); err != nil {
			t.Fatal(err)
		}
	}
	mustMkdir("BepInEx/plugins")
	mustMkdir("BepInEx/config")
	mustMkdir("BepInEx/patchers")

	// Pre-existing unmanaged user mod + pre-existing user config.
	unmanagedPath := filepath.Join(sptRoot, "BepInEx", "plugins", "MyManualMod.dll")
	if err := os.WriteFile(unmanagedPath, []byte("keep-me"), 0o644); err != nil {
		t.Fatal(err)
	}
	existingCfg := filepath.Join(sptRoot, "BepInEx", "config", "core.cfg")
	if err := os.WriteFile(existingCfg, []byte("custom=1"), 0o644); err != nil {
		t.Fatal(err)
	}

	coreBytes := bytes.Repeat([]byte("core-dll-payload-"), 128) // >1KB so gzip path is exercised
	optBytes := []byte("optional-mod-v1")
	cfgBytes := []byte("custom=0")
	headlessBytes := []byte("headless-only")

	files := map[string][]byte{
		"BepInEx/plugins/Core.dll":         coreBytes,
		"BepInEx/config/core.cfg":          cfgBytes,
		"BepInEx/plugins/OptDir/Opt.dll":   optBytes,
		"BepInEx/plugins/HeadlessOnly.dll": headlessBytes,
	}

	manifest := ManifestDocument{
		SchemaVersion: 1,
		Mods: map[string]ManifestMod{
			"core": {
				Name:         "Core Mod",
				Tier:         "enforced",
				Version:      "1.0.0",
				ConfigPolicy: "seed_if_missing",
				Files: []ManifestFile{
					{RelativePath: "BepInEx/plugins/Core.dll", Sha256: sha256Hex(coreBytes), Size: int64(len(coreBytes)), Side: "client"},
					{RelativePath: "BepInEx/config/core.cfg", Sha256: sha256Hex(cfgBytes), Size: int64(len(cfgBytes)), Side: "client"},
					{RelativePath: "SPT_Runtime/user/mods/Core/Server.dll", Sha256: sha256Hex([]byte("srv")), Size: 3, Side: "server"},
				},
			},
			"opt-1": {
				Name:        "Optional Mod",
				Tier:        "optional",
				Version:     "2.1.0",
				ForgeUrl:    "https://sp-mod.com/mod/999/optional-mod",
				Description: "Big content pack",
				Files: []ManifestFile{
					{RelativePath: "BepInEx/plugins/OptDir/Opt.dll", Sha256: sha256Hex(optBytes), Size: int64(len(optBytes)), Side: "client"},
				},
			},
			"headless-1": {
				Name:    "Headless Only",
				Tier:    "headless",
				Version: "1.0.0",
				Files: []ManifestFile{
					{RelativePath: "BepInEx/plugins/HeadlessOnly.dll", Sha256: sha256Hex(headlessBytes), Size: int64(len(headlessBytes)), Side: "client"},
				},
			},
		},
	}

	// Self-signed TLS server mimicking SPT :6969.
	ts := httptest.NewTLSServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Path == "/ebifetch/api/manifest" {
			w.Header().Set("Content-Type", "application/json")
			_ = json.NewEncoder(w).Encode(manifest)
			return
		}
		if strings.HasPrefix(r.URL.Path, "/ebifetch/api/files/") {
			rel := strings.TrimPrefix(r.URL.Path, "/ebifetch/api/files/")
			data, ok := files[rel]
			if !ok {
				http.NotFound(w, r)
				return
			}
			if strings.Contains(r.Header.Get("Accept-Encoding"), "gzip") && len(data) >= 1024 {
				w.Header().Set("Content-Encoding", "gzip")
				gz := gzip.NewWriter(w)
				_, _ = gz.Write(data)
				_ = gz.Close()
				return
			}
			_, _ = w.Write(data)
			return
		}
		http.NotFound(w, r)
	}))
	defer ts.Close()

	store := NewStateStore(sptRoot)
	// Use NewSPTHTTPClient(false) — NOT ts.Client() — to verify self-signed TLS cert acceptance!
	engine := NewSyncEngine(sptRoot, store, NewSPTHTTPClient(false))
	app := &AppServer{sptRoot: sptRoot, store: store, engine: engine}
	routes := app.Routes()

	// 1. Sync via POST /api/sync with opt-1 enabled.
	body1, _ := json.Marshal(ClientPrefs{
		ServerUrl:           ts.URL,
		ProfileId:           "670000000000000000000001",
		UploadLogs:          true,
		EnabledOptionalMods: []string{"opt-1"},
	})
	rec := httptest.NewRecorder()
	routes.ServeHTTP(rec, httptest.NewRequest(http.MethodPost, "/api/sync", bytes.NewReader(body1)))
	if rec.Code != http.StatusOK {
		t.Fatalf("POST /api/sync status=%d body=%s", rec.Code, rec.Body.String())
	}

	var doneEvent SyncEvent
	for _, line := range strings.Split(strings.TrimSpace(rec.Body.String()), "\n") {
		var ev SyncEvent
		if err := json.Unmarshal([]byte(line), &ev); err != nil {
			t.Fatalf("invalid NDJSON line %q: %v", line, err)
		}
		if ev.Type == "error" {
			t.Fatalf("sync returned error event: %s", ev.Message)
		}
		if ev.Type == "done" {
			doneEvent = ev
		}
	}
	if doneEvent.Result == nil || doneEvent.Result.Added != 2 || doneEvent.Result.SkippedConfig != 1 {
		t.Fatalf("unexpected run 1 result: %+v", doneEvent.Result)
	}

	// Verify gzipped Core.dll landed intact, Opt.dll landed, HeadlessOnly.dll ignored, user cfg untouched.
	gotCore, err := os.ReadFile(filepath.Join(sptRoot, "BepInEx", "plugins", "Core.dll"))
	if err != nil || !bytes.Equal(gotCore, coreBytes) {
		t.Fatalf("Core.dll mismatch or missing: err=%v", err)
	}
	if _, err := os.Stat(filepath.Join(sptRoot, "BepInEx", "plugins", "HeadlessOnly.dll")); !os.IsNotExist(err) {
		t.Fatalf("headless mod should not be downloaded")
	}
	gotCfg, _ := os.ReadFile(existingCfg)
	if string(gotCfg) != "custom=1" {
		t.Fatalf("seed_if_missing overwrote existing user config: %q", string(gotCfg))
	}

	// 2. Check GET /api/state returns enforced + optional mods with client file sizes.
	stateRec := httptest.NewRecorder()
	routes.ServeHTTP(stateRec, httptest.NewRequest(http.MethodGet, "/api/state", nil))
	var stateResp StateResponse
	if err := json.Unmarshal(stateRec.Body.Bytes(), &stateResp); err != nil {
		t.Fatalf("decode /api/state: %v", err)
	}
	if len(stateResp.EnforcedMods) != 1 || len(stateResp.OptionalMods) != 1 {
		t.Fatalf("unexpected mod views: enforced=%d optional=%d", len(stateResp.EnforcedMods), len(stateResp.OptionalMods))
	}
	if stateResp.OptionalMods[0].ClientBytes != int64(len(optBytes)) || !stateResp.OptionalMods[0].ManagedOnDisk {
		t.Fatalf("unexpected optional mod view: %+v", stateResp.OptionalMods[0])
	}

	// 3. Uncheck opt-1 and sync -> Opt.dll + OptDir removed; MyManualMod.dll and core.cfg preserved!
	res2, err := engine.Sync(context.Background(), ClientPrefs{
		ServerUrl:           ts.URL,
		EnabledOptionalMods: []string{},
	}, nil)
	if err != nil {
		t.Fatalf("run 2 sync: %v", err)
	}
	if res2.Removed != 1 {
		t.Fatalf("expected 1 removed file, got %+v", res2)
	}
	if _, err := os.Stat(filepath.Join(sptRoot, "BepInEx", "plugins", "OptDir")); !os.IsNotExist(err) {
		t.Fatalf("expected empty OptDir to be pruned")
	}
	if _, err := os.Stat(unmanagedPath); err != nil {
		t.Fatalf("unmanaged user mod should never be touched: %v", err)
	}
	gotCfg2, _ := os.ReadFile(existingCfg)
	if string(gotCfg2) != "custom=1" {
		t.Fatalf("user config should still be preserved: %q", string(gotCfg2))
	}
}

func TestSyncEngine_RejectsSha256Mismatch(t *testing.T) {
	sptRoot := t.TempDir()
	ts := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Path == "/ebifetch/api/manifest" {
			_ = json.NewEncoder(w).Encode(ManifestDocument{
				SchemaVersion: 1,
				Mods: map[string]ManifestMod{
					"bad": {
						Name: "Bad",
						Tier: "enforced",
						Files: []ManifestFile{
							{RelativePath: "BepInEx/plugins/Bad.dll", Sha256: strings.Repeat("0", 64), Side: "client"},
						},
					},
				},
			})
			return
		}
		_, _ = w.Write([]byte("tampered"))
	}))
	defer ts.Close()

	store := NewStateStore(sptRoot)
	engine := NewSyncEngine(sptRoot, store, ts.Client())
	_, err := engine.Sync(context.Background(), ClientPrefs{ServerUrl: ts.URL}, nil)
	if err == nil || !strings.Contains(err.Error(), "SHA-256 mismatch") {
		t.Fatalf("expected SHA-256 mismatch error, got: %v", err)
	}
	if _, statErr := os.Stat(filepath.Join(sptRoot, "BepInEx", "plugins", "Bad.dll")); !os.IsNotExist(statErr) {
		t.Fatalf("corrupted file must not be installed")
	}
}
