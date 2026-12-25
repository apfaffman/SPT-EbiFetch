package main

import (
	"bytes"
	"context"
	"crypto/sha256"
	"debug/pe"
	"encoding/binary"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net/http"
	"net/url"
	"os"
	"path/filepath"
	"runtime"
	"strconv"
	"strings"
	"time"

	"github.com/bodgit/sevenzip"
)

const (
	defaultSptDownloadPrefix = "https://github.com/SP-Tushonka/build/releases/download/"
	maxSptArchiveBytes       = 1024 * 1024 * 1024 // 1 GiB
	maxPEResourceReadBytes   = 4 * 1024 * 1024    // 4 MiB safety cap for PE .rsrc section
	sptTempArchiveName       = ".ebifetch-spt-update.7z.tmp"
)

type SptReleaseMetadata struct {
	Version     string `json:"version"`
	EftBuild    string `json:"eftBuild"`
	FileName    string `json:"fileName"`
	DownloadUrl string `json:"downloadUrl"`
	Size        int64  `json:"size"`
	Sha256      string `json:"sha256"`
}

type ServerHealthResponse struct {
	ServerVersion string              `json:"serverVersion"`
	SptVersion    string              `json:"sptVersion"`
	ModCount      int                 `json:"modCount"`
	SptRelease    *SptReleaseMetadata `json:"sptRelease,omitempty"`
}

type LocalSptInfo struct {
	Version  string `json:"version"`
	EftBuild string `json:"eftBuild"`
}

type SptUpdateStatus struct {
	LocalVersion  string              `json:"localVersion,omitempty"`
	LocalEftBuild string              `json:"localEftBuild,omitempty"`
	ServerVersion string              `json:"serverVersion,omitempty"`
	CanUpdate     bool                `json:"canUpdate"`
	UpToDate      bool                `json:"upToDate"`
	Reason        string              `json:"reason,omitempty"`
	Release       *SptReleaseMetadata `json:"release,omitempty"`
}

type SptUpdateResult struct {
	FromVersion    string `json:"fromVersion"`
	ToVersion      string `json:"toVersion"`
	UpdatedFiles   int    `json:"updatedFiles"`
	SkippedConfigs int    `json:"skippedConfigs"`
	SkippedOther   int    `json:"skippedOther"`
}

func NewExternalHTTPClient() *http.Client {
	transport := http.DefaultTransport.(*http.Transport).Clone()
	return &http.Client{
		Transport: transport,
		Timeout:   20 * time.Minute,
		CheckRedirect: func(req *http.Request, via []*http.Request) error {
			if len(via) >= 10 {
				return errors.New("too many redirects")
			}
			// Never allow an HTTPS download to downgrade to plain HTTP.
			if len(via) > 0 && strings.EqualFold(via[0].URL.Scheme, "https") && !strings.EqualFold(req.URL.Scheme, "https") {
				return fmt.Errorf("refused redirect downgrade to %s", req.URL.Scheme)
			}
			return nil
		},
	}
}

func DetectLocalSPT(sptRoot string) LocalSptInfo {
	var info LocalSptInfo

	for _, rel := range []string{
		filepath.Join("BepInEx", "plugins", "sptushonka", "SPTushonka.Core.dll"),
		filepath.Join("BepInEx", "plugins", "spt", "spt-core.dll"),
		filepath.Join("SPT_Runtime", "SPTarkov.Common.dll"),
	} {
		maj, min, build, _, err := readPEFileVersion(filepath.Join(sptRoot, rel))
		if err == nil && (maj > 0 || min > 0 || build > 0) {
			info.Version = fmt.Sprintf("%d.%d.%d", maj, min, build)
			break
		}
	}

	if _, _, _, rev, err := readPEFileVersion(filepath.Join(sptRoot, "EscapeFromTarkov.exe")); err == nil && rev > 0 {
		info.EftBuild = strconv.Itoa(int(rev))
	} else {
		info.EftBuild = readCoreJsonEftBuild(sptRoot)
	}

	return info
}

func readCoreJsonEftBuild(sptRoot string) string {
	raw, err := os.ReadFile(filepath.Join(sptRoot, "SPT_Runtime", "SPT_Data", "configs", "core.json"))
	if err != nil {
		return ""
	}
	var doc struct {
		CompatibleTarkovVersion string `json:"compatibleTarkovVersion"`
	}
	if err := json.Unmarshal(raw, &doc); err != nil {
		return ""
	}
	parts := strings.Split(strings.TrimSpace(doc.CompatibleTarkovVersion), ".")
	if len(parts) == 0 {
		return ""
	}
	last := strings.TrimSpace(parts[len(parts)-1])
	if _, err := strconv.Atoi(last); err != nil {
		return ""
	}
	return last
}

