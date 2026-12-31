package main

import (
	"bytes"
	"compress/gzip"
	"context"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"io"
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
	existingPluginJSON := filepath.Join(sptRoot, "BepInEx", "plugins", "BotTraversal", "Data", "bottraversal.options.json")
	if err := os.MkdirAll(filepath.Dir(existingPluginJSON), 0o755); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(existingPluginJSON, []byte(`{"custom":true}`), 0o644); err != nil {
		t.Fatal(err)
	}
	existingPluginJSONC := filepath.Join(sptRoot, "BepInEx", "plugins", "BotTraversal", "Data", "settings.jsonc")
	if err := os.WriteFile(existingPluginJSONC, []byte("// user\n{\"enabled\":true}"), 0o644); err != nil {
		t.Fatal(err)
	}

	coreBytes := bytes.Repeat([]byte("core-dll-payload-"), 128) // >1KB so gzip path is exercised
	optBytes := []byte("optional-mod-v1")
	cfgBytes := []byte("custom=0")
	pluginJSONBytes := []byte(`{"custom":false}`)
	pluginJSONCBytes := []byte("// default\n{\"enabled\":false}")
	headlessBytes := []byte("headless-only")

	files := map[string][]byte{
		"BepInEx/plugins/Core.dll":                                    coreBytes,
		"BepInEx/config/core.cfg":                                     cfgBytes,
		"BepInEx/plugins/BotTraversal/Data/bottraversal.options.json": pluginJSONBytes,
		"BepInEx/plugins/BotTraversal/Data/settings.jsonc":            pluginJSONCBytes,
		"BepInEx/plugins/OptDir/Opt.dll":                              optBytes,
		"BepInEx/plugins/HeadlessOnly.dll":                            headlessBytes,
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
					{RelativePath: "BepInEx/plugins/BotTraversal/Data/bottraversal.options.json", Sha256: sha256Hex(pluginJSONBytes), Size: int64(len(pluginJSONBytes)), Side: "client"},
					{RelativePath: "BepInEx/plugins/BotTraversal/Data/settings.jsonc", Sha256: sha256Hex(pluginJSONCBytes), Size: int64(len(pluginJSONCBytes)), Side: "client"},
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
			"server-only-opt": {
				Name:    "Server Only Optional",
				Tier:    "optional",
				Version: "0.3.0",
				Files: []ManifestFile{
					{RelativePath: "SPT_Runtime/user/mods/ServerOnly/Server.dll", Sha256: sha256Hex([]byte("srv-only")), Size: 8, Side: "server"},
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

	// 1. Sync via POST /api/sync with opt-1 enabled (using valid loopback Host + CSRF token).
	body1, _ := json.Marshal(ClientPrefs{
		ServerUrl:           ts.URL,
		ProfileId:           "670000000000000000000001",
		UploadLogs:          true,
		EnabledOptionalMods: []string{"opt-1"},
	})
	syncReq := httptest.NewRequest(http.MethodPost, "http://127.0.0.1:8765/api/sync", bytes.NewReader(body1))
	syncReq.Header.Set(csrfHeaderName, app.ensureCSRFToken())
	rec := httptest.NewRecorder()
	routes.ServeHTTP(rec, syncReq)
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
	if doneEvent.Result == nil || doneEvent.Result.Added != 2 || doneEvent.Result.SkippedConfig != 3 {
		t.Fatalf("unexpected run 1 result: %+v", doneEvent.Result)
	}

	// Verify gzipped Core.dll landed intact, Opt.dll landed, HeadlessOnly.dll ignored, user configs untouched.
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
	gotPluginJSON, _ := os.ReadFile(existingPluginJSON)
	if string(gotPluginJSON) != `{"custom":true}` {
		t.Fatalf("seed_if_missing overwrote existing plugin json config: %q", string(gotPluginJSON))
	}
	gotPluginJSONC, _ := os.ReadFile(existingPluginJSONC)
	if string(gotPluginJSONC) != "// user\n{\"enabled\":true}" {
		t.Fatalf("seed_if_missing overwrote existing plugin jsonc config: %q", string(gotPluginJSONC))
	}

	// 2. Check GET /api/state returns enforced + optional mods with client file sizes.
	stateRec := httptest.NewRecorder()
	routes.ServeHTTP(stateRec, httptest.NewRequest(http.MethodGet, "http://127.0.0.1:8765/api/state", nil))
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

func TestSyncEngine_StrictPruning_RemovesUnmanagedWhileProtectingCoreAndColocatedServer(t *testing.T) {
	sptRoot := t.TempDir()
	write := func(rel, content string) string {
		full := filepath.Join(sptRoot, filepath.FromSlash(rel))
		if err := os.MkdirAll(filepath.Dir(full), 0o755); err != nil {
			t.Fatal(err)
		}
		if err := os.WriteFile(full, []byte(content), 0o644); err != nil {
			t.Fatal(err)
		}
		return full
	}

	sptCore := write("BepInEx/plugins/spt/spt-core.dll", "core")
	sptPrepatch := write("BepInEx/patchers/spt-prepatch.dll", "prepatch")
	selfDll := write("BepInEx/plugins/EbiFetch.dll", "self")
	runtimeJson := write("BepInEx/plugins/Approved/presets.json", "{}")
	rogueInApproved := write("BepInEx/plugins/Approved/Cheat.dll", "cheat")
	looseCheat := write("BepInEx/plugins/LooseCheat.dll", "cheat")
	unmanagedFile := write("BepInEx/plugins/UnmanagedPack/data.bin", "bin")
	emptyRemnant := filepath.Join(sptRoot, "BepInEx", "plugins", "EmptyRemnant", "Nested")
	if err := os.MkdirAll(emptyRemnant, 0o755); err != nil {
		t.Fatal(err)
	}

	approvedBytes := []byte("approved-dll")
	manifest := ManifestDocument{
		SchemaVersion: 1,
		StrictPruning: true,
		Mods: map[string]ManifestMod{
			"approved": {
				Name: "Approved",
				Tier: "enforced",
				Files: []ManifestFile{
					{RelativePath: "BepInEx/plugins/Approved/Approved.dll", Sha256: sha256Hex(approvedBytes), Size: int64(len(approvedBytes)), Side: "client"},
				},
			},
		},
	}

	ts := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Path == "/ebifetch/api/manifest" {
			_ = json.NewEncoder(w).Encode(manifest)
			return
		}
		_, _ = w.Write(approvedBytes)
	}))
	defer ts.Close()

	store := NewStateStore(sptRoot)
	engine := NewSyncEngine(sptRoot, store, ts.Client())
	res, err := engine.Sync(context.Background(), ClientPrefs{ServerUrl: ts.URL}, nil)
	if err != nil {
		t.Fatalf("strict sync: %v", err)
	}
	if res.Added != 1 || res.Removed != 3 {
		t.Fatalf("expected added=1 removed=3, got %+v", res)
	}
	for _, gone := range []string{rogueInApproved, looseCheat, unmanagedFile, filepath.Join(sptRoot, "BepInEx", "plugins", "EmptyRemnant")} {
		if _, err := os.Stat(gone); !os.IsNotExist(err) {
			t.Errorf("expected %s to be pruned", gone)
		}
	}
	for _, kept := range []string{sptCore, sptPrepatch, selfDll, runtimeJson} {
		if _, err := os.Stat(kept); err != nil {
			t.Errorf("expected %s to be preserved: %v", kept, err)
		}
	}
}

func TestLauncherDefaultsAndUploadLogsEndpoint(t *testing.T) {
	base := t.TempDir()
	sptRoot := filepath.Join(base, "SPT")
	prefixDir := filepath.Join(base, "SPT-Prefix")

	// Write LauncherSettings.json with remote server (no scheme), PreferredProfile, and LinuxSettings.PrefixPath.
	launcherDir := filepath.Join(sptRoot, "SPT_Runtime", "user", "Launcher")
	if err := os.MkdirAll(launcherDir, 0o755); err != nil {
		t.Fatal(err)
	}
	launcherJSON := `{
		"Servers": [{ "Name": "ExampleSPT", "IpAddress": "spt.example.com:6969", "ServerId": "1788241029" }],
		"PreferredProfile": { "ServerId": "1788241029", "ProfileId": "670000000000000000000001" },
		"LinuxSettings": { "PrefixPath": ` + func() string { b, _ := json.Marshal(prefixDir); return string(b) }() + ` }
	}`
	if err := os.WriteFile(filepath.Join(launcherDir, "LauncherSettings.json"), []byte(launcherJSON), 0o644); err != nil {
		t.Fatal(err)
	}

	defaults := ReadLauncherDefaults(sptRoot)
	if defaults.ServerUrl != "https://spt.example.com:6969" {
		t.Fatalf("unexpected ServerUrl: %q", defaults.ServerUrl)
	}
	if defaults.ProfileId != "670000000000000000000001" {
		t.Fatalf("unexpected ProfileId: %q", defaults.ProfileId)
	}
	if defaults.PrefixPath != prefixDir {
		t.Fatalf("unexpected PrefixPath: %q", defaults.PrefixPath)
	}

	// Create BepInEx/LogOutput.log and Player.log + Player-prev.log inside the Wine prefix.
	bepDir := filepath.Join(sptRoot, "BepInEx")
	if err := os.MkdirAll(bepDir, 0o755); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(bepDir, "LogOutput.log"), []byte("full-session-bepinex-log"), 0o644); err != nil {
		t.Fatal(err)
	}
	playerDir := filepath.Join(prefixDir, "drive_c", "users", "steamuser", "AppData", "LocalLow", "Battlestate Games", "EscapeFromTarkov")
	if err := os.MkdirAll(playerDir, 0o755); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(playerDir, "Player.log"), []byte("unity-log"), 0o644); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(playerDir, "Player-prev.log"), []byte("unity-crash-log"), 0o644); err != nil {
		t.Fatal(err)
	}

	var gotPath string
	var gotToken string
	var gotFiles []string
	ts := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		gotPath = r.URL.Path
		gotToken = r.Header.Get("X-EbiFetch-Token")
		mr, err := r.MultipartReader()
		if err != nil {
			http.Error(w, err.Error(), http.StatusBadRequest)
			return
		}
		for {
			part, err := mr.NextPart()
			if err != nil {
				break
			}
			gotFiles = append(gotFiles, part.FileName())
			_ = part.Close()
		}
		w.WriteHeader(http.StatusOK)
	}))
	defer ts.Close()

	store := NewStateStore(sptRoot)
	engine := NewSyncEngine(sptRoot, store, ts.Client())
	app := &AppServer{sptRoot: sptRoot, store: store, engine: engine}
	handler := app.Routes()

	stateRec := httptest.NewRecorder()
	handler.ServeHTTP(stateRec, httptest.NewRequest(http.MethodGet, "http://127.0.0.1:8765/api/state", nil))
	if stateRec.Code != http.StatusOK {
		t.Fatalf("GET /api/state status=%d body=%s", stateRec.Code, stateRec.Body.String())
	}
	csrfToken := stateRec.Header().Get(csrfHeaderName)
	if csrfToken == "" {
		t.Fatalf("expected non-empty %s header on /api/state", csrfHeaderName)
	}

	reqBody, _ := json.Marshal(ClientPrefs{
		ServerUrl:   ts.URL,
		ProfileId:   defaults.ProfileId,
		UploadToken: "shared-upload-secret",
	})
	uploadReq := httptest.NewRequest(http.MethodPost, "http://127.0.0.1:8765/api/upload-logs", bytes.NewReader(reqBody))
	uploadReq.Header.Set(csrfHeaderName, csrfToken)
	rec := httptest.NewRecorder()
	handler.ServeHTTP(rec, uploadReq)
	if rec.Code != http.StatusOK {
		t.Fatalf("POST /api/upload-logs status=%d body=%s", rec.Code, rec.Body.String())
	}
	if gotPath != "/ebifetch/api/logs/670000000000000000000001" {
		t.Fatalf("unexpected upload path: %q", gotPath)
	}
	if gotToken != "shared-upload-secret" {
		t.Fatalf("expected X-EbiFetch-Token header to be forwarded, got %q", gotToken)
	}
	if saved, err := store.LoadPrefs(); err != nil || saved.UploadToken != "shared-upload-secret" {
		t.Fatalf("expected uploadToken persisted in prefs, got %+v err=%v", saved, err)
	}
	if len(gotFiles) != 3 {
		t.Fatalf("expected 3 uploaded logs (LogOutput, Player, Player-prev), got %v", gotFiles)
	}
}

