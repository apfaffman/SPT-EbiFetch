package main

import (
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
	selfPluginRelPath = "BepInEx/plugins/EbiFetch.dll"
	maxSyncWorkers    = 4
)

type ManifestDocument struct {
	SchemaVersion int                    `json:"schemaVersion"`
	UpdatedAt     string                 `json:"updatedAt,omitempty"`
	Mods          map[string]ManifestMod `json:"mods"`
}

type ManifestMod struct {
	Name         string         `json:"name"`
	Tier         string         `json:"tier"`
	Version      string         `json:"version"`
	ForgeId      *int           `json:"forgeId,omitempty"`
	ForgeUrl     string         `json:"forgeUrl,omitempty"`
	Description  string         `json:"description"`
	ConfigPolicy string         `json:"configPolicy"`
	Files        []ManifestFile `json:"files"`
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
	Type      string      `json:"type"` // "progress" | "done" | "error"
	Phase     string      `json:"phase,omitempty"`
	Completed int         `json:"completed,omitempty"`
	Total     int         `json:"total,omitempty"`
	File      string      `json:"file,omitempty"`
	Message   string      `json:"message,omitempty"`
	Result    *SyncResult `json:"result,omitempty"`
}

type SyncResult struct {
	Added         int `json:"added"`
	Updated       int `json:"updated"`
	Removed       int `json:"removed"`
	SkippedConfig int `json:"skippedConfig"`
}

type SyncEngine struct {
	sptRoot string
	store   *StateStore
	http    *http.Client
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
	return &SyncEngine{
		sptRoot: filepath.Clean(sptRoot),
		store:   store,
		http:    client,
	}
}