// readPEFileVersion parses VS_FIXEDFILEINFO from a Windows PE .rsrc section using stdlib debug/pe.
func readPEFileVersion(path string) (major, minor, build, rev uint16, err error) {
	f, err := pe.Open(path)
	if err != nil {
		return 0, 0, 0, 0, err
	}
	defer func() { _ = f.Close() }()

	sec := f.Section(".rsrc")
	if sec == nil {
		return 0, 0, 0, 0, errors.New("no .rsrc section")
	}

	data, err := io.ReadAll(io.LimitReader(sec.Open(), maxPEResourceReadBytes))
	if err != nil {
		return 0, 0, 0, 0, err
	}
	return parseVSFixedFileInfo(data)
}

func parseVSFixedFileInfo(data []byte) (major, minor, build, rev uint16, err error) {
	// VS_FIXEDFILEINFO signature 0xFEEF04BD (little-endian).
	sig := []byte{0xbd, 0x04, 0xef, 0xfe}
	offset := 0
	for {
		idx := bytes.Index(data[offset:], sig)
		if idx < 0 {
			return 0, 0, 0, 0, errors.New("VS_FIXEDFILEINFO signature not found")
		}
		pos := offset + idx
		if pos+24 <= len(data) {
			strucVer := binary.LittleEndian.Uint32(data[pos+4 : pos+8])
			if strucVer == 0x00010000 {
				fileVerMS := binary.LittleEndian.Uint32(data[pos+8 : pos+12])
				fileVerLS := binary.LittleEndian.Uint32(data[pos+12 : pos+16])
				return uint16(fileVerMS >> 16), uint16(fileVerMS & 0xffff),
					uint16(fileVerLS >> 16), uint16(fileVerLS & 0xffff), nil
			}
		}
		offset = pos + 4
		if offset >= len(data) {
			return 0, 0, 0, 0, errors.New("VS_FIXEDFILEINFO structure invalid")
		}
	}
}

func (e *SyncEngine) FetchServerHealth(ctx context.Context, serverURL string) (ServerHealthResponse, error) {
	base := strings.TrimRight(strings.TrimSpace(serverURL), "/")
	if base == "" {
		return ServerHealthResponse{}, errors.New("serverUrl is empty")
	}
	req, err := http.NewRequestWithContext(ctx, http.MethodGet, base+"/ebifetch/api/health", nil)
	if err != nil {
		return ServerHealthResponse{}, err
	}
	resp, err := e.http.Do(req)
	if err != nil {
		return ServerHealthResponse{}, err
	}
	defer func() { _ = resp.Body.Close() }()
	if resp.StatusCode != http.StatusOK {
		return ServerHealthResponse{}, fmt.Errorf("health endpoint returned HTTP %d", resp.StatusCode)
	}
	var health ServerHealthResponse
	if err := json.NewDecoder(io.LimitReader(resp.Body, 256*1024)).Decode(&health); err != nil {
		return ServerHealthResponse{}, fmt.Errorf("decoding health response: %w", err)
	}
	return health, nil
}