func TestSyncEngine_HeadlessAutoDetectSyncsOnlyHeadlessEnforced(t *testing.T) {
	sptRoot := t.TempDir()
	fikaPath := filepath.Join(sptRoot, "BepInEx", "plugins", "Fika", "Fika.Headless.dll")
	fikaCorePath := filepath.Join(sptRoot, "BepInEx", "plugins", "Fika", "Fika.Core.dll")
	if err := os.MkdirAll(filepath.Dir(fikaPath), 0o755); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(fikaPath, []byte("fika-headless"), 0o644); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(fikaCorePath, []byte("fika-core"), 0o644); err != nil {
		t.Fatal(err)
	}

	shared := []byte("shared-sain")
	uiOnly := []byte("ui-only")
	files := map[string][]byte{
		"BepInEx/plugins/SAIN/SAIN.dll": shared,
		"BepInEx/plugins/UIFixes.dll":   uiOnly,
	}
	manifest := ManifestDocument{
		SchemaVersion: 1,
		StrictPruning: true,
		Mods: map[string]ManifestMod{
			"sain": {
				Name:           "SAIN",
				Tier:           "enforced",
				SyncToHeadless: true,
				Files:          []ManifestFile{{RelativePath: "BepInEx/plugins/SAIN/SAIN.dll", Sha256: sha256Hex(shared), Size: int64(len(shared)), Side: "client"}},
			},
			"uifixes": {
				Name:           "UI Fixes",
				Tier:           "enforced",
				SyncToHeadless: false,
				Files:          []ManifestFile{{RelativePath: "BepInEx/plugins/UIFixes.dll", Sha256: sha256Hex(uiOnly), Size: int64(len(uiOnly)), Side: "client"}},
			},
		},
	}

	ts := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Path == "/ebifetch/api/manifest" {
			_ = json.NewEncoder(w).Encode(manifest)
			return
		}
		rel := strings.TrimPrefix(r.URL.Path, "/ebifetch/api/files/")
		_, _ = w.Write(files[rel])
	}))
	defer ts.Close()

	store := NewStateStore(sptRoot)
	engine := NewSyncEngine(sptRoot, store, ts.Client())
	if !engine.isHeadless {
		t.Fatalf("expected DetectHeadless to be true")
	}
	res, err := engine.Sync(context.Background(), ClientPrefs{ServerUrl: ts.URL}, nil)
	if err != nil {
		t.Fatalf("headless sync: %v", err)
	}
	if res.Added != 1 {
		t.Fatalf("expected 1 added file on headless, got %+v", res)
	}
	if _, err := os.Stat(filepath.Join(sptRoot, "BepInEx", "plugins", "SAIN", "SAIN.dll")); err != nil {
		t.Fatalf("expected SAIN.dll on headless: %v", err)
	}
	if _, err := os.Stat(filepath.Join(sptRoot, "BepInEx", "plugins", "UIFixes.dll")); !os.IsNotExist(err) {
		t.Fatalf("expected UIFixes.dll to be skipped on headless")
	}
	if _, err := os.Stat(fikaPath); err != nil {
		t.Fatalf("expected Fika.Headless.dll to be protected: %v", err)
	}
	if _, err := os.Stat(fikaCorePath); err != nil {
		t.Fatalf("expected Fika.Core.dll to be protected on headless: %v", err)
	}
}

