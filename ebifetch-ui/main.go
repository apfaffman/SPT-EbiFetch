package main

import (
	"context"
	"crypto/rand"
	"crypto/subtle"
	"embed"
	"encoding/hex"
	"encoding/json"
	"flag"
	"fmt"
	"io/fs"
	"log"
	"net"
	"net/http"
	"net/url"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"sort"
	"strings"
	"sync"
)

//go:embed web/*
var webFS embed.FS

const csrfHeaderName = "X-EbiFetch-CSRF"

type AppServer struct {
	sptRoot   string
	store     *StateStore
	engine    *SyncEngine
	syncMu    sync.Mutex
	csrfMu    sync.Mutex
	csrfToken string
}

type ModView struct {
	ID              string `json:"id"`
	Name            string `json:"name"`
	Tier            string `json:"tier"`
	Version         string `json:"version"`
	ForgeURL        string `json:"forgeUrl,omitempty"`
	Description     string `json:"description"`
	ConfigPolicy    string `json:"configPolicy"`
	ClientFiles     int    `json:"clientFiles"`
	ClientBytes     int64  `json:"clientBytes"`
	Enabled         bool   `json:"enabled"`
	ManagedOnDisk   bool   `json:"managedOnDisk"`
	InstalledOnDisk bool   `json:"installedOnDisk"`
}

type StateResponse struct {
	SptRoot       string          `json:"sptRoot"`
	CSRFToken     string          `json:"csrfToken"`
	Prefs         ClientPrefs     `json:"prefs"`
	SptUpdate     SptUpdateStatus `json:"sptUpdate"`
	EnforcedMods  []ModView       `json:"enforcedMods"`
	OptionalMods  []ModView       `json:"optionalMods"`
	ManifestError string          `json:"manifestError,omitempty"`
}

func main() {
	rootFlag := flag.String("root", "", "Path to SPT root directory (auto-detected if omitted)")
	portFlag := flag.Int("port", 0, "Localhost port to listen on (0 = auto free port)")
	noBrowser := flag.Bool("no-browser", false, "Do not automatically open the browser")
	strictTLS := flag.Bool("strict-tls", false, "Verify server TLS certificates instead of accepting SPT's self-signed cert")
	headlessFlag := flag.Bool("headless", false, "Sync as a Fika headless host (auto-detected if Fika.Headless.dll is present)")
	flag.Parse()

	sptRoot := resolveSPTRoot(*rootFlag)
	store := NewStateStore(sptRoot)
	engine := NewSyncEngine(sptRoot, store, NewSPTHTTPClient(*strictTLS))
	if *headlessFlag {
		engine.isHeadless = true
	}
	app := &AppServer{sptRoot: sptRoot, store: store, engine: engine}

	addr := fmt.Sprintf("127.0.0.1:%d", *portFlag)
	ln, err := net.Listen("tcp", addr)
	if err != nil {
		log.Fatalf("ebifetch-ui: failed to listen on %s: %v", addr, err)
	}

	url := "http://" + ln.Addr().String()
	log.Printf("ebifetch-ui listening at %s (SPT root: %s)", url, sptRoot)

	if !*noBrowser {
		go openBrowser(url)
	}

	if err := http.Serve(ln, app.Routes()); err != nil {
		log.Fatalf("ebifetch-ui server error: %v", err)
	}
}

func (a *AppServer) ensureCSRFToken() string {
	a.csrfMu.Lock()
	defer a.csrfMu.Unlock()
	if a.csrfToken == "" {
		buf := make([]byte, 16)
		if _, err := rand.Read(buf); err != nil {
			panic(fmt.Errorf("failed to generate CSRF token: %w", err))
		}
		a.csrfToken = hex.EncodeToString(buf)
	}
	return a.csrfToken
}

func isLoopbackHost(hostport string) bool {
	h := strings.TrimSpace(hostport)
	if h == "" {
		return false
	}
	if host, _, err := net.SplitHostPort(h); err == nil {
		h = host
	}
	h = strings.Trim(h, "[]")
	return strings.EqualFold(h, "localhost") || h == "127.0.0.1" || h == "::1"
}

