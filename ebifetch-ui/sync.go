package main

import (
	"bytes"
	"compress/gzip"
	"context"
	"crypto/sha256"
	"crypto/tls"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net/http"
	"net/url"
	"os"
	"path/filepath"
	"sort"
	"strings"
	"sync"
	"time"
)

const (
	ebifetchUIVersion = "2.1.0-rc2"
	selfPluginRelPath = "BepInEx/plugins/EbiFetch.dll"
	oldFileSuffix     = ".ebifetch-old"
	backupsDirName    = ".ebifetch-backups"
	maxBackupRuns     = 5
	maxSyncWorkers    = 4
)

type ManifestDocument struct {
	SchemaVersion           int                    `json:"schemaVersion"`
	UpdatedAt               string                 `json:"updatedAt,omitempty"`
	StrictPruning           bool                   `json:"strictPruning"`
	SyncServerModsToClients bool                   `json:"syncServerModsToClients"`
	ClientHelpers           []ClientHelperFile     `json:"clientHelpers,omitempty"`
	Mods                    map[string]ManifestMod `json:"mods"`
}

type ClientHelperFile struct {
	RelativePath string `json:"relativePath"`
	Sha256       string `json:"sha256"`
	Size         int64  `json:"size"`
}

type ManifestMod struct {
	Name           string         `json:"name"`
	Tier           string         `json:"tier"`
	SyncToHeadless bool           `json:"syncToHeadless"`
	Version        string         `json:"version"`
	ForgeId        *int           `json:"forgeId,omitempty"`
	ForgeUrl       string         `json:"forgeUrl,omitempty"`
	Description    string         `json:"description"`
	ConfigPolicy   string         `json:"configPolicy"`
	Files          []ManifestFile `json:"files"`
}

type ManifestFile struct {
	RelativePath string `json:"relativePath"`
	Sha256       string `json:"sha256"`
	Size         int64  `json:"size"`
	Side         string `json:"side"`
}

type DesiredFile struct {
	ModID        string
	RelativePath string
	Sha256       string
	Size         int64
	ConfigPolicy string
}

type SyncEvent struct {
	Type      string           `json:"type"` // "progress" | "done" | "error"
	Phase     string           `json:"phase,omitempty"`
	Completed int              `json:"completed,omitempty"`
	Total     int              `json:"total,omitempty"`
	File      string           `json:"file,omitempty"`
	Message   string           `json:"message,omitempty"`
	Result    *SyncResult      `json:"result,omitempty"`
	SptUpdate *SptUpdateResult `json:"sptUpdate,omitempty"`
}

type SyncResult struct {
	Added             int      `json:"added"`
	Updated           int      `json:"updated"`
	Removed           int      `json:"removed"`
	SkippedConfig     int      `json:"skippedConfig"`
	UnmanagedCount    int      `json:"unmanagedCount,omitempty"`
	SyncFingerprint   string   `json:"syncFingerprint,omitempty"`
	ManifestUpdatedAt string   `json:"-"`
	UploadedLogs      []string `json:"uploadedLogs,omitempty"`
	LogUploadErr      string   `json:"logUploadError,omitempty"`
}

type ClientStatusReportPayload struct {
	ClientType          string   `json:"clientType"`
	ClientVersion       string   `json:"clientVersion"`
	Outcome             string   `json:"outcome"`
	SyncFingerprint     string   `json:"syncFingerprint"`
	ManifestUpdatedAt   string   `json:"manifestUpdatedAt,omitempty"`
	Added               int      `json:"added"`
	Updated             int      `json:"updated"`
	Removed             int      `json:"removed"`
	SkippedConfig       int      `json:"skippedConfig"`
	UnmanagedCount      int      `json:"unmanagedCount"`
	EnabledOptionalMods []string `json:"enabledOptionalMods"`
	ErrorMessage        string   `json:"errorMessage,omitempty"`
}

type SyncEngine struct {
	sptRoot           string
	store             *StateStore
	http              *http.Client
	externalHTTP      *http.Client
	sptDownloadPrefix string
	isHeadless        bool
}

func NewSPTHTTPClient(strictTLS bool) *http.Client {
	transport := http.DefaultTransport.(*http.Transport).Clone()
	// SPT's :6969 server uses a self-signed TLS certificate by default.
	transport.TLSClientConfig = &tls.Config{InsecureSkipVerify: !strictTLS} // #nosec G402 - intentional for SPT :6969 self-signed cert
	return &http.Client{
		Transport: transport,
		Timeout:   10 * time.Minute,
	}
}

func NewSyncEngine(sptRoot string, store *StateStore, client *http.Client) *SyncEngine {
	if client == nil {
		client = NewSPTHTTPClient(false)
	}
	cleanRoot := filepath.Clean(sptRoot)
	return &SyncEngine{
		sptRoot:           cleanRoot,
		store:             store,
		http:              client,
		externalHTTP:      NewExternalHTTPClient(),
		sptDownloadPrefix: defaultSptDownloadPrefix,
		isHeadless:        DetectHeadless(cleanRoot),
	}
}

func DetectHeadless(sptRoot string) bool {
	p := filepath.Join(sptRoot, "BepInEx", "plugins", "Fika", "Fika.Headless.dll")
	info, err := os.Stat(p)
	return err == nil && !info.IsDir()
}

func attachProfileCookie(req *http.Request, profileID string) {
	if trimmed := strings.TrimSpace(profileID); trimmed != "" {
		req.AddCookie(&http.Cookie{Name: "PHPSESSID", Value: trimmed})
	}
}