func TestSyncEngine_SyncServerModsToClientsToggle(t *testing.T) {
	sptRoot := t.TempDir()
	srvBytes := []byte("srv-mod-bytes")
	manifest := ManifestDocument{
		SchemaVersion:           1,
		SyncServerModsToClients: true,
		Mods: map[string]ManifestMod{
			"srv": {
				Name: "Srv Mod",
				Tier: "enforced",
				Files: []ManifestFile{
					{RelativePath: "SPT_Runtime/user/mods/SrvMod/Srv.dll", Sha256: sha256Hex(srvBytes), Size: int64(len(srvBytes)), Side: "server"},
				},
			},
		},
	}

	ts := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Path == "/ebifetch/api/manifest" {
			_ = json.NewEncoder(w).Encode(manifest)
			return
		}
		_, _ = w.Write(srvBytes)
	}))
	defer ts.Close()

	store := NewStateStore(sptRoot)
	engine := NewSyncEngine(sptRoot, store, ts.Client())

	r1, err := engine.Sync(context.Background(), ClientPrefs{ServerUrl: ts.URL}, nil)
	if err != nil || r1.Added != 1 {
		t.Fatalf("expected added=1, got res=%+v err=%v", r1, err)
	}
	target := filepath.Join(sptRoot, "SPT_Runtime", "user", "mods", "SrvMod", "Srv.dll")
	if _, err := os.Stat(target); err != nil {
		t.Fatalf("expected synced server mod at %s: %v", target, err)
	}

	manifest.SyncServerModsToClients = false
	r2, err := engine.Sync(context.Background(), ClientPrefs{ServerUrl: ts.URL}, nil)
	if err != nil || r2.Removed != 1 {
		t.Fatalf("expected removed=1 on disable, got res=%+v err=%v", r2, err)
	}
	if _, err := os.Stat(target); !os.IsNotExist(err) {
		t.Fatalf("expected %s to be removed when toggle disabled", target)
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

func TestSyncEngine_EscapeFromTarkovDataLedgerOnlyPreservesVanilla(t *testing.T) {
	sptRoot := t.TempDir()
	vanillaDir := filepath.Join(sptRoot, "EscapeFromTarkov_Data", "Managed")
	if err := os.MkdirAll(vanillaDir, 0o755); err != nil {
		t.Fatal(err)
	}
	vanillaFile := filepath.Join(vanillaDir, "Assembly-CSharp.dll")
	if err := os.WriteFile(vanillaFile, []byte("vanilla-eft"), 0o644); err != nil {
		t.Fatal(err)
	}

	vecBytes := []byte("vector-graphics")
	bundleBytes := []byte("custom-bundle")
	files := map[string][]byte{
		"EscapeFromTarkov_Data/Managed/Unity.VectorGraphics.dll":      vecBytes,
		"EscapeFromTarkov_Data/StreamingAssets/CustomPack/map.bundle": bundleBytes,
	}

	manifest := ManifestDocument{
		SchemaVersion: 1,
		StrictPruning: true,
		Mods: map[string]ManifestMod{
			"dynamic-maps": {
				Name: "Dynamic Maps",
				Tier: "enforced",
				Files: []ManifestFile{
					{RelativePath: "EscapeFromTarkov_Data/Managed/Unity.VectorGraphics.dll", Sha256: sha256Hex(vecBytes), Size: int64(len(vecBytes)), Side: "client"},
					{RelativePath: "EscapeFromTarkov_Data/StreamingAssets/CustomPack/map.bundle", Sha256: sha256Hex(bundleBytes), Size: int64(len(bundleBytes)), Side: "client"},
				},
			},
		},
	}

	ts := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Path == "/ebifetch/api/manifest" {
			_ = json.NewEncoder(w).Encode(manifest)
			return
		}
		rel := strings.TrimPrefix(r.URL.Path, "/ebifetch/api/files/")
		if b, ok := files[rel]; ok {
			_, _ = w.Write(b)
			return
		}
		http.NotFound(w, r)
	}))
	defer ts.Close()

	store := NewStateStore(sptRoot)
	engine := NewSyncEngine(sptRoot, store, ts.Client())

	r1, err := engine.Sync(context.Background(), ClientPrefs{ServerUrl: ts.URL}, nil)
	if err != nil || r1.Added != 2 || r1.Removed != 0 {
		t.Fatalf("expected added=2 removed=0, got res=%+v err=%v", r1, err)
	}
	modDll := filepath.Join(vanillaDir, "Unity.VectorGraphics.dll")
	modBundle := filepath.Join(sptRoot, "EscapeFromTarkov_Data", "StreamingAssets", "CustomPack", "map.bundle")
	if _, err := os.Stat(modDll); err != nil {
		t.Fatalf("expected %s to exist: %v", modDll, err)
	}
	if _, err := os.Stat(modBundle); err != nil {
		t.Fatalf("expected %s to exist: %v", modBundle, err)
	}
	if _, err := os.Stat(vanillaFile); err != nil {
		t.Fatalf("vanilla file must survive strictPruning: %v", err)
	}

	manifest.Mods = map[string]ManifestMod{}
	r2, err := engine.Sync(context.Background(), ClientPrefs{ServerUrl: ts.URL}, nil)
	if err != nil || r2.Removed != 2 {
		t.Fatalf("expected removed=2, got res=%+v err=%v", r2, err)
	}
	if _, err := os.Stat(modDll); !os.IsNotExist(err) {
		t.Fatalf("expected mod dll removed")
	}
	if _, err := os.Stat(modBundle); !os.IsNotExist(err) {
		t.Fatalf("expected mod bundle removed")
	}
	if _, err := os.Stat(vanillaFile); err != nil {
		t.Fatalf("vanilla file must survive mod uninstall: %v", err)
	}
	if _, err := os.Stat(filepath.Join(sptRoot, "EscapeFromTarkov_Data", "StreamingAssets")); err != nil {
		t.Fatalf("StreamingAssets dir must not be pruned: %v", err)
	}
}