func (a *AppServer) securityMiddleware(next http.Handler) http.Handler {
	return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		// Reject DNS-rebinding requests with non-loopback Host headers.
		if !isLoopbackHost(r.Host) {
			writeJSON(w, http.StatusForbidden, map[string]string{"error": "forbidden host header"})
			return
		}

		// Protect all state-changing endpoints against cross-origin CSRF.
		if r.Method != http.MethodGet && r.Method != http.MethodHead && r.Method != http.MethodOptions {
			if origin := strings.TrimSpace(r.Header.Get("Origin")); origin != "" {
				u, err := url.Parse(origin)
				if err != nil || !isLoopbackHost(u.Host) {
					writeJSON(w, http.StatusForbidden, map[string]string{"error": "cross-origin request blocked"})
					return
				}
			}
			if sfs := strings.TrimSpace(r.Header.Get("Sec-Fetch-Site")); sfs != "" &&
				!strings.EqualFold(sfs, "same-origin") && !strings.EqualFold(sfs, "none") {
				writeJSON(w, http.StatusForbidden, map[string]string{"error": "cross-site request blocked"})
				return
			}

			expected := a.ensureCSRFToken()
			provided := strings.TrimSpace(r.Header.Get(csrfHeaderName))
			if subtle.ConstantTimeCompare([]byte(provided), []byte(expected)) != 1 {
				writeJSON(w, http.StatusForbidden, map[string]string{"error": "missing or invalid CSRF token"})
				return
			}
		}

		next.ServeHTTP(w, r)
	})
}

func (a *AppServer) Routes() http.Handler {
	_ = a.ensureCSRFToken()
	mux := http.NewServeMux()
	mux.HandleFunc("/api/state", a.handleState)
	mux.HandleFunc("/api/prefs", a.handleSavePrefs)
	mux.HandleFunc("/api/sync", a.handleSync)
	mux.HandleFunc("/api/update-spt", a.handleUpdateSPT)
	mux.HandleFunc("/api/upload-logs", a.handleUploadLogs)

	sub, err := fs.Sub(webFS, "web")
	if err != nil {
		panic(err)
	}
	mux.Handle("/", http.FileServer(http.FS(sub)))
	return a.securityMiddleware(mux)
}

func (a *AppServer) handleState(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodGet {
		http.Error(w, "method not allowed", http.StatusMethodNotAllowed)
		return
	}

	prefs, err := a.store.LoadPrefs()
	if err != nil {
		writeJSON(w, http.StatusInternalServerError, map[string]string{"error": err.Error()})
		return
	}

	// Auto-populate missing serverUrl / profileId from SPT's LauncherSettings.json.
	defaults := ReadLauncherDefaults(a.sptRoot)
	learned := false
	if prefs.ServerUrl == "" && defaults.ServerUrl != "" {
		prefs.ServerUrl = defaults.ServerUrl
		learned = true
	}
	if prefs.ProfileId == "" && defaults.ProfileId != "" {
		prefs.ProfileId = defaults.ProfileId
		learned = true
	}
	if learned {
		_ = a.store.SavePrefs(prefs)
	}

	if override := strings.TrimSpace(r.URL.Query().Get("serverUrl")); override != "" {
		prefs.ServerUrl = normalizeServerURL(override)
	}

	csrf := a.ensureCSRFToken()
	w.Header().Set(csrfHeaderName, csrf)

	localSpt := DetectLocalSPT(a.sptRoot)
	resp := StateResponse{
		SptRoot:      a.sptRoot,
		CSRFToken:    csrf,
		Prefs:        prefs,
		SptUpdate:    EvaluateSptUpdate(localSpt, nil, a.engine.sptDownloadPrefix),
		EnforcedMods: []ModView{},
		OptionalMods: []ModView{},
	}

	if prefs.ServerUrl != "" {
		if health, hErr := a.engine.FetchServerHealth(r.Context(), prefs.ServerUrl); hErr == nil {
			resp.SptUpdate = EvaluateSptUpdate(localSpt, &health, a.engine.sptDownloadPrefix)
		}
		manifest, err := a.engine.FetchManifestWithProfile(r.Context(), prefs.ServerUrl, prefs.ProfileId)
		if err != nil {
			resp.ManifestError = err.Error()
		} else {
			ledger, _ := a.store.LoadLedger()
			managedSet := make(map[string]struct{}, len(ledger.ManagedFiles))
			for _, f := range ledger.ManagedFiles {
				lower := strings.ToLower(f)
				if ledger.InstalledHashes[lower] != "" {
					managedSet[lower] = struct{}{}
				}
			}
			enabledSet := make(map[string]struct{}, len(prefs.EnabledOptionalMods))
			for _, id := range prefs.EnabledOptionalMods {
				enabledSet[strings.ToLower(id)] = struct{}{}
			}

			for modID, mod := range manifest.Mods {
				tier := strings.ToLower(strings.TrimSpace(mod.Tier))
				if a.engine.isHeadless {
					if !((tier == "enforced" && mod.SyncToHeadless) || tier == "headless") {
						continue
					}
					tier = "enforced"
				} else if tier != "enforced" && tier != "optional" {
					continue // legacy headless-only mods are ignored by regular clients
				}

				policy := strings.TrimSpace(mod.ConfigPolicy)
				if policy == "" {
					policy = "seed_if_missing"
				}
				var clientFiles int
				var clientBytes int64
				managed := false
				allInstalled := true
				for _, f := range mod.Files {
					sideAllowed := strings.EqualFold(f.Side, "client") ||
						(manifest.SyncServerModsToClients && strings.EqualFold(f.Side, "server"))
					if !sideAllowed {
						continue
					}
					norm := normalizeRelPath(f.RelativePath)
					if !isAllowedClientRelPath(norm, manifest.SyncServerModsToClients) {
						continue
					}
					clientFiles++
					clientBytes += f.Size
					lower := strings.ToLower(norm)
					if _, ok := managedSet[lower]; ok {
						managed = true
					}
					if allInstalled {
						fullPath, pathErr := a.engine.resolveSafePath(norm, manifest.SyncServerModsToClients)
						if pathErr != nil {
							allInstalled = false
						} else if info, statErr := os.Stat(fullPath); statErr != nil || info.IsDir() {
							allInstalled = false
						} else if !isSeedIfMissingConfig(DesiredFile{RelativePath: norm, ConfigPolicy: policy}) {
							if f.Size > 0 && info.Size() != f.Size {
								allInstalled = false
							} else if instHash := ledger.InstalledHashes[lower]; instHash != "" && f.Sha256 != "" && !strings.EqualFold(instHash, strings.TrimSpace(f.Sha256)) {
								allInstalled = false
							}
						}
					}
				}

				if clientFiles == 0 {
					continue // server-only mod with no client-syncable files
				}

				_, isEnabled := enabledSet[strings.ToLower(modID)]
				if tier == "enforced" {
					isEnabled = true
				}

				view := ModView{
					ID:              modID,
					Name:            mod.Name,
					Tier:            tier,
					Version:         mod.Version,
					ForgeURL:        mod.ForgeUrl,
					Description:     mod.Description,
					ConfigPolicy:    mod.ConfigPolicy,
					ClientFiles:     clientFiles,
					ClientBytes:     clientBytes,
					Enabled:         isEnabled,
					ManagedOnDisk:   managed,
					InstalledOnDisk: allInstalled,
				}
				if tier == "enforced" {
					resp.EnforcedMods = append(resp.EnforcedMods, view)
				} else {
					resp.OptionalMods = append(resp.OptionalMods, view)
				}
			}

			sortMods(resp.EnforcedMods)
			sortMods(resp.OptionalMods)
		}
	}

	writeJSON(w, http.StatusOK, resp)
}