func (e *SyncEngine) FetchManifest(ctx context.Context, serverURL string) (ManifestDocument, error) {
	return e.FetchManifestWithProfile(ctx, serverURL, "")
}

func (e *SyncEngine) FetchManifestWithProfile(ctx context.Context, serverURL, profileID string) (ManifestDocument, error) {
	base := strings.TrimRight(strings.TrimSpace(serverURL), "/")
	if base == "" {
		return ManifestDocument{}, errors.New("serverUrl is empty")
	}

	reqCtx, cancel := context.WithTimeout(ctx, 15*time.Second)
	defer cancel()

	req, err := http.NewRequestWithContext(reqCtx, http.MethodGet, base+"/ebifetch/api/manifest", nil)
	if err != nil {
		return ManifestDocument{}, err
	}
	attachProfileCookie(req, profileID)
	resp, err := e.http.Do(req)
	if err != nil {
		return ManifestDocument{}, fmt.Errorf("contacting %s: %w", base, err)
	}
	defer func() { _ = resp.Body.Close() }()

	if resp.StatusCode == http.StatusUnauthorized {
		return ManifestDocument{}, errors.New("server requires a valid SPT Profile ID to sync (enter your Profile ID or launch SPT once)")
	}
	if resp.StatusCode < 200 || resp.StatusCode >= 300 {
		return ManifestDocument{}, fmt.Errorf("server returned HTTP %d for /ebifetch/api/manifest", resp.StatusCode)
	}

	var doc ManifestDocument
	if err := json.NewDecoder(resp.Body).Decode(&doc); err != nil {
		return ManifestDocument{}, fmt.Errorf("decoding manifest.json: %w", err)
	}
	if doc.Mods == nil {
		doc.Mods = map[string]ManifestMod{}
	}
	return doc, nil
}

func ComputeDesiredFiles(manifest ManifestDocument, prefs ClientPrefs) map[string]DesiredFile {
	return ComputeDesiredFilesForMode(manifest, prefs, false)
}

func ComputeDesiredFilesForMode(manifest ManifestDocument, prefs ClientPrefs, isHeadless bool) map[string]DesiredFile {
	enabled := make(map[string]struct{}, len(prefs.EnabledOptionalMods))
	for _, id := range prefs.EnabledOptionalMods {
		enabled[strings.ToLower(strings.TrimSpace(id))] = struct{}{}
	}

	desired := make(map[string]DesiredFile)
	for modID, mod := range manifest.Mods {
		tier := strings.ToLower(strings.TrimSpace(mod.Tier))
		var include bool
		if isHeadless {
			include = (tier == "enforced" && mod.SyncToHeadless) || tier == "headless"
		} else {
			include = tier == "enforced"
			if tier == "optional" {
				_, include = enabled[strings.ToLower(strings.TrimSpace(modID))]
			}
		}
		if !include {
			continue
		}

		policy := strings.TrimSpace(mod.ConfigPolicy)
		if policy == "" {
			policy = "seed_if_missing"
		}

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
			desired[strings.ToLower(norm)] = DesiredFile{
				ModID:        modID,
				RelativePath: norm,
				Sha256:       strings.ToLower(strings.TrimSpace(f.Sha256)),
				Size:         f.Size,
				ConfigPolicy: policy,
			}
		}
	}
	return desired
}

