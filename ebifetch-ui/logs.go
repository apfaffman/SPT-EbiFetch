package main

import (
	"bytes"
	"compress/gzip"
	"context"
	"errors"
	"fmt"
	"io"
	"mime/multipart"
	"net/http"
	"net/textproto"
	"net/url"
	"os"
	"path/filepath"
	"sort"
	"strings"
	"time"
)

const (
	maxLogReadBytes         = 8 * 1024 * 1024 // 8 MiB tail ceiling (under server's 10 MiB decompressed cap)
	maxTotalCompressedBytes = 1900 * 1024     // ~1.86 MiB budget under server's 2 MiB multipart cap
	minTailSliceBytes       = 256 * 1024      // 256 KiB floor when shrinking oversized logs
)

// UploadLogs compresses and uploads untouched BepInEx and Unity player logs to
// POST /ebifetch/api/logs/{profileId}. Because ebifetch-ui runs before SPT launches,
// LogOutput.log and Player.log still contain the full previous session (including crashes).
func (e *SyncEngine) UploadLogs(ctx context.Context, prefs ClientPrefs, uploadToken string) ([]string, error) {
	base := normalizeServerURL(prefs.ServerUrl)
	profileID := strings.TrimSpace(prefs.ProfileId)
	if base == "" {
		return nil, errors.New("serverUrl is required")
	}
	if profileID == "" {
		return nil, errors.New("profileId is required")
	}

	bepRoot := filepath.Join(e.sptRoot, "BepInEx")
	playerLogPath := ResolvePlayerLogPath(e.sptRoot)

	type attachment struct {
		partName string
		data     []byte
	}
	var attachments []attachment
	remainingBudget := maxTotalCompressedBytes

	addFile := func(path, partName string) {
		if path == "" || remainingBudget <= 0 {
			return
		}
		gz, ok := tryGzipLogFileWithinBudget(path, remainingBudget)
		if ok {
			attachments = append(attachments, attachment{partName: partName, data: gz})
			remainingBudget -= len(gz)
		}
	}

	// Prioritize active session logs first, then previous-session logs, staying under the server's 2 MiB cap.
	addFile(filepath.Join(bepRoot, "LogOutput.log"), "LogOutput.log.gz")
	if playerLogPath != "" {
		addFile(playerLogPath, "Player.log.gz")
	}
	addFile(filepath.Join(bepRoot, "LogOutput-prev.log"), "LogOutput-prev.log.gz")
	if playerLogPath != "" {
		addFile(filepath.Join(filepath.Dir(playerLogPath), "Player-prev.log"), "Player-prev.log.gz")
	}

	if len(attachments) == 0 {
		return nil, nil
	}

	var body bytes.Buffer
	writer := multipart.NewWriter(&body)
	for _, att := range attachments {
		h := make(textproto.MIMEHeader)
		h.Set("Content-Disposition", fmt.Sprintf(`form-data; name="file"; filename="%s"`, att.partName))
		h.Set("Content-Type", "application/gzip")
		part, err := writer.CreatePart(h)
		if err != nil {
			return nil, err
		}
		if _, err := part.Write(att.data); err != nil {
			return nil, err
		}
	}
	if err := writer.Close(); err != nil {
		return nil, err
	}

	endpoint := base + "/ebifetch/api/logs/" + url.PathEscape(profileID)
	req, err := http.NewRequestWithContext(ctx, http.MethodPost, endpoint, &body)
	if err != nil {
		return nil, err
	}
	req.Header.Set("Content-Type", writer.FormDataContentType())
	if tok := strings.TrimSpace(uploadToken); tok != "" {
		req.Header.Set("X-EbiFetch-Token", tok)
	}

	resp, err := e.http.Do(req)
	if err != nil {
		return nil, fmt.Errorf("uploading logs to %s: %w", base, err)
	}
	defer func() { _ = resp.Body.Close() }()

	if resp.StatusCode < 200 || resp.StatusCode >= 300 {
		msg, _ := io.ReadAll(io.LimitReader(resp.Body, 4096))
		return nil, fmt.Errorf("log upload failed (HTTP %d): %s", resp.StatusCode, strings.TrimSpace(string(msg)))
	}

	names := make([]string, 0, len(attachments))
	for _, att := range attachments {
		names = append(names, att.partName)
	}
	return names, nil
}