func (a *AppServer) handleSavePrefs(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodPost {
		http.Error(w, "method not allowed", http.StatusMethodNotAllowed)
		return
	}

	var prefs ClientPrefs
	if err := json.NewDecoder(r.Body).Decode(&prefs); err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]string{"error": "invalid JSON body"})
		return
	}
	if err := a.store.SavePrefs(prefs); err != nil {
		writeJSON(w, http.StatusInternalServerError, map[string]string{"error": err.Error()})
		return
	}
	saved, _ := a.store.LoadPrefs()
	writeJSON(w, http.StatusOK, saved)
}

func (a *AppServer) handleSync(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodPost {
		http.Error(w, "method not allowed", http.StatusMethodNotAllowed)
		return
	}

	if !a.syncMu.TryLock() {
		writeJSON(w, http.StatusConflict, map[string]string{"error": "A sync is already running."})
		return
	}
	defer a.syncMu.Unlock()

	var prefs ClientPrefs
	if err := json.NewDecoder(r.Body).Decode(&prefs); err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]string{"error": "invalid JSON body"})
		return
	}
	if err := a.store.SavePrefs(prefs); err != nil {
		writeJSON(w, http.StatusInternalServerError, map[string]string{"error": err.Error()})
		return
	}

	w.Header().Set("Content-Type", "application/x-ndjson; charset=utf-8")
	w.Header().Set("Cache-Control", "no-cache")
	flusher, _ := w.(http.Flusher)

	var writeMu sync.Mutex
	send := func(ev SyncEvent) {
		writeMu.Lock()
		defer writeMu.Unlock()
		if line, err := json.Marshal(ev); err == nil {
			_, _ = w.Write(append(line, '\n'))
			if flusher != nil {
				flusher.Flush()
			}
		}
	}

	res, err := a.engine.Sync(r.Context(), prefs, send)
	if err != nil {
		_ = a.engine.ReportStatus(r.Context(), prefs, nil, err.Error())
		send(SyncEvent{Type: "error", Message: err.Error()})
		return
	}
	_ = a.engine.ReportStatus(r.Context(), prefs, &res, "")
	if prefs.UploadLogs && strings.TrimSpace(prefs.ProfileId) != "" {
		send(SyncEvent{Type: "progress", Phase: "Uploading client logs..."})
		uploaded, logErr := a.engine.UploadLogs(r.Context(), prefs, prefs.UploadToken)
		if logErr != nil {
			res.LogUploadErr = logErr.Error()
		} else {
			res.UploadedLogs = uploaded
		}
	}
	send(SyncEvent{Type: "done", Result: &res})
}