func (e *SyncEngine) Sync(ctx context.Context, prefs ClientPrefs, emit func(SyncEvent)) (SyncResult, error) {
	if emit == nil {
		emit = func(SyncEvent) {}
	}
	base := strings.TrimRight(strings.TrimSpace(prefs.ServerUrl), "/")
	if base == "" {
		return SyncResult{}, errors.New("serverUrl is required")
	}

	e.sweepOldFiles()

	emit(SyncEvent{Type: "progress", Phase: "Fetching server manifest..."})
	manifest, err := e.FetchManifestWithProfile(ctx, base, prefs.ProfileId)
	if err != nil {
		return SyncResult{}, err
	}

	desired := ComputeDesiredFilesForMode(manifest, prefs, e.isHeadless)
	ledger, err := e.store.LoadLedger()
	if err != nil {
		return SyncResult{}, err
	}

	if ledger.InstalledHashes == nil {
		ledger.InstalledHashes = map[string]string{}
	}
	if ledger.OriginalHashes == nil {
		ledger.OriginalHashes = map[string]string{}
	}
	prevManaged := make(map[string]string, len(ledger.ManagedFiles))
	for _, p := range ledger.ManagedFiles {
		if ledger.InstalledHashes[strings.ToLower(p)] != "" {
			prevManaged[strings.ToLower(p)] = p
		}
	}

	// Deterministic sorted order for checking.
	keys := make([]string, 0, len(desired))
	for k := range desired {
		keys = append(keys, k)
	}
	sort.Strings(keys)

	type downloadJob struct {
		file    DesiredFile
		existed bool
	}

	var jobs []downloadJob
	nextManaged := make(map[string]string)
	var result SyncResult

	for i, k := range keys {
		if err := ctx.Err(); err != nil {
			return SyncResult{}, err
		}
		entry := desired[k]
		fullPath, err := e.resolveSafePath(entry.RelativePath, manifest.SyncServerModsToClients)
		if err != nil {
			return SyncResult{}, err
		}

		_, statErr := os.Stat(fullPath)
		if statErr != nil && !os.IsNotExist(statErr) {
			return SyncResult{}, statErr
		}
		exists := statErr == nil

		if exists && isSeedIfMissingConfig(entry) {
			result.SkippedConfig++
			if _, wasManaged := prevManaged[k]; wasManaged {
				nextManaged[k] = entry.RelativePath
			}
			continue
		}

		if exists {
			hash, hashErr := hashFileSHA256(fullPath)
			if hashErr == nil && strings.EqualFold(hash, entry.Sha256) {
				if _, ok := prevManaged[k]; ok {
					nextManaged[k] = entry.RelativePath
				}
				continue
			}
		}

		jobs = append(jobs, downloadJob{file: entry, existed: exists})
		emit(SyncEvent{
			Type:      "progress",
			Phase:     "Checking local files...",
			Completed: i + 1,
			Total:     len(keys),
			File:      entry.RelativePath,
		})
	}

	if err := os.MkdirAll(e.store.configDir, 0755); err != nil {
		return SyncResult{}, err
	}
	stage, err := os.MkdirTemp(e.store.configDir, ".ebifetch-stage-")
	if err != nil {
		return SyncResult{}, err
	}
	defer os.RemoveAll(stage)
	staged := func(rel string) string { return filepath.Join(stage, filepath.FromSlash(rel)) }
	// Bounded concurrent downloads.
	var (
		mu       sync.Mutex
		wg       sync.WaitGroup
		firstErr error
		doneCnt  int
	)
	stagedHashes := make(map[string]string, len(jobs))
	sem := make(chan struct{}, maxSyncWorkers)
	dlCtx, cancel := context.WithCancel(ctx)
	defer cancel()

	for _, job := range jobs {
		wg.Add(1)
		go func(j downloadJob) {
			defer wg.Done()
			select {
			case sem <- struct{}{}:
				defer func() { <-sem }()
			case <-dlCtx.Done():
				return
			}

			verifiedHash, err := e.downloadAndVerify(dlCtx, base, prefs.ProfileId, j.file, staged(j.file.RelativePath))
			if err != nil {
				mu.Lock()
				if firstErr == nil {
					firstErr = err
					cancel()
				}
				mu.Unlock()
				return
			}

			mu.Lock()
			lowerKey := strings.ToLower(j.file.RelativePath)
			stagedHashes[lowerKey] = verifiedHash
			nextManaged[lowerKey] = j.file.RelativePath
			if j.existed {
				result.Updated++
			} else {
				result.Added++
			}
			doneCnt++
			emit(SyncEvent{
				Type:      "progress",
				Phase:     "Downloading mods...",
				Completed: doneCnt,
				Total:     len(jobs),
				File:      j.file.RelativePath,
			})
			mu.Unlock()
		}(job)
	}
	wg.Wait()

	if firstErr != nil {
		return SyncResult{}, firstErr
	}

	if err := ctx.Err(); err != nil {
		return SyncResult{}, err
	}
	originals := filepath.Join(e.store.configDir, ".ebifetch-originals")
	verifiedOriginal := func(hash string) (string, error) {
		if _, err := hex.DecodeString(hash); err != nil || len(hash) != 64 {
			return "", fmt.Errorf("invalid original hash")
		}
		filename := filepath.Join(originals, hash)
		actual, err := hashFileSHA256(filename)
		if err != nil {
			return "", err
		}
		if actual != hash {
			return "", fmt.Errorf("original backup is damaged")
		}
		return filename, nil
	}
	// Persist newly captured originals before moving any staged files,
	// and advance InstalledHashes/ManagedFiles only after each live move succeeds.
	capturedOriginal := false
	for _, job := range jobs {
		rel := job.file.RelativePath
		key := strings.ToLower(rel)
		dest, err := e.resolveSafePath(rel, manifest.SyncServerModsToClients)
		if err != nil {
			return SyncResult{}, err
		}
		if ledger.OriginalHashes[key] == "" {
			hash, err := hashFileSHA256(dest)
			if err != nil && !os.IsNotExist(err) {
				return SyncResult{}, err
			}
			if err == nil && hash != ledger.InstalledHashes[key] {
				if err := os.MkdirAll(originals, 0700); err != nil {
					return SyncResult{}, err
				}
				backup := filepath.Join(originals, hash)
				if _, err := os.Stat(backup); os.IsNotExist(err) {
					temp := filepath.Join(stage, hash)
					if err := copyFileBestEffort(dest, temp); err != nil {
						return SyncResult{}, err
					}
					if err := os.Rename(temp, backup); err != nil {
						return SyncResult{}, err
					}
				}
				if _, err := verifiedOriginal(hash); err != nil {
					return SyncResult{}, err
				}
				ledger.OriginalHashes[key] = hash
				capturedOriginal = true
			}
		}
	}
	if capturedOriginal {
		if err := e.store.saveOwnership(ledger, ledger.ManagedFiles); err != nil {
			return SyncResult{}, err
		}
	}
	activatedManaged := make(map[string]string, len(prevManaged)+len(jobs))
	for k, v := range prevManaged {
		activatedManaged[k] = v
	}
	activatedAny := false
	saveActivated := func() error {
		list := make([]string, 0, len(activatedManaged))
		for _, v := range activatedManaged {
			list = append(list, v)
		}
		return e.store.saveOwnership(ledger, list)
	}
	for _, job := range jobs {
		rel := job.file.RelativePath
		key := strings.ToLower(rel)
		dest, err := e.resolveSafePath(rel, manifest.SyncServerModsToClients)
		if err != nil {
			if activatedAny {
				_ = saveActivated()
			}
			return SyncResult{}, err
		}
		if err := activateDownload(staged(rel), dest); err != nil {
			if activatedAny {
				_ = saveActivated()
			}
			return SyncResult{}, err
		}
		ledger.InstalledHashes[key] = stagedHashes[key]
		activatedManaged[key] = rel
		activatedAny = true
	}
	if activatedAny {
		if err := saveActivated(); err != nil {
			return SyncResult{}, err
		}
	}

	// Remove previously managed files no longer desired, plus unmanaged plugins/patchers when strictPruning is on.
	colocated := e.isColocatedServerRoot()
	removeMap := make(map[string]string)
	for lower, orig := range prevManaged {
		if _, wanted := desired[lower]; wanted {
			continue
		}
		if !isAllowedClientRelPath(orig, true) || strings.EqualFold(orig, selfPluginRelPath) {
			continue
		}
		if colocated && isServerModRelPath(orig) {
			continue
		}
		removeMap[lower] = orig
	}
	var strictExtras map[string]struct{}
	if manifest.StrictPruning {
		strictExtras = make(map[string]struct{})
		for _, extra := range e.findUnmanagedRemovals(manifest, desired) {
			lower := strings.ToLower(extra)
			strictExtras[lower] = struct{}{}
			removeMap[lower] = extra
		}
	}
	toRemove := make([]string, 0, len(removeMap))
	for _, orig := range removeMap {
		toRemove = append(toRemove, orig)
	}
	sort.Strings(toRemove)

	var backupRunDir string
	for _, rel := range toRemove {
		fullPath, err := e.resolveSafePath(rel, true)
		if err != nil {
			continue
		}
		key := strings.ToLower(rel)
		_, strictPruneTarget := strictExtras[key]
		if !strictPruneTarget {
			if installed := ledger.InstalledHashes[key]; installed != "" {
				current, err := hashFileSHA256(fullPath)
				if err != nil && !os.IsNotExist(err) {
					return SyncResult{}, err
				}
				if err == nil && current != installed {
					continue
				}
			}
			if hash := ledger.OriginalHashes[key]; hash != "" {
				original, err := verifiedOriginal(hash)
				if err != nil {
					return SyncResult{}, err
				}
				temp := filepath.Join(stage, hash)
				if err := copyFileBestEffort(original, temp); err != nil {
					return SyncResult{}, err
				}
				if err := activateDownload(temp, fullPath); err != nil {
					return SyncResult{}, err
				}
				result.Removed++
				continue
			}
		}
		removed, failed := e.backupAndRemoveFile(rel, fullPath, &backupRunDir)
		if failed {
			// Keep the file in the ledger so a future sync retries cleanup instead of orphaning it.
			nextManaged[strings.ToLower(rel)] = rel
			continue
		}
		if !removed {
			continue
		}
		result.Removed++
		e.pruneEmptyParents(filepath.Dir(fullPath))
	}
	if backupRunDir != "" {
		e.pruneOldBackups()
	}

	if manifest.StrictPruning {
		e.pruneEmptyUnmanagedDirs()
		result.UnmanagedCount = 0
	} else {
		result.UnmanagedCount = len(e.findUnmanagedRemovals(manifest, desired))
	}

	result.SyncFingerprint = ComputeSyncFingerprint(desired)
	result.ManifestUpdatedAt = manifest.UpdatedAt

	finalManaged := make([]string, 0, len(nextManaged))
	for _, rel := range nextManaged {
		finalManaged = append(finalManaged, rel)
	}
	for key := range ledger.InstalledHashes {
		if _, ok := nextManaged[key]; !ok {
			delete(ledger.InstalledHashes, key)
		}
	}
	for key := range ledger.OriginalHashes {
		if _, ok := nextManaged[key]; !ok {
			delete(ledger.OriginalHashes, key)
		}
	}
	if err := e.store.saveOwnership(ledger, finalManaged); err != nil {
		return SyncResult{}, err
	}

	if !e.isHeadless && len(manifest.ClientHelpers) > 0 {
		result.Updated += e.syncExistingHelpers(ctx, base, prefs.ProfileId, manifest.ClientHelpers, emit)
	}

	return result, nil
}