func EvaluateSptUpdate(local LocalSptInfo, health *ServerHealthResponse, allowedDownloadPrefix string) SptUpdateStatus {
	if allowedDownloadPrefix == "" {
		allowedDownloadPrefix = defaultSptDownloadPrefix
	}
	st := SptUpdateStatus{
		LocalVersion:  local.Version,
		LocalEftBuild: local.EftBuild,
	}
	if health == nil || strings.TrimSpace(health.SptVersion) == "" {
		return st
	}

	serverVer := strings.TrimPrefix(strings.TrimPrefix(strings.TrimSpace(health.SptVersion), "v"), "V")
	st.ServerVersion = serverVer

	if local.Version == "" {
		st.Reason = "Could not detect local SPT version (SPT core DLL missing)."
		return st
	}

	serverSem, okS := parseSemver3(serverVer)
	localSem, okL := parseSemver3(local.Version)
	if !okS || !okL {
		st.Reason = fmt.Sprintf("Cannot compare local SPT %s with server SPT %s.", local.Version, serverVer)
		return st
	}
	cmp, _ := compareSemver3(serverVer, local.Version)
	if cmp == 0 {
		st.UpToDate = true
		return st
	}
	if cmp < 0 {
		st.Reason = fmt.Sprintf("Local SPT (%s) is newer than server (%s); automatic downgrade is disabled.", local.Version, serverVer)
		return st
	}
	if serverSem[0] != localSem[0] {
		st.Reason = fmt.Sprintf("Major SPT upgrade (%s -> %s) requires a fresh SPT install — do not extract over your existing folder.", local.Version, serverVer)
		return st
	}

	rel := health.SptRelease
	if rel == nil {
		st.Reason = fmt.Sprintf("Server runs SPT %s, but release metadata is unavailable on the server.", serverVer)
		return st
	}
	if !strings.EqualFold(strings.TrimSpace(rel.Version), serverVer) {
		st.Reason = fmt.Sprintf("Server release metadata version (%s) does not match server SPT (%s).", rel.Version, serverVer)
		return st
	}
	if !isAllowedSptDownloadURL(rel.DownloadUrl, allowedDownloadPrefix) {
		st.Reason = "Server advertised an untrusted SPT download URL."
		return st
	}
	if !isValidSHA256Hex(rel.Sha256) {
		st.Reason = "Server release metadata is missing a valid SHA-256 digest."
		return st
	}
	if rel.Size <= 0 || rel.Size > maxSptArchiveBytes {
		st.Reason = "Server release archive size is out of expected bounds."
		return st
	}

	if local.EftBuild == "" {
		st.Reason = "Could not detect local EscapeFromTarkov.exe build version."
		return st
	}
	if !strings.EqualFold(strings.TrimSpace(local.EftBuild), strings.TrimSpace(rel.EftBuild)) {
		st.Reason = fmt.Sprintf("SPT %s requires EFT build %s (your install is %s). Update EFT or run the SPT Installer.", serverVer, rel.EftBuild, local.EftBuild)
		return st
	}

	relCopy := *rel
	relCopy.Sha256 = strings.ToLower(strings.TrimSpace(relCopy.Sha256))
	st.CanUpdate = true
	st.Release = &relCopy
	return st
}

func (e *SyncEngine) UpdateSPT(ctx context.Context, serverURL string, emit func(SyncEvent)) (SptUpdateResult, error) {
	send := func(ev SyncEvent) {
		if emit != nil {
			emit(ev)
		}
	}

	send(SyncEvent{Type: "progress", Phase: "Checking server SPT version..."})
	local := DetectLocalSPT(e.sptRoot)
	health, err := e.FetchServerHealth(ctx, serverURL)
	if err != nil {
		return SptUpdateResult{}, fmt.Errorf("checking server health: %w", err)
	}

	status := EvaluateSptUpdate(local, &health, e.sptDownloadPrefix)
	if !status.CanUpdate || status.Release == nil {
		if status.UpToDate {
			return SptUpdateResult{}, fmt.Errorf("SPT is already up to date (%s)", local.Version)
		}
		if status.Reason != "" {
			return SptUpdateResult{}, errors.New(status.Reason)
		}
		return SptUpdateResult{}, errors.New("SPT update is not available")
	}

	if err := checkSptFilesWritable(e.sptRoot); err != nil {
		return SptUpdateResult{}, err
	}

	rel := status.Release
	tmpArchive := filepath.Join(e.sptRoot, sptTempArchiveName)
	defer func() { _ = os.Remove(tmpArchive) }()

	// Step 1: Download .7z archive and compute SHA-256 on the fly.
	actualSha, err := e.downloadSptArchive(ctx, rel, tmpArchive, send)
	if err != nil {
		return SptUpdateResult{}, err
	}
	if !strings.EqualFold(actualSha, rel.Sha256) {
		return SptUpdateResult{}, fmt.Errorf("SHA-256 verification failed for %s (expected %s, got %s)", rel.FileName, rel.Sha256[:12], actualSha[:12])
	}

	// Step 2: Extract verified SPT files safely over sptRoot.
	updated, skippedCfg, skippedOther, err := extractSptArchive(ctx, tmpArchive, e.sptRoot, rel.Version, send)
	if err != nil {
		return SptUpdateResult{}, err
	}

	after := DetectLocalSPT(e.sptRoot)
	if after.Version != "" && !strings.EqualFold(after.Version, rel.Version) {
		return SptUpdateResult{}, fmt.Errorf("extraction finished, but local SPT version is %s instead of %s", after.Version, rel.Version)
	}

	return SptUpdateResult{
		FromVersion:    local.Version,
		ToVersion:      rel.Version,
		UpdatedFiles:   updated,
		SkippedConfigs: skippedCfg,
		SkippedOther:   skippedOther,
	}, nil
}