func TestAppServer_BlocksDNSRebindingAndCrossOriginCSRF(t *testing.T) {
	sptRoot := t.TempDir()
	store := NewStateStore(sptRoot)
	engine := NewSyncEngine(sptRoot, store, http.DefaultClient)
	app := &AppServer{sptRoot: sptRoot, store: store, engine: engine}
	handler := app.Routes()

	// 1. Non-loopback Host header (DNS rebinding) -> 403
	rebindRec := httptest.NewRecorder()
	handler.ServeHTTP(rebindRec, httptest.NewRequest(http.MethodGet, "http://evil.example:8765/api/state", nil))
	if rebindRec.Code != http.StatusForbidden {
		t.Fatalf("expected 403 for non-loopback Host, got %d", rebindRec.Code)
	}

	// 2. Valid loopback GET /api/state returns per-session CSRF token
	stateRec := httptest.NewRecorder()
	handler.ServeHTTP(stateRec, httptest.NewRequest(http.MethodGet, "http://127.0.0.1:8765/api/state", nil))
	if stateRec.Code != http.StatusOK {
		t.Fatalf("expected 200 on loopback GET /api/state, got %d", stateRec.Code)
	}
	var st StateResponse
	if err := json.Unmarshal(stateRec.Body.Bytes(), &st); err != nil || st.CSRFToken == "" {
		t.Fatalf("expected csrfToken in StateResponse, got %+v err=%v", st, err)
	}

	body := []byte(`{"serverUrl":"https://127.0.0.1:6969"}`)

	// 3. POST without CSRF token -> 403
	noCsrfRec := httptest.NewRecorder()
	handler.ServeHTTP(noCsrfRec, httptest.NewRequest(http.MethodPost, "http://127.0.0.1:8765/api/prefs", bytes.NewReader(body)))
	if noCsrfRec.Code != http.StatusForbidden {
		t.Fatalf("expected 403 without CSRF token, got %d", noCsrfRec.Code)
	}

	// 4. POST with valid CSRF token but cross-origin Origin header -> 403
	crossOriginReq := httptest.NewRequest(http.MethodPost, "http://127.0.0.1:8765/api/prefs", bytes.NewReader(body))
	crossOriginReq.Header.Set(csrfHeaderName, st.CSRFToken)
	crossOriginReq.Header.Set("Origin", "https://attacker.example")
	crossOriginRec := httptest.NewRecorder()
	handler.ServeHTTP(crossOriginRec, crossOriginReq)
	if crossOriginRec.Code != http.StatusForbidden {
		t.Fatalf("expected 403 for cross-origin Origin header, got %d", crossOriginRec.Code)
	}

	// 5. POST with valid loopback Host, same-origin Origin, and CSRF token -> 200
	okReq := httptest.NewRequest(http.MethodPost, "http://localhost:8765/api/prefs", bytes.NewReader(body))
	okReq.Header.Set(csrfHeaderName, st.CSRFToken)
	okReq.Header.Set("Origin", "http://localhost:8765")
	okReq.Header.Set("Sec-Fetch-Site", "same-origin")
	okRec := httptest.NewRecorder()
	handler.ServeHTTP(okRec, okReq)
	if okRec.Code != http.StatusOK {
		t.Fatalf("expected 200 with valid CSRF + loopback Origin, got %d body=%s", okRec.Code, okRec.Body.String())
	}

	// 6. NTFS Alternate Data Stream paths rejected by allowlist
	if isAllowedClientRelPath("BepInEx/plugins/Mod.dll:evil", true) {
		t.Fatalf("expected NTFS ADS path to be rejected")
	}
}