func (e *SyncEngine) backupAndRemoveFile(relPath, fullPath string, backupRunDir *string) (removed bool, failed bool) {
	if _, err := os.Stat(fullPath); errors.Is(err, os.ErrNotExist) {
		return false, false
	}

	if *backupRunDir == "" {
		*backupRunDir = filepath.Join(e.store.configDir, backupsDirName, time.Now().UTC().Format("20060102-150405.000"))
	}
	backupPath := filepath.Join(*backupRunDir, filepath.FromSlash(relPath))
	if err := os.MkdirAll(filepath.Dir(backupPath), 0o755); err == nil {
		if err := os.Rename(fullPath, backupPath); err == nil {
			return true, false
		}
		// Cross-device or locked file fallback: best-effort copy to backup before deleting/staging aside.
		_ = copyFileBestEffort(fullPath, backupPath)
	}

	if err := os.Remove(fullPath); err != nil {
		if errors.Is(err, os.ErrNotExist) {
			return false, false
		}
		// Windows cannot delete a DLL loaded by a running process: stage aside to *.ebifetch-old.
		aside := fmt.Sprintf("%s.%d%s", fullPath, time.Now().UnixNano(), oldFileSuffix)
		if errAside := os.Rename(fullPath, aside); errAside != nil {
			return false, true
		}
	}
	return true, false
}