func (e *SyncEngine) FetchManifest(ctx context.Context, serverURL string) (ManifestDocument, error) {
	base := strings.TrimRight(strings.TrimSpace(serverURL), "/")
	if base == "" {
		return ManifestDocument{}, errors.New("serverUrl is empty")
	}

	req, err := http.NewRequestWithContext(ctx, http.MethodGet, base+"/ebifetch/api/manifest", nil)
	if err != nil {
		return ManifestDocument{}, err
	}
	resp, err := e.http.Do(req)
	if err != nil {
		return ManifestDocument{}, fmt.Errorf("contacting %s: %w", base, err)
	}
	defer func() { _ = resp.Body.Close() }()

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
	enabled := make(map[string]struct{}, len(prefs.EnabledOptionalMods))
	for _, id := range prefs.EnabledOptionalMods {
		enabled[strings.ToLower(strings.TrimSpace(id))] = struct{}{}
	}

	desired := make(map[string]DesiredFile)
	for modID, mod := range manifest.Mods {
		tier := strings.ToLower(strings.TrimSpace(mod.Tier))
		include := tier == "enforced"
		if tier == "optional" {
			_, include = enabled[strings.ToLower(strings.TrimSpace(modID))]
		}
		if !include {
			continue
		}

		policy := strings.TrimSpace(mod.ConfigPolicy)
		if policy == "" {
			policy = "seed_if_missing"
		}

		for _, f := range mod.Files {
			if !strings.EqualFold(f.Side, "client") {
				continue
			}
			norm := normalizeRelPath(f.RelativePath)
			if !isAllowedClientRelPath(norm) {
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

	emit(SyncEvent{Type: "progress", Phase: "Fetching server manifest..."})
	manifest, err := e.FetchManifest(ctx, base)
	if err != nil {
		return SyncResult{}, err
	}

	desired := ComputeDesiredFiles(manifest, prefs)
	ledger, err := e.store.LoadLedger()
	if err != nil {
		return SyncResult{}, err
	}

	prevManaged := make(map[string]string, len(ledger.ManagedFiles))
	for _, p := range ledger.ManagedFiles {
		prevManaged[strings.ToLower(p)] = p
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
		fullPath, err := e.resolveSafePath(entry.RelativePath)
		if err != nil {
			return SyncResult{}, err
		}

		_, statErr := os.Stat(fullPath)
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
				nextManaged[k] = entry.RelativePath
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

	// Bounded concurrent downloads.
	var (
		mu       sync.Mutex
		wg       sync.WaitGroup
		firstErr error
		doneCnt  int
	)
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

			if err := e.downloadAndVerify(dlCtx, base, j.file); err != nil {
				mu.Lock()
				if firstErr == nil {
					firstErr = err
					cancel()
				}
				mu.Unlock()
				return
			}

			mu.Lock()
			nextManaged[strings.ToLower(j.file.RelativePath)] = j.file.RelativePath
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

	// Remove previously managed files no longer desired (strictly scoped to ledger).
	var toRemove []string
	for lower, orig := range prevManaged {
		if _, wanted := desired[lower]; wanted {
			continue
		}
		if !isAllowedClientRelPath(orig) || strings.EqualFold(orig, selfPluginRelPath) {
			continue
		}
		toRemove = append(toRemove, orig)
	}
	sort.Strings(toRemove)

	for _, rel := range toRemove {
		fullPath, err := e.resolveSafePath(rel)
		if err != nil {
			continue
		}
		if err := os.Remove(fullPath); err == nil {
			result.Removed++
			e.pruneEmptyParents(filepath.Dir(fullPath))
		}
	}

	finalManaged := make([]string, 0, len(nextManaged))
	for _, rel := range nextManaged {
		finalManaged = append(finalManaged, rel)
	}
	if err := e.store.SaveLedger(finalManaged); err != nil {
		return SyncResult{}, err
	}

	return result, nil
}

func (e *SyncEngine) downloadAndVerify(ctx context.Context, baseURL string, file DesiredFile) error {
	destPath, err := e.resolveSafePath(file.RelativePath)
	if err != nil {
		return err
	}
	if err := os.MkdirAll(filepath.Dir(destPath), 0o755); err != nil {
		return err
	}

	parts := strings.Split(file.RelativePath, "/")
	for i, p := range parts {
		parts[i] = url.PathEscape(p)
	}
	fileURL := baseURL + "/ebifetch/api/files/" + strings.Join(parts, "/")

	req, err := http.NewRequestWithContext(ctx, http.MethodGet, fileURL, nil)
	if err != nil {
		return err
	}
	req.Header.Set("Accept-Encoding", "gzip")

	resp, err := e.http.Do(req)
	if err != nil {
		return fmt.Errorf("downloading %s: %w", file.RelativePath, err)
	}
	defer func() { _ = resp.Body.Close() }()

	if resp.StatusCode < 200 || resp.StatusCode >= 300 {
		return fmt.Errorf("downloading %s: HTTP %d", file.RelativePath, resp.StatusCode)
	}

	var reader io.Reader = resp.Body
	if strings.EqualFold(resp.Header.Get("Content-Encoding"), "gzip") {
		gz, gzErr := gzip.NewReader(resp.Body)
		if gzErr != nil {
			return fmt.Errorf("decompressing %s: %w", file.RelativePath, gzErr)
		}
		defer func() { _ = gz.Close() }()
		reader = gz
	}

	partPath := destPath + ".ebifetch.part"
	out, err := os.OpenFile(partPath, os.O_CREATE|os.O_WRONLY|os.O_TRUNC, 0o644)
	if err != nil {
		return err
	}

	h := sha256.New()
	_, copyErr := io.Copy(io.MultiWriter(out, h), reader)
	closeErr := out.Close()
	if copyErr != nil || closeErr != nil {
		_ = os.Remove(partPath)
		if copyErr != nil {
			return fmt.Errorf("writing %s: %w", file.RelativePath, copyErr)
		}
		return closeErr
	}

	actual := hex.EncodeToString(h.Sum(nil))
	if file.Sha256 != "" && !strings.EqualFold(actual, file.Sha256) {
		_ = os.Remove(partPath)
		return fmt.Errorf("SHA-256 mismatch for %s: expected %s, got %s", file.RelativePath, file.Sha256, actual)
	}

	if err := os.Rename(partPath, destPath); err != nil {
		_ = os.Remove(destPath)
		if err2 := os.Rename(partPath, destPath); err2 != nil {
			_ = os.Remove(partPath)
			return fmt.Errorf("installing %s: %w", file.RelativePath, err2)
		}
	}
	return nil
}

func (e *SyncEngine) resolveSafePath(rel string) (string, error) {
	norm := normalizeRelPath(rel)
	if !isAllowedClientRelPath(norm) {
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

func (e *SyncEngine) pruneEmptyParents(dir string) {
	protected := map[string]struct{}{
		strings.ToLower(e.sptRoot):                                          {},
		strings.ToLower(filepath.Join(e.sptRoot, "BepInEx")):                {},
		strings.ToLower(filepath.Join(e.sptRoot, "BepInEx", "plugins")):     {},
		strings.ToLower(filepath.Join(e.sptRoot, "BepInEx", "config")):      {},
		strings.ToLower(filepath.Join(e.sptRoot, "BepInEx", "patchers")):    {},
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

func isAllowedClientRelPath(norm string) bool {
	if norm == "" || strings.Contains(norm, "..") || strings.ContainsRune(norm, 0) {
		return false
	}
	if len(norm) >= 2 && norm[1] == ':' {
		return false
	}
	lower := strings.ToLower(norm)
	return strings.HasPrefix(lower, "bepinex/plugins/") ||
		strings.HasPrefix(lower, "bepinex/config/") ||
		strings.HasPrefix(lower, "bepinex/patchers/")
}

func isSeedIfMissingConfig(f DesiredFile) bool {
	if !strings.EqualFold(f.ConfigPolicy, "seed_if_missing") {
		return false
	}
	lower := strings.ToLower(f.RelativePath)
	return strings.HasSuffix(lower, ".cfg") || strings.HasPrefix(lower, "bepinex/config/")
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