func TestSyncEngine_ReportsStatusWithMatchingFingerprint(t *testing.T) {
	sptRoot := t.TempDir()
	dllBytes := []byte("core-dll-v1")
	manifest := ManifestDocument{
		SchemaVersion: 1,
		Mods: map[string]ManifestMod{
			"core": {
				Name: "Core",
				Tier: "enforced",
				Files: []ManifestFile{
					{RelativePath: "BepInEx/plugins/CoreMod.dll", Sha256: sha256Hex(dllBytes), Size: int64(len(dllBytes)), Side: "client"},
				},
			},
		},
	}

	var gotStatusPath string
	var gotStatus ClientStatusReportPayload
	ts := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		switch {
		case r.URL.Path == "/ebifetch/api/manifest":
			_ = json.NewEncoder(w).Encode(manifest)
		case strings.HasPrefix(r.URL.Path, "/ebifetch/api/files/"):
			_, _ = w.Write(dllBytes)
		case strings.HasPrefix(r.URL.Path, "/ebifetch/api/status/"):
			gotStatusPath = r.URL.Path
			_ = json.NewDecoder(r.Body).Decode(&gotStatus)
			w.WriteHeader(http.StatusOK)
		default:
			http.NotFound(w, r)
		}
	}))
	defer ts.Close()

	store := NewStateStore(sptRoot)
	engine := NewSyncEngine(sptRoot, store, ts.Client())
	app := &AppServer{sptRoot: sptRoot, store: store, engine: engine}
	handler := app.Routes()

	body, _ := json.Marshal(ClientPrefs{
		ServerUrl: ts.URL,
		ProfileId: "670000000000000000000001",
	})
	req := httptest.NewRequest(http.MethodPost, "http://127.0.0.1:8765/api/sync", bytes.NewReader(body))
	req.Header.Set(csrfHeaderName, app.ensureCSRFToken())
	rec := httptest.NewRecorder()
	handler.ServeHTTP(rec, req)
	if rec.Code != http.StatusOK {
		t.Fatalf("POST /api/sync status=%d body=%s", rec.Code, rec.Body.String())
	}
	if gotStatusPath != "/ebifetch/api/status/670000000000000000000001" {
		t.Fatalf("expected status POST, got %q", gotStatusPath)
	}
	if gotStatus.ClientType != "preflight" || gotStatus.Outcome != "compliant" || len(gotStatus.SyncFingerprint) != 64 {
		t.Fatalf("unexpected status payload: %+v", gotStatus)
	}
}