func copyFileBestEffort(srcPath, dstPath string) error {
	src, err := os.Open(srcPath)
	if err != nil {
		return err
	}
	defer func() { _ = src.Close() }()
	dst, err := os.OpenFile(dstPath, os.O_CREATE|os.O_WRONLY|os.O_TRUNC, 0o644)
	if err != nil {
		return err
	}
	_, copyErr := io.Copy(dst, src)
	closeErr := dst.Close()
	if copyErr != nil {
		_ = os.Remove(dstPath)
		return copyErr
	}
	return closeErr
}

func (e *SyncEngine) pruneOldBackups() {
	root := filepath.Join(e.store.configDir, backupsDirName)
	entries, err := os.ReadDir(root)
	if err != nil {
		return
	}
	var dirs []string
	for _, entry := range entries {
		if entry.IsDir() {
			dirs = append(dirs, entry.Name())
		}
	}
	if len(dirs) <= maxBackupRuns {
		return
	}
	sort.Sort(sort.Reverse(sort.StringSlice(dirs)))
	for _, old := range dirs[maxBackupRuns:] {
		_ = os.RemoveAll(filepath.Join(root, old))
	}
}

func isAllowedHelperFileName(name string) bool {
	return strings.EqualFold(name, "ebifetch-ui.exe") || strings.EqualFold(name, "ebifetch-ui")
}

// syncExistingHelpers updates ebifetch-ui / ebifetch-ui.exe in sptRoot ONLY if that exact binary
// already exists locally and its SHA-256 differs from the server's bundled copy.
func (e *SyncEngine) syncExistingHelpers(ctx context.Context, baseURL, profileID string, helpers []ClientHelperFile, emit func(SyncEvent)) int {
	updated := 0
	for _, helper := range helpers {
		name := normalizeRelPath(helper.RelativePath)
		if !isAllowedHelperFileName(name) {
			continue
		}
		destPath := filepath.Join(e.sptRoot, name)
		if _, err := os.Stat(destPath); err != nil {
			continue
		}
		expectedSha := strings.ToLower(strings.TrimSpace(helper.Sha256))
		if expectedSha == "" {
			continue
		}
		if curSha, err := hashFileSHA256(destPath); err == nil && strings.EqualFold(curSha, expectedSha) {
			continue
		}

		emit(SyncEvent{Type: "progress", Phase: "Updating " + name + "...", File: name})
		if err := e.downloadAndSwapHelper(ctx, baseURL, profileID, name, destPath, expectedSha); err == nil {
			updated++
		}
	}
	return updated
}

func (e *SyncEngine) downloadAndSwapHelper(ctx context.Context, baseURL, profileID, name, destPath, expectedSha string) error {
	fileURL := baseURL + "/ebifetch/api/files/" + url.PathEscape(name)
	req, err := http.NewRequestWithContext(ctx, http.MethodGet, fileURL, nil)
	if err != nil {
		return err
	}
	req.Header.Set("Accept-Encoding", "gzip")
	attachProfileCookie(req, profileID)

	resp, err := e.http.Do(req)
	if err != nil {
		return err
	}
	defer func() { _ = resp.Body.Close() }()
	if resp.StatusCode < 200 || resp.StatusCode >= 300 {
		return fmt.Errorf("HTTP %d", resp.StatusCode)
	}

	var reader io.Reader = resp.Body
	if strings.EqualFold(resp.Header.Get("Content-Encoding"), "gzip") {
		gz, gzErr := gzip.NewReader(resp.Body)
		if gzErr != nil {
			return gzErr
		}
		defer func() { _ = gz.Close() }()
		reader = gz
	}

	partPath := destPath + ".ebifetch.part"
	mode := os.FileMode(0o644)
	if strings.EqualFold(name, "ebifetch-ui") {
		mode = 0o755
	}
	out, err := os.OpenFile(partPath, os.O_CREATE|os.O_WRONLY|os.O_TRUNC, mode)
	if err != nil {
		return err
	}

	h := sha256.New()
	_, copyErr := io.Copy(io.MultiWriter(out, h), reader)
	closeErr := out.Close()
	if copyErr != nil || closeErr != nil {
		_ = os.Remove(partPath)
		return errors.New("failed writing helper update")
	}

	actual := hex.EncodeToString(h.Sum(nil))
	if !strings.EqualFold(actual, expectedSha) {
		_ = os.Remove(partPath)
		return errors.New("helper SHA-256 mismatch")
	}

	if strings.EqualFold(name, "ebifetch-ui") {
		_ = os.Chmod(partPath, 0o755)
	}

	// Move currently running executable aside to *.ebifetch-old (works on both Windows NTFS and Linux)
	// before swapping the verified replacement into place.
	aside := fmt.Sprintf("%s.%d%s", destPath, time.Now().UnixNano(), oldFileSuffix)
	if err := os.Rename(destPath, aside); err != nil {
		if err2 := os.Rename(partPath, destPath); err2 != nil {
			_ = os.Remove(partPath)
			return err2
		}
		return nil
	}

	if err := os.Rename(partPath, destPath); err != nil {
		_ = os.Rename(aside, destPath) // roll back if swap failed
		_ = os.Remove(partPath)
		return err
	}
	_ = os.Remove(aside) // succeeds immediately on Linux; swept on next startup on Windows
	return nil
}

// ComputeSyncFingerprint hashes the sorted lowercase "relativePath:sha256" lines joined by '\n'
// matching EbiFetch.Server and EbiFetch.Client identically.
func ComputeSyncFingerprint(desired map[string]DesiredFile) string {
	lines := make([]string, 0, len(desired))
	for lowerPath, entry := range desired {
		sha := strings.ToLower(strings.TrimSpace(entry.Sha256))
		lines = append(lines, lowerPath+":"+sha)
	}
	sort.Strings(lines)
	sum := sha256.Sum256([]byte(strings.Join(lines, "\n")))
	return hex.EncodeToString(sum[:])
}