func checkSptFilesWritable(sptRoot string) error {
	candidates := []string{
		filepath.Join(sptRoot, "BepInEx", "plugins", "sptushonka", "SPTushonka.Core.dll"),
		filepath.Join(sptRoot, "BepInEx", "plugins", "spt", "spt-core.dll"),
		filepath.Join(sptRoot, "winhttp.dll"),
	}
	if runtime.GOOS == "windows" {
		candidates = append(candidates, filepath.Join(sptRoot, "SPT_Runtime", "SPT.Launcher.exe"))
	} else {
		candidates = append(candidates, filepath.Join(sptRoot, "SPT_Runtime", "SPT.Launcher.Linux"))
	}

	for _, p := range candidates {
		info, err := os.Stat(p)
		if err != nil || info.IsDir() {
			continue
		}
		f, err := os.OpenFile(p, os.O_RDWR, 0)
		if err != nil {
			return fmt.Errorf("cannot write %s (%v) — close Escape From Tarkov and SPT Launcher first", filepath.Base(p), err)
		}
		_ = f.Close()
	}
	return nil
}

func (e *SyncEngine) downloadSptArchive(
	ctx context.Context,
	rel *SptReleaseMetadata,
	destPath string,
	send func(SyncEvent),
) (string, error) {
	client := e.externalHTTP
	if client == nil {
		client = NewExternalHTTPClient()
	}

	req, err := http.NewRequestWithContext(ctx, http.MethodGet, rel.DownloadUrl, nil)
	if err != nil {
		return "", err
	}
	req.Header.Set("User-Agent", "EbiFetch/"+ebifetchUIVersion)

	resp, err := client.Do(req)
	if err != nil {
		return "", fmt.Errorf("downloading %s: %w", rel.FileName, err)
	}
	defer func() { _ = resp.Body.Close() }()
	if resp.StatusCode != http.StatusOK {
		return "", fmt.Errorf("downloading %s: HTTP %d", rel.FileName, resp.StatusCode)
	}

	out, err := os.OpenFile(destPath, os.O_CREATE|os.O_WRONLY|os.O_TRUNC, 0o644)
	if err != nil {
		return "", fmt.Errorf("creating temp archive: %w", err)
	}
	defer func() { _ = out.Close() }()

	totalBytes := rel.Size
	if totalBytes <= 0 && resp.ContentLength > 0 {
		totalBytes = resp.ContentLength
	}
	totalMB := int((totalBytes + (1024*1024 - 1)) / (1024 * 1024))
	if totalMB < 1 {
		totalMB = 1
	}

	hasher := sha256.New()
	mw := io.MultiWriter(out, hasher)
	buf := make([]byte, 128*1024)
	var downloaded int64
	var lastReported int64

	send(SyncEvent{
		Type:      "progress",
		Phase:     fmt.Sprintf("Downloading SPT %s (MB)...", rel.Version),
		Completed: 0,
		Total:     totalMB,
		File:      rel.FileName,
	})

	for {
		if err := ctx.Err(); err != nil {
			return "", err
		}
		n, readErr := resp.Body.Read(buf)
		if n > 0 {
			downloaded += int64(n)
			if downloaded > maxSptArchiveBytes {
				return "", errors.New("SPT archive exceeded 1 GiB safety cap")
			}
			if _, werr := mw.Write(buf[:n]); werr != nil {
				return "", fmt.Errorf("writing temp archive: %w", werr)
			}
			if downloaded-lastReported >= 2*1024*1024 {
				lastReported = downloaded
				doneMB := int(downloaded / (1024 * 1024))
				if doneMB > totalMB {
					doneMB = totalMB
				}
				send(SyncEvent{
					Type:      "progress",
					Phase:     fmt.Sprintf("Downloading SPT %s (MB)...", rel.Version),
					Completed: doneMB,
					Total:     totalMB,
					File:      rel.FileName,
				})
			}
		}
		if readErr == io.EOF {
			break
		}
		if readErr != nil {
			return "", fmt.Errorf("reading %s: %w", rel.FileName, readErr)
		}
	}

	if err := out.Close(); err != nil {
		return "", err
	}

	send(SyncEvent{
		Type:      "progress",
		Phase:     fmt.Sprintf("Verifying SHA-256 for SPT %s...", rel.Version),
		Completed: totalMB,
		Total:     totalMB,
		File:      rel.FileName,
	})
	return hex.EncodeToString(hasher.Sum(nil)), nil
}