func TestSyncEngine_SelfUpdatesExistingHelperOnly(t *testing.T) {
	sptRoot := t.TempDir()
	localLinux := filepath.Join(sptRoot, "ebifetch-ui")
	localWin := filepath.Join(sptRoot, "ebifetch-ui.exe")
	if err := os.WriteFile(localLinux, []byte("old-linux"), 0o755); err != nil {
		t.Fatal(err)
	}

	newLinux := []byte("new-linux-v1.2.0")
	newWin := []byte("new-win-v1.2.0")
	manifest := ManifestDocument{
		SchemaVersion: 1,
		ClientHelpers: []ClientHelperFile{
			{RelativePath: "ebifetch-ui", Sha256: sha256Hex(newLinux), Size: int64(len(newLinux))},
			{RelativePath: "ebifetch-ui.exe", Sha256: sha256Hex(newWin), Size: int64(len(newWin))},
		},
		Mods: map[string]ManifestMod{},
	}

	ts := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		switch r.URL.Path {
		case "/ebifetch/api/manifest":
			_ = json.NewEncoder(w).Encode(manifest)
		case "/ebifetch/api/files/ebifetch-ui":
			_, _ = w.Write(newLinux)
		case "/ebifetch/api/files/ebifetch-ui.exe":
			_, _ = w.Write(newWin)
		default:
			http.NotFound(w, r)
		}
	}))
	defer ts.Close()

	store := NewStateStore(sptRoot)
	engine := NewSyncEngine(sptRoot, store, ts.Client())
	res, err := engine.Sync(context.Background(), ClientPrefs{ServerUrl: ts.URL}, nil)
	if err != nil {
		t.Fatalf("sync: %v", err)
	}
	if res.Updated != 1 {
		t.Fatalf("expected Updated=1, got %+v", res)
	}
	got, err := os.ReadFile(localLinux)
	if err != nil || string(got) != string(newLinux) {
		t.Fatalf("expected updated ebifetch-ui, got %q err=%v", string(got), err)
	}
	if _, err := os.Stat(localWin); !os.IsNotExist(err) {
		t.Fatalf("must not drop ebifetch-ui.exe when not already present")
	}
}