// ResolvePlayerLogPath locates EscapeFromTarkov's Player.log across native Windows and
// Linux/Proton Wine prefixes (including LauncherSettings.json's LinuxSettings.PrefixPath).
func ResolvePlayerLogPath(sptRoot string) string {
	const relSubpath = "AppData/LocalLow/Battlestate Games/EscapeFromTarkov/Player.log"

	// 1. Native Windows LOCALAPPDATA / USERPROFILE.
	if localApp := strings.TrimSpace(os.Getenv("LOCALAPPDATA")); localApp != "" {
		appData := filepath.Dir(filepath.Clean(localApp))
		cand := filepath.Join(appData, "LocalLow", "Battlestate Games", "EscapeFromTarkov", "Player.log")
		if fileExists(cand) {
			return cand
		}
	}
	if userProf := strings.TrimSpace(os.Getenv("USERPROFILE")); userProf != "" {
		cand := filepath.Join(userProf, filepath.FromSlash(relSubpath))
		if fileExists(cand) {
			return cand
		}
	}

	// 2. Linux / Wine / Proton prefix candidates.
	var prefixes []string
	addPrefix := func(p string) {
		if t := strings.TrimSpace(p); t != "" {
			prefixes = append(prefixes, t)
		}
	}

	launcher := ReadLauncherDefaults(sptRoot)
	addPrefix(launcher.PrefixPath)
	addPrefix(os.Getenv("WINEPREFIX"))
	if compat := strings.TrimSpace(os.Getenv("STEAM_COMPAT_DATA_PATH")); compat != "" {
		addPrefix(filepath.Join(compat, "pfx"))
		addPrefix(compat)
	}

	if absRoot, err := filepath.Abs(sptRoot); err == nil {
		dir := absRoot
		for depth := 0; depth < 6; depth++ {
			addPrefix(dir)
			addPrefix(filepath.Join(dir, "pfx"))
			addPrefix(filepath.Join(dir, "prefix"))
			addPrefix(filepath.Join(dir, "wineprefix"))
			parent := filepath.Dir(dir)
			if parent == dir {
				break
			}
			dir = parent
		}
	}

	type foundFile struct {
		path    string
		modTime time.Time
	}
	var found []foundFile
	visited := make(map[string]struct{})

	for _, pfx := range prefixes {
		driveC := filepath.Join(pfx, "drive_c")
		absDriveC, err := filepath.Abs(driveC)
		if err != nil {
			continue
		}
		key := strings.ToLower(absDriveC)
		if _, seen := visited[key]; seen {
			continue
		}
		visited[key] = struct{}{}

		usersDir := filepath.Join(absDriveC, "users")
		entries, err := os.ReadDir(usersDir)
		if err != nil {
			continue
		}
		for _, ent := range entries {
			if !ent.IsDir() || strings.EqualFold(ent.Name(), "Public") {
				continue
			}
			cand := filepath.Join(usersDir, ent.Name(), filepath.FromSlash(relSubpath))
			if info, statErr := os.Stat(cand); statErr == nil && !info.IsDir() {
				found = append(found, foundFile{path: cand, modTime: info.ModTime()})
			}
		}
	}

	if len(found) == 0 {
		return ""
	}
	sort.Slice(found, func(i, j int) bool { return found[i].modTime.After(found[j].modTime) })
	return found[0].path
}

func fileExists(p string) bool {
	info, err := os.Stat(p)
	return err == nil && !info.IsDir()
}

func tryGzipLogFileWithinBudget(path string, maxCompressedBytes int) ([]byte, bool) {
	if maxCompressedBytes <= 0 {
		return nil, false
	}
	info, err := os.Stat(path)
	if err != nil || info.IsDir() || info.Size() == 0 {
		return nil, false
	}
	tailLimit := min(int64(maxLogReadBytes), info.Size())
	for {
		gz, ok := tryGzipLogFileTail(path, tailLimit)
		if !ok {
			return nil, false
		}
		if len(gz) <= maxCompressedBytes {
			return gz, true
		}
		if tailLimit <= minTailSliceBytes {
			return nil, false
		}
		tailLimit /= 2
		if tailLimit < minTailSliceBytes {
			tailLimit = minTailSliceBytes
		}
	}
}

func tryGzipLogFileTail(path string, maxUncompressedBytes int64) ([]byte, bool) {
	f, err := os.Open(path)
	if err != nil {
		return nil, false
	}
	defer func() { _ = f.Close() }()

	info, err := f.Stat()
	if err != nil || info.IsDir() || info.Size() == 0 {
		return nil, false
	}
	if info.Size() > maxUncompressedBytes {
		if _, err := f.Seek(-maxUncompressedBytes, io.SeekEnd); err != nil {
			return nil, false
		}
	}

	var buf bytes.Buffer
	gz, err := gzip.NewWriterLevel(&buf, gzip.DefaultCompression)
	if err != nil {
		return nil, false
	}
	if _, err := io.Copy(gz, f); err != nil {
		_ = gz.Close()
		return nil, false
	}
	if err := gz.Close(); err != nil {
		return nil, false
	}
	return buf.Bytes(), buf.Len() > 0
}