func (a *AppServer) handleUpdateSPT(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodPost {
		http.Error(w, "method not allowed", http.StatusMethodNotAllowed)
		return
	}

	if !a.syncMu.TryLock() {
		writeJSON(w, http.StatusConflict, map[string]string{"error": "Another sync or update is already running."})
		return
	}
	defer a.syncMu.Unlock()

	var body struct {
		ServerUrl string `json:"serverUrl"`
	}
	if err := json.NewDecoder(r.Body).Decode(&body); err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]string{"error": "invalid JSON body"})
		return
	}
	serverURL := normalizeServerURL(body.ServerUrl)
	if serverURL == "" {
		if prefs, err := a.store.LoadPrefs(); err == nil {
			serverURL = normalizeServerURL(prefs.ServerUrl)
		}
	}
	if serverURL == "" {
		writeJSON(w, http.StatusBadRequest, map[string]string{"error": "serverUrl is required"})
		return
	}

	w.Header().Set("Content-Type", "application/x-ndjson; charset=utf-8")
	w.Header().Set("Cache-Control", "no-cache")
	flusher, _ := w.(http.Flusher)

	var writeMu sync.Mutex
	send := func(ev SyncEvent) {
		writeMu.Lock()
		defer writeMu.Unlock()
		if line, err := json.Marshal(ev); err == nil {
			_, _ = w.Write(append(line, '\n'))
			if flusher != nil {
				flusher.Flush()
			}
		}
	}

	res, err := a.engine.UpdateSPT(r.Context(), serverURL, send)
	if err != nil {
		send(SyncEvent{Type: "error", Message: err.Error()})
		return
	}
	send(SyncEvent{Type: "done", SptUpdate: &res})
}

func (a *AppServer) handleUploadLogs(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodPost {
		http.Error(w, "method not allowed", http.StatusMethodNotAllowed)
		return
	}

	var prefs ClientPrefs
	if err := json.NewDecoder(r.Body).Decode(&prefs); err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]string{"error": "invalid JSON body"})
		return
	}
	if err := a.store.SavePrefs(prefs); err != nil {
		writeJSON(w, http.StatusInternalServerError, map[string]string{"error": err.Error()})
		return
	}

	uploaded, err := a.engine.UploadLogs(r.Context(), prefs, prefs.UploadToken)
	if err != nil {
		writeJSON(w, http.StatusBadGateway, map[string]string{"error": err.Error()})
		return
	}
	writeJSON(w, http.StatusOK, map[string]any{"uploaded": uploaded})
}

func resolveSPTRoot(explicit string) string {
	if strings.TrimSpace(explicit) != "" {
		abs, err := filepath.Abs(explicit)
		if err == nil {
			return abs
		}
		return explicit
	}

	// Prefer executable's directory (user drops ebifetch-ui in SPT root), then cwd.
	if exe, err := os.Executable(); err == nil {
		dir := filepath.Dir(exe)
		if dirExists(filepath.Join(dir, "BepInEx")) {
			return dir
		}
	}
	if cwd, err := os.Getwd(); err == nil {
		if dirExists(filepath.Join(cwd, "BepInEx")) {
			return cwd
		}
		return cwd
	}
	return "."
}

func dirExists(p string) bool {
	info, err := os.Stat(p)
	return err == nil && info.IsDir()
}

func sortMods(mods []ModView) {
	sort.Slice(mods, func(i, j int) bool {
		return strings.ToLower(mods[i].Name) < strings.ToLower(mods[j].Name)
	})
}

func writeJSON(w http.ResponseWriter, status int, v any) {
	w.Header().Set("Content-Type", "application/json; charset=utf-8")
	w.WriteHeader(status)
	_ = json.NewEncoder(w).Encode(v)
}

func openBrowser(url string) {
	ctx := context.Background()
	var cmd *exec.Cmd
	switch runtime.GOOS {
	case "windows":
		cmd = exec.CommandContext(ctx, "rundll32", "url.dll,FileProtocolHandler", url)
	case "darwin":
		cmd = exec.CommandContext(ctx, "open", url)
	default:
		cmd = exec.CommandContext(ctx, "xdg-open", url)
	}
	_ = cmd.Start()
}