func TestUploadLogs_CapsOversizedLogsUnderTwoMiBBudget(t *testing.T) {
	sptRoot := t.TempDir()
	bepDir := filepath.Join(sptRoot, "BepInEx")
	if err := os.MkdirAll(bepDir, 0o755); err != nil {
		t.Fatal(err)
	}

	// Deterministic pseudo-random 3 MiB payload (incompressible) so shrinking logic must engage.
	noisy := make([]byte, 3*1024*1024)
	var state uint32 = 0x12345678
	for i := range noisy {
		state ^= state << 13
		state ^= state >> 17
		state ^= state << 5
		noisy[i] = byte(state)
	}
	if err := os.WriteFile(filepath.Join(bepDir, "LogOutput.log"), noisy, 0o644); err != nil {
		t.Fatal(err)
	}

	var receivedBytes int
	ts := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		body, _ := io.ReadAll(r.Body)
		receivedBytes = len(body)
		w.WriteHeader(http.StatusOK)
	}))
	defer ts.Close()

	store := NewStateStore(sptRoot)
	engine := NewSyncEngine(sptRoot, store, ts.Client())
	uploaded, err := engine.UploadLogs(context.Background(), ClientPrefs{
		ServerUrl: ts.URL,
		ProfileId: "670000000000000000000001",
	}, "")
	if err != nil {
		t.Fatalf("UploadLogs: %v", err)
	}
	if len(uploaded) != 1 || uploaded[0] != "LogOutput.log.gz" {
		t.Fatalf("expected [LogOutput.log.gz], got %v", uploaded)
	}
	if receivedBytes == 0 || receivedBytes >= 2*1024*1024 {
		t.Fatalf("expected compressed multipart upload < 2 MiB, got %d bytes", receivedBytes)
	}
}