func (e *SyncEngine) ReportStatus(ctx context.Context, prefs ClientPrefs, res *SyncResult, errMsg string) error {
	base := strings.TrimRight(strings.TrimSpace(prefs.ServerUrl), "/")
	pid := strings.TrimSpace(prefs.ProfileId)
	if base == "" || pid == "" {
		return nil
	}

	clientType := "preflight"
	if e.isHeadless {
		clientType = "headless"
	}
	outcome := "compliant"
	if errMsg != "" {
		outcome = "error"
	}

	optMods := prefs.EnabledOptionalMods
	if e.isHeadless || optMods == nil {
		optMods = []string{}
	}

	payload := ClientStatusReportPayload{
		ClientType:          clientType,
		ClientVersion:       ebifetchUIVersion,
		Outcome:             outcome,
		EnabledOptionalMods: optMods,
		ErrorMessage:        errMsg,
	}
	if res != nil {
		payload.SyncFingerprint = res.SyncFingerprint
		payload.ManifestUpdatedAt = res.ManifestUpdatedAt
		payload.Added = res.Added
		payload.Updated = res.Updated
		payload.Removed = res.Removed
		payload.SkippedConfig = res.SkippedConfig
		payload.UnmanagedCount = res.UnmanagedCount
	}

	body, err := json.Marshal(payload)
	if err != nil {
		return err
	}

	reqCtx, cancel := context.WithTimeout(ctx, 5*time.Second)
	defer cancel()

	reqURL := base + "/ebifetch/api/status/" + url.PathEscape(pid)
	req, err := http.NewRequestWithContext(reqCtx, http.MethodPost, reqURL, bytes.NewReader(body))
	if err != nil {
		return err
	}
	req.Header.Set("Content-Type", "application/json")

	resp, err := e.http.Do(req)
	if err != nil {
		return err
	}
	_ = resp.Body.Close()
	if resp.StatusCode < 200 || resp.StatusCode >= 300 {
		return fmt.Errorf("status check-in HTTP %d", resp.StatusCode)
	}
	return nil
}

func (e *SyncEngine) downloadAndVerify(ctx context.Context, baseURL, profileID string, file DesiredFile, destPath string) (string, error) {
	if err := os.MkdirAll(filepath.Dir(destPath), 0o755); err != nil {
		return "", err
	}

	parts := strings.Split(file.RelativePath, "/")
	for i, p := range parts {
		parts[i] = url.PathEscape(p)
	}
	fileURL := baseURL + "/ebifetch/api/files/" + strings.Join(parts, "/")

	req, err := http.NewRequestWithContext(ctx, http.MethodGet, fileURL, nil)
	if err != nil {
		return "", err
	}
	req.Header.Set("Accept-Encoding", "gzip")
	attachProfileCookie(req, profileID)

	resp, err := e.http.Do(req)
	if err != nil {
		return "", fmt.Errorf("downloading %s: %w", file.RelativePath, err)
	}
	defer func() { _ = resp.Body.Close() }()

	if resp.StatusCode < 200 || resp.StatusCode >= 300 {
		return "", fmt.Errorf("downloading %s: HTTP %d", file.RelativePath, resp.StatusCode)
	}

	var reader io.Reader = resp.Body
	if strings.EqualFold(resp.Header.Get("Content-Encoding"), "gzip") {
		gz, gzErr := gzip.NewReader(resp.Body)
		if gzErr != nil {
			return "", fmt.Errorf("decompressing %s: %w", file.RelativePath, gzErr)
		}
		defer func() { _ = gz.Close() }()
		reader = gz
	}

	partPath := destPath + ".ebifetch.part"
	out, err := os.OpenFile(partPath, os.O_CREATE|os.O_WRONLY|os.O_TRUNC, 0o644)
	if err != nil {
		return "", err
	}

	h := sha256.New()
	_, copyErr := io.Copy(io.MultiWriter(out, h), reader)
	closeErr := out.Close()
	if copyErr != nil || closeErr != nil {
		_ = os.Remove(partPath)
		if copyErr != nil {
			return "", fmt.Errorf("writing %s: %w", file.RelativePath, copyErr)
		}
		return "", closeErr
	}

	actual := hex.EncodeToString(h.Sum(nil))
	if file.Sha256 != "" && !strings.EqualFold(actual, file.Sha256) {
		_ = os.Remove(partPath)
		return "", fmt.Errorf("SHA-256 mismatch for %s: expected %s, got %s", file.RelativePath, file.Sha256, actual)
	}

	if err := os.Rename(partPath, destPath); err != nil {
		return "", err
	}
	return actual, nil
}

func activateDownload(src, dest string) error {
	if err := os.MkdirAll(filepath.Dir(dest), 0755); err != nil {
		return err
	}
	if err := os.Rename(src, dest); err != nil {
		aside := fmt.Sprintf("%s.%d%s", dest, time.Now().UnixNano(), oldFileSuffix)
		if errAside := os.Rename(dest, aside); errAside != nil {
			return err
		}
		if retry := os.Rename(src, dest); retry != nil {
			if restore := os.Rename(aside, dest); restore != nil {
				return fmt.Errorf("restore %s from %s: %w", dest, aside, restore)
			}
			return retry
		}
	}
	return nil
}