func extractSptArchive(
	ctx context.Context,
	archivePath string,
	sptRoot string,
	targetVersion string,
	send func(SyncEvent),
) (updated int, skippedConfigs int, skippedOther int, err error) {
	zr, err := sevenzip.OpenReader(archivePath)
	if err != nil {
		return 0, 0, 0, fmt.Errorf("opening .7z archive: %w", err)
	}
	defer func() { _ = zr.Close() }()

	wrapperPrefix := detectArchiveWrapperPrefix(zr.File)

	type plannedEntry struct {
		file          *sevenzip.File
		relPath       string
		seedIfMissing bool
	}

	planned := make([]plannedEntry, 0, len(zr.File))
	for _, f := range zr.File {
		fi := f.FileInfo()
		if fi.IsDir() || fi.Mode()&os.ModeSymlink != 0 {
			continue
		}
		rel := normalizeRelPath(f.Name)
		if wrapperPrefix != "" && strings.HasPrefix(strings.ToLower(rel), strings.ToLower(wrapperPrefix)) {
			rel = rel[len(wrapperPrefix):]
		}
		allowed, seedOnly := isAllowedSptArchivePath(rel)
		if !allowed {
			skippedOther++
			continue
		}
		planned = append(planned, plannedEntry{
			file:          f,
			relPath:       rel,
			seedIfMissing: seedOnly,
		})
	}

	if len(planned) == 0 {
		return 0, 0, skippedOther, errors.New("archive contained no valid SPT files")
	}

	total := len(planned)
	send(SyncEvent{
		Type:      "progress",
		Phase:     fmt.Sprintf("Extracting SPT %s...", targetVersion),
		Completed: 0,
		Total:     total,
	})

	cleanRoot := filepath.Clean(sptRoot)
	for i, item := range planned {
		if err := ctx.Err(); err != nil {
			return updated, skippedConfigs, skippedOther, err
		}

		dst, err := safeJoinUnderRoot(cleanRoot, item.relPath)
		if err != nil {
			skippedOther++
			continue
		}

		if item.seedIfMissing {
			if _, statErr := os.Stat(dst); statErr == nil {
				skippedConfigs++
				continue
			}
		}

		if err := extractSingle7zFile(item.file, dst, item.relPath); err != nil {
			return updated, skippedConfigs, skippedOther, fmt.Errorf("extracting %s: %w", item.relPath, err)
		}
		updated++

		if i == total-1 || (i+1)%25 == 0 {
			send(SyncEvent{
				Type:      "progress",
				Phase:     fmt.Sprintf("Extracting SPT %s...", targetVersion),
				Completed: i + 1,
				Total:     total,
				File:      item.relPath,
			})
		}
	}

	return updated, skippedConfigs, skippedOther, nil
}

func extractSingle7zFile(f *sevenzip.File, dst string, relPath string) error {
	if err := os.MkdirAll(filepath.Dir(dst), 0o755); err != nil {
		return err
	}

	rc, err := f.Open()
	if err != nil {
		return err
	}
	defer func() { _ = rc.Close() }()

	tmp, err := os.CreateTemp(filepath.Dir(dst), ".ebifetch-spt-*.tmp")
	if err != nil {
		return err
	}
	tmpName := tmp.Name()
	cleanupTmp := true
	defer func() {
		if cleanupTmp {
			_ = os.Remove(tmpName)
		}
	}()

	if _, err := io.Copy(tmp, rc); err != nil {
		_ = tmp.Close()
		return err
	}
	if err := tmp.Close(); err != nil {
		return err
	}

	perm := os.FileMode(0o644)
	lower := strings.ToLower(relPath)
	if f.FileInfo().Mode()&0o111 != 0 ||
		lower == "spt_runtime/spt.launcher.linux" ||
		lower == "spt_runtime/spt.server.linux" {
		perm = 0o755
	}
	_ = os.Chmod(tmpName, perm)

	if err := os.Rename(tmpName, dst); err != nil {
		// Windows fallback if destination is busy or exists with restrictive attributes.
		oldPath := dst + oldFileSuffix
		_ = os.Remove(oldPath)
		_ = os.Rename(dst, oldPath)
		if err2 := os.Rename(tmpName, dst); err2 != nil {
			return err2
		}
		_ = os.Remove(oldPath)
	}
	cleanupTmp = false
	return nil
}