func TestSyncEngine_FailedRemovalRetainsEntryInLedger(t *testing.T) {
	if os.Geteuid() == 0 {
		t.Skip("chmod 0555 does not block root deletes")
	}

	sptRoot := t.TempDir()
	lockedDir := filepath.Join(sptRoot, "BepInEx", "plugins", "LockedMod")
	if err := os.MkdirAll(lockedDir, 0o755); err != nil {
		t.Fatal(err)
	}
	lockedFile := filepath.Join(lockedDir, "LockedMod.dll")
	if err := os.WriteFile(lockedFile, []byte("dll-bytes"), 0o644); err != nil {
		t.Fatal(err)
	}

	store := NewStateStore(sptRoot)
	if err := store.saveOwnership(ClientLedger{InstalledHashes: map[string]string{"bepinex/plugins/lockedmod/lockedmod.dll": sha256Hex([]byte("dll-bytes"))}}, []string{"BepInEx/plugins/LockedMod/LockedMod.dll"}); err != nil {
		t.Fatal(err)
	}

	// Make parent directory read-only so both os.Remove and os.Rename fail.
	if err := os.Chmod(lockedDir, 0o555); err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { _ = os.Chmod(lockedDir, 0o755) })

	ts := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		_ = json.NewEncoder(w).Encode(ManifestDocument{SchemaVersion: 1, Mods: map[string]ManifestMod{}})
	}))
	defer ts.Close()

	engine := NewSyncEngine(sptRoot, store, ts.Client())
	res, err := engine.Sync(context.Background(), ClientPrefs{ServerUrl: ts.URL}, nil)
	if err != nil {
		t.Fatalf("sync: %v", err)
	}
	if res.Removed != 0 {
		t.Fatalf("expected Removed=0 when deletion is blocked, got %+v", res)
	}
	ledger, err := store.LoadLedger()
	if err != nil {
		t.Fatal(err)
	}
	if len(ledger.ManagedFiles) != 1 || ledger.ManagedFiles[0] != "BepInEx/plugins/LockedMod/LockedMod.dll" {
		t.Fatalf("expected undeletable file to remain in ledger, got %v", ledger.ManagedFiles)
	}
}

func TestSyncEngine_BacksUpRemovedFiles_SendsProfileCookie_AndProtectsSpt5Prepatcher(t *testing.T) {
	sptRoot := t.TempDir()
	prepatch5 := filepath.Join(sptRoot, "BepInEx", "patchers", "sptushonka-prepatch.dll")
	if err := os.MkdirAll(filepath.Dir(prepatch5), 0o755); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(prepatch5, []byte("spt5-prepatch"), 0o644); err != nil {
		t.Fatal(err)
	}

	unmanaged := filepath.Join(sptRoot, "BepInEx", "plugins", "OldMod", "OldMod.dll")
	if err := os.MkdirAll(filepath.Dir(unmanaged), 0o755); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(unmanaged, []byte("old-mod-bytes"), 0o644); err != nil {
		t.Fatal(err)
	}

	// Pre-seed 5 older backup directories to verify rolling 5-run cap
	store := NewStateStore(sptRoot)
	backupsRoot := filepath.Join(store.configDir, backupsDirName)
	for i := 1; i <= 5; i++ {
		if err := os.MkdirAll(filepath.Join(backupsRoot, "20250101-00000"+string(rune('0'+i))+"-000"), 0o755); err != nil {
			t.Fatal(err)
		}
	}

	var gotCookie string
	ts := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if c, err := r.Cookie("PHPSESSID"); err == nil {
			gotCookie = c.Value
		} else {
			w.WriteHeader(http.StatusUnauthorized)
			return
		}
		_ = json.NewEncoder(w).Encode(ManifestDocument{SchemaVersion: 1, StrictPruning: true, Mods: map[string]ManifestMod{}})
	}))
	defer ts.Close()

	engine := NewSyncEngine(sptRoot, store, ts.Client())

	// Missing profile ID -> 401
	if _, err := engine.Sync(context.Background(), ClientPrefs{ServerUrl: ts.URL}, nil); err == nil {
		t.Fatalf("expected error when server returns 401")
	}

	// Valid profile ID -> succeeds, backs up removed file, keeps sptushonka-prepatch.dll, prunes to 5 backup runs
	res, err := engine.Sync(context.Background(), ClientPrefs{ServerUrl: ts.URL, ProfileId: "670000000000000000000001"}, nil)
	if err != nil {
		t.Fatalf("sync with profile cookie: %v", err)
	}
	if gotCookie != "670000000000000000000001" {
		t.Fatalf("expected PHPSESSID cookie, got %q", gotCookie)
	}
	if res.Removed != 1 {
		t.Fatalf("expected Removed=1, got %+v", res)
	}
	if _, err := os.Stat(prepatch5); err != nil {
		t.Fatalf("sptushonka-prepatch.dll must be protected: %v", err)
	}
	if _, err := os.Stat(unmanaged); !os.IsNotExist(err) {
		t.Fatalf("expected unmanaged mod removed")
	}

	entries, err := os.ReadDir(backupsRoot)
	if err != nil {
		t.Fatalf("read backups dir: %v", err)
	}
	if len(entries) != 5 {
		t.Fatalf("expected 5 rolling backup dirs, got %d", len(entries))
	}
	newest := filepath.Join(backupsRoot, entries[len(entries)-1].Name(), "BepInEx", "plugins", "OldMod", "OldMod.dll")
	data, err := os.ReadFile(newest)
	if err != nil {
		t.Fatalf("expected backed up file at %s: %v", newest, err)
	}
	if string(data) != "old-mod-bytes" {
		t.Fatalf("unexpected backup content %q", string(data))
	}
}