func (e *SyncEngine) resolveSafePath(rel string, allowServerMods bool) (string, error) {
	norm := normalizeRelPath(rel)
	if !isAllowedClientRelPath(norm, allowServerMods) {
		return "", fmt.Errorf("refusing unsafe client path %q", rel)
	}
	full := filepath.Join(e.sptRoot, filepath.FromSlash(norm))
	cleanFull := filepath.Clean(full)
	rootPrefix := e.sptRoot + string(filepath.Separator)
	if !strings.HasPrefix(cleanFull, rootPrefix) {
		return "", fmt.Errorf("path %q escapes SPT root", rel)
	}
	return cleanFull, nil
}

func (e *SyncEngine) sweepOldFiles() {
	if entries, err := os.ReadDir(e.sptRoot); err == nil {
		for _, d := range entries {
			if !d.IsDir() && strings.HasSuffix(strings.ToLower(d.Name()), oldFileSuffix) {
				_ = os.Remove(filepath.Join(e.sptRoot, d.Name()))
			}
		}
	}

	for _, sub := range []string{"BepInEx/plugins", "BepInEx/config", "BepInEx/patchers", "EscapeFromTarkov_Data/Managed", "EscapeFromTarkov_Data/Plugins", "SPT_Runtime/user/mods"} {
		rootDir := filepath.Join(e.sptRoot, filepath.FromSlash(sub))
		_ = filepath.WalkDir(rootDir, func(path string, d os.DirEntry, walkErr error) error {
			if walkErr != nil || d.IsDir() {
				return nil
			}
			if strings.HasSuffix(strings.ToLower(d.Name()), ".ebifetch-old") {
				if err := os.Remove(path); err == nil {
					e.pruneEmptyParents(filepath.Dir(path))
				}
			}
			return nil
		})
	}
}

func (e *SyncEngine) pruneEmptyUnmanagedDirs() {
	for _, sub := range []string{"BepInEx/plugins", "BepInEx/patchers"} {
		rootDir := filepath.Join(e.sptRoot, filepath.FromSlash(sub))
		var dirs []string
		_ = filepath.WalkDir(rootDir, func(path string, d os.DirEntry, walkErr error) error {
			if walkErr != nil || !d.IsDir() || path == rootDir {
				return nil
			}
			dirs = append(dirs, path)
			return nil
		})
		// Deepest-first so nested empty folders collapse cleanly.
		sort.Slice(dirs, func(i, j int) bool { return len(dirs[i]) > len(dirs[j]) })
		for _, dir := range dirs {
			relPath, err := filepath.Rel(e.sptRoot, dir)
			if err != nil {
				continue
			}
			lower := strings.ToLower(normalizeRelPath(relPath))
			if lower == "bepinex/plugins/spt" || strings.HasPrefix(lower, "bepinex/plugins/spt/") ||
				lower == "bepinex/plugins/sptushonka" || strings.HasPrefix(lower, "bepinex/plugins/sptushonka/") {
				continue
			}
			entries, err := os.ReadDir(dir)
			if err == nil && len(entries) == 0 {
				_ = os.Remove(dir)
			}
		}
	}
}

func (e *SyncEngine) pruneEmptyParents(dir string) {
	protected := map[string]struct{}{
		strings.ToLower(e.sptRoot):                                                            {},
		strings.ToLower(filepath.Join(e.sptRoot, "BepInEx")):                                  {},
		strings.ToLower(filepath.Join(e.sptRoot, "BepInEx", "plugins")):                       {},
		strings.ToLower(filepath.Join(e.sptRoot, "BepInEx", "config")):                        {},
		strings.ToLower(filepath.Join(e.sptRoot, "BepInEx", "patchers")):                      {},
		strings.ToLower(filepath.Join(e.sptRoot, "EscapeFromTarkov_Data")):                    {},
		strings.ToLower(filepath.Join(e.sptRoot, "EscapeFromTarkov_Data", "Managed")):         {},
		strings.ToLower(filepath.Join(e.sptRoot, "EscapeFromTarkov_Data", "StreamingAssets")): {},
		strings.ToLower(filepath.Join(e.sptRoot, "EscapeFromTarkov_Data", "Plugins")):         {},
		strings.ToLower(filepath.Join(e.sptRoot, "SPT_Runtime")):                              {},
		strings.ToLower(filepath.Join(e.sptRoot, "SPT_Runtime", "user")):                      {},
		strings.ToLower(filepath.Join(e.sptRoot, "SPT_Runtime", "user", "mods")):              {},
	}

	cur := filepath.Clean(dir)
	for cur != "" {
		if _, stop := protected[strings.ToLower(cur)]; stop {
			return
		}
		entries, err := os.ReadDir(cur)
		if err != nil || len(entries) > 0 {
			return
		}
		if err := os.Remove(cur); err != nil {
			return
		}
		next := filepath.Dir(cur)
		if next == cur {
			return
		}
		cur = next
	}
}