func detectArchiveWrapperPrefix(files []*sevenzip.File) string {
	var top string
	for _, f := range files {
		if f.FileInfo().IsDir() {
			continue
		}
		norm := normalizeRelPath(f.Name)
		if norm == "" {
			continue
		}
		parts := strings.SplitN(norm, "/", 2)
		if len(parts) < 2 {
			return ""
		}
		first := parts[0]
		if strings.EqualFold(first, "BepInEx") || strings.EqualFold(first, "SPT_Runtime") {
			return ""
		}
		if top == "" {
			top = first
		} else if !strings.EqualFold(top, first) {
			return ""
		}
	}
	if top == "" {
		return ""
	}
	return top + "/"
}

func isAllowedSptArchivePath(norm string) (allowed bool, seedIfMissing bool) {
	if norm == "" || strings.Contains(norm, "..") || strings.ContainsRune(norm, 0) || strings.ContainsRune(norm, ':') {
		return false, false
	}
	lower := strings.ToLower(norm)
	base := strings.ToLower(filepath.Base(norm))
	if strings.HasPrefix(base, "license") || strings.HasPrefix(base, "readme") {
		return false, false
	}

	switch lower {
	case ".doorstop_version", "doorstop_config.ini", "winhttp.dll",
		"bepinex/patchers/spt-prepatch.dll", "bepinex/patchers/sptushonka-prepatch.dll":
		return true, false
	}
	if strings.HasPrefix(lower, "bepinex/core/") ||
		strings.HasPrefix(lower, "bepinex/plugins/spt/") ||
		strings.HasPrefix(lower, "bepinex/plugins/sptushonka/") {
		return true, false
	}
	if strings.HasPrefix(lower, "bepinex/config/") {
		return true, true
	}
	if strings.HasPrefix(lower, "spt_runtime/") {
		if lower == "spt_runtime/user" || strings.HasPrefix(lower, "spt_runtime/user/") {
			return false, false
		}
		return true, false
	}
	return false, false
}

func safeJoinUnderRoot(cleanRoot string, relPath string) (string, error) {
	dst := filepath.Clean(filepath.Join(cleanRoot, filepath.FromSlash(relPath)))
	relCheck, err := filepath.Rel(cleanRoot, dst)
	if err != nil || relCheck == ".." || strings.HasPrefix(relCheck, ".."+string(filepath.Separator)) || filepath.IsAbs(relCheck) {
		return "", fmt.Errorf("unsafe archive path %q", relPath)
	}
	return dst, nil
}

func isAllowedSptDownloadURL(rawURL string, allowedPrefix string) bool {
	trimmed := strings.TrimSpace(rawURL)
	if !strings.HasPrefix(strings.ToLower(trimmed), strings.ToLower(allowedPrefix)) {
		return false
	}
	u, err := url.Parse(trimmed)
	if err != nil || u.Host == "" {
		return false
	}
	return strings.EqualFold(u.Scheme, "https") || strings.HasPrefix(strings.ToLower(allowedPrefix), "http://127.0.0.1")
}

func isValidSHA256Hex(s string) bool {
	trimmed := strings.TrimSpace(s)
	if len(trimmed) != 64 {
		return false
	}
	_, err := hex.DecodeString(trimmed)
	return err == nil
}

func parseSemver3(raw string) ([3]int, bool) {
	trimmed := strings.TrimPrefix(strings.TrimPrefix(strings.TrimSpace(raw), "v"), "V")
	parts := strings.Split(trimmed, ".")
	if len(parts) != 3 {
		return [3]int{}, false
	}
	var out [3]int
	for i, p := range parts {
		v, err := strconv.Atoi(p)
		if err != nil || v < 0 {
			return [3]int{}, false
		}
		out[i] = v
	}
	return out, true
}

func compareSemver3(a, b string) (int, bool) {
	va, okA := parseSemver3(a)
	vb, okB := parseSemver3(b)
	if !okA || !okB {
		return 0, false
	}
	for i := 0; i < 3; i++ {
		if va[i] < vb[i] {
			return -1, true
		}
		if va[i] > vb[i] {
			return 1, true
		}
	}
	return 0, true
}