func (e *SyncEngine) findUnmanagedRemovals(manifest ManifestDocument, desired map[string]DesiredFile) []string {
	desiredTopDirs := make(map[string]struct{})
	for _, d := range desired {
		if top := topModDir(d.RelativePath); top != "" {
			desiredTopDirs[strings.ToLower(top)] = struct{}{}
		}
	}

	colocated := e.isColocatedServerRoot()
	serverHostedFiles := make(map[string]struct{})
	serverHostedTopDirs := make(map[string]struct{})
	if colocated {
		for _, mod := range manifest.Mods {
			for _, f := range mod.Files {
				if !strings.EqualFold(f.Side, "client") {
					continue
				}
				norm := normalizeRelPath(f.RelativePath)
				if !isAllowedClientRelPath(norm, false) {
					continue
				}
				serverHostedFiles[strings.ToLower(norm)] = struct{}{}
				if top := topModDir(norm); top != "" {
					serverHostedTopDirs[strings.ToLower(top)] = struct{}{}
				}
			}
		}
	}

	var extras []string
	for _, sub := range []string{"BepInEx/plugins", "BepInEx/patchers"} {
		rootDir := filepath.Join(e.sptRoot, filepath.FromSlash(sub))
		_ = filepath.WalkDir(rootDir, func(path string, d os.DirEntry, walkErr error) error {
			if walkErr != nil || d.IsDir() {
				return nil
			}
			relPath, err := filepath.Rel(e.sptRoot, path)
			if err != nil {
				return nil
			}
			norm := normalizeRelPath(relPath)
			lower := strings.ToLower(norm)
			if !isAllowedClientRelPath(norm, false) {
				return nil
			}
			if _, ok := desired[lower]; ok || isProtectedStrictPath(norm, e.isHeadless) {
				return nil
			}
			if colocated {
				if _, ok := serverHostedFiles[lower]; ok {
					return nil
				}
			}

			top := topModDir(norm)
			isExec := strings.HasSuffix(lower, ".dll") || strings.HasSuffix(lower, ".exe")
			inOwnedDir := false
			if top != "" {
				topLower := strings.ToLower(top)
				if _, ok := desiredTopDirs[topLower]; ok {
					inOwnedDir = true
				} else if colocated {
					if _, ok := serverHostedTopDirs[topLower]; ok {
						inOwnedDir = true
					}
				}
			}
			if isExec || (top != "" && !inOwnedDir) {
				extras = append(extras, norm)
			}
			return nil
		})
	}
	return extras
}

func (e *SyncEngine) isColocatedServerRoot() bool {
	for _, dir := range []string{"SPT_Runtime", "SPT"} {
		p := filepath.Join(e.sptRoot, dir, "user", "mods", "EbiFetch", "data", "manifest.json")
		if _, err := os.Stat(p); err == nil {
			return true
		}
	}
	return false
}

func topModDir(norm string) string {
	parts := strings.Split(norm, "/")
	if len(parts) >= 4 &&
		strings.EqualFold(parts[0], "BepInEx") &&
		(strings.EqualFold(parts[1], "plugins") || strings.EqualFold(parts[1], "patchers")) {
		return parts[0] + "/" + parts[1] + "/" + parts[2]
	}
	return ""
}

func isProtectedStrictPath(norm string, isHeadless bool) bool {
	lower := strings.ToLower(norm)
	return lower == strings.ToLower(selfPluginRelPath) ||
		strings.HasPrefix(lower, "bepinex/plugins/spt/") ||
		strings.HasPrefix(lower, "bepinex/plugins/sptushonka/") ||
		lower == "bepinex/patchers/spt-prepatch.dll" ||
		lower == "bepinex/patchers/sptushonka-prepatch.dll" ||
		strings.HasPrefix(lower, "bepinex/plugins/fika/fika.headless") ||
		strings.HasPrefix(lower, "bepinex/plugins/fika/license-headless") ||
		(isHeadless && strings.HasPrefix(lower, "bepinex/plugins/fika/fika.core")) ||
		strings.HasSuffix(lower, ".ebifetch-old") ||
		strings.HasSuffix(lower, ".ebifetch.part")
}

func isAllowedClientRelPath(norm string, allowServerMods bool) bool {
	if norm == "" || strings.Contains(norm, "..") || strings.ContainsRune(norm, 0) || strings.ContainsRune(norm, ':') {
		return false
	}
	lower := strings.ToLower(norm)
	if strings.HasPrefix(lower, "bepinex/config/.ebifetch") || lower == "bepinex/config/ebifetch-prefs.json" {
		return false
	}
	if strings.HasPrefix(lower, "bepinex/plugins/") ||
		strings.HasPrefix(lower, "bepinex/config/") ||
		strings.HasPrefix(lower, "bepinex/patchers/") ||
		strings.HasPrefix(lower, "escapefromtarkov_data/") {
		return true
	}
	return allowServerMods && isServerModRelPath(norm)
}

func isServerModRelPath(norm string) bool {
	lower := strings.ToLower(norm)
	return strings.HasPrefix(lower, "spt_runtime/user/mods/") &&
		!strings.HasPrefix(lower, "spt_runtime/user/mods/ebifetch/")
}

var seedableConfigExtensions = []string{".cfg", ".json", ".jsonc", ".ini", ".toml", ".yaml", ".yml", ".xml"}

func isSeedIfMissingConfig(f DesiredFile) bool {
	if !strings.EqualFold(f.ConfigPolicy, "seed_if_missing") {
		return false
	}
	lower := strings.ToLower(f.RelativePath)
	if strings.HasPrefix(lower, "bepinex/config/") || strings.HasSuffix(lower, ".cfg") {
		return true
	}
	if !strings.HasPrefix(lower, "bepinex/") {
		return false
	}
	for _, ext := range seedableConfigExtensions {
		if strings.HasSuffix(lower, ext) {
			return true
		}
	}
	return false
}

func hashFileSHA256(path string) (string, error) {
	f, err := os.Open(path)
	if err != nil {
		return "", err
	}
	defer func() { _ = f.Close() }()
	h := sha256.New()
	if _, err := io.Copy(h, f); err != nil {
		return "", err
	}
	return hex.EncodeToString(h.Sum(nil)), nil
}
