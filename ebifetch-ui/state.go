package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"sort"
	"strings"
	"sync"
)

const (
	prefsFileName  = "ebifetch-prefs.json"
	ledgerFileName = ".ebifetch-ledger.json"
)

// ClientPrefs matches EbiFetch.Client's ebifetch-prefs.json schema exactly.
type ClientPrefs struct {
	ServerUrl           string   `json:"serverUrl"`
	ProfileId           string   `json:"profileId"`
	UploadLogs          bool     `json:"uploadLogs"`
	UploadToken         string   `json:"uploadToken,omitempty"`
	EnabledOptionalMods []string `json:"enabledOptionalMods"`
}

// ClientLedger matches EbiFetch.Client's .ebifetch-ledger.json schema exactly.
type ClientLedger struct {
	SchemaVersion   int               `json:"schemaVersion"`
	InstalledHashes map[string]string `json:"installedHashes"`
	OriginalHashes  map[string]string `json:"originalHashes"`
	ManagedFiles    []string          `json:"managedFiles"`
}

// StateStore performs thread-safe atomic reads and writes on BepInEx/config state files.
type StateStore struct {
	mu        sync.Mutex
	configDir string
}

func NewStateStore(sptRoot string) *StateStore {
	return &StateStore{
		configDir: filepath.Join(sptRoot, "BepInEx", "config"),
	}
}

func (s *StateStore) PrefsPath() string  { return filepath.Join(s.configDir, prefsFileName) }
func (s *StateStore) LedgerPath() string { return filepath.Join(s.configDir, ledgerFileName) }

func (s *StateStore) LoadPrefs() (ClientPrefs, error) {
	s.mu.Lock()
	defer s.mu.Unlock()

	raw, err := os.ReadFile(s.PrefsPath())
	if err != nil {
		if errors.Is(err, os.ErrNotExist) {
			return ClientPrefs{EnabledOptionalMods: []string{}}, nil
		}
		return ClientPrefs{}, err
	}

	var p ClientPrefs
	if err := json.Unmarshal(raw, &p); err != nil {
		return ClientPrefs{EnabledOptionalMods: []string{}}, nil
	}
	p.ServerUrl = strings.TrimRight(strings.TrimSpace(p.ServerUrl), "/")
	p.ProfileId = strings.TrimSpace(p.ProfileId)
	p.UploadToken = strings.TrimSpace(p.UploadToken)
	p.EnabledOptionalMods = normalizeDistinct(p.EnabledOptionalMods)
	return p, nil
}

func (s *StateStore) SavePrefs(p ClientPrefs) error {
	s.mu.Lock()
	defer s.mu.Unlock()

	clean := ClientPrefs{
		ServerUrl:           strings.TrimRight(strings.TrimSpace(p.ServerUrl), "/"),
		ProfileId:           strings.TrimSpace(p.ProfileId),
		UploadLogs:          p.UploadLogs,
		UploadToken:         strings.TrimSpace(p.UploadToken),
		EnabledOptionalMods: normalizeDistinct(p.EnabledOptionalMods),
	}
	return writeJSONAtomically(s.PrefsPath(), clean)
}

func (s *StateStore) LoadLedger() (ClientLedger, error) {
	s.mu.Lock()
	defer s.mu.Unlock()

	raw, err := os.ReadFile(s.LedgerPath())
	if err != nil {
		if errors.Is(err, os.ErrNotExist) {
			return ClientLedger{SchemaVersion: 1, ManagedFiles: []string{}}, nil
		}
		return ClientLedger{}, err
	}

	var l ClientLedger
	if err := json.Unmarshal(raw, &l); err != nil {
		return ClientLedger{}, err
	}
	if l.SchemaVersion < 1 || l.SchemaVersion > 2 {
		return ClientLedger{}, fmt.Errorf("unsupported ownership ledger version %d", l.SchemaVersion)
	}
	l.ManagedFiles = normalizePaths(l.ManagedFiles)
	return l, nil
}

func (s *StateStore) saveOwnership(l ClientLedger, managed []string) error {
	s.mu.Lock()
	defer s.mu.Unlock()
	l.SchemaVersion = 2
	if l.InstalledHashes == nil {
		l.InstalledHashes = map[string]string{}
	}
	if l.OriginalHashes == nil {
		l.OriginalHashes = map[string]string{}
	}
	l.ManagedFiles = normalizePaths(managed)
	return writeJSONAtomically(s.LedgerPath(), l)
}

func writeJSONAtomically(target string, v any) error {
	if err := os.MkdirAll(filepath.Dir(target), 0o755); err != nil {
		return err
	}
	data, err := json.MarshalIndent(v, "", "  ")
	if err != nil {
		return err
	}
	data = append(data, '\n')

	tmp, err := os.CreateTemp(filepath.Dir(target), ".ebifetch-*.tmp")
	if err != nil {
		return err
	}
	tmpName := tmp.Name()
	if _, err := tmp.Write(data); err != nil {
		_ = tmp.Close()
		_ = os.Remove(tmpName)
		return err
	}
	if err := tmp.Close(); err != nil {
		_ = os.Remove(tmpName)
		return err
	}
	if err := os.Rename(tmpName, target); err != nil {
		_ = os.Remove(tmpName)
		return fmt.Errorf("committing %s: %w", filepath.Base(target), err)
	}
	return nil
}

func normalizeDistinct(items []string) []string {
	seen := make(map[string]struct{}, len(items))
	out := make([]string, 0, len(items))
	for _, raw := range items {
		t := strings.TrimSpace(raw)
		if t == "" {
			continue
		}
		key := strings.ToLower(t)
		if _, ok := seen[key]; ok {
			continue
		}
		seen[key] = struct{}{}
		out = append(out, t)
	}
	sort.Slice(out, func(i, j int) bool {
		return strings.ToLower(out[i]) < strings.ToLower(out[j])
	})
	return out
}

func normalizePaths(items []string) []string {
	seen := make(map[string]struct{}, len(items))
	out := make([]string, 0, len(items))
	for _, raw := range items {
		norm := normalizeRelPath(raw)
		if norm == "" {
			continue
		}
		key := strings.ToLower(norm)
		if _, ok := seen[key]; ok {
			continue
		}
		seen[key] = struct{}{}
		out = append(out, norm)
	}
	sort.Slice(out, func(i, j int) bool {
		return strings.ToLower(out[i]) < strings.ToLower(out[j])
	})
	return out
}

func normalizeRelPath(p string) string {
	return strings.TrimLeft(strings.ReplaceAll(strings.TrimSpace(p), "\\", "/"), "/")
}

// LauncherDefaults holds auto-discovered settings from SPT's LauncherSettings.json.
type LauncherDefaults struct {
	ServerUrl  string
	ProfileId  string
	PrefixPath string
}

type launcherSettingsFile struct {
	Servers []struct {
		Name      string `json:"Name"`
		IpAddress string `json:"IpAddress"`
		ServerId  string `json:"ServerId"`
	} `json:"Servers"`
	Server *struct {
		Url string `json:"Url"`
	} `json:"Server"`
	PreferredProfile *struct {
		ServerId  string `json:"ServerId"`
		ProfileId string `json:"ProfileId"`
	} `json:"PreferredProfile"`
	LinuxSettings *struct {
		PrefixPath string `json:"PrefixPath"`
	} `json:"LinuxSettings"`
}

// ReadLauncherDefaults reads Server URL, Profile ID, and Linux Wine prefix from
// SPT_Runtime/user/Launcher/LauncherSettings.json (or SPT/user/Launcher/LauncherSettings.json).
func ReadLauncherDefaults(sptRoot string) LauncherDefaults {
	var out LauncherDefaults
	for _, serverDir := range []string{"SPT_Runtime", "SPT"} {
		settingsPath := filepath.Join(sptRoot, serverDir, "user", "Launcher", "LauncherSettings.json")
		raw, err := os.ReadFile(settingsPath)
		if err != nil {
			continue
		}

		var cfg launcherSettingsFile
		if err := json.Unmarshal(raw, &cfg); err != nil {
			continue
		}

		var preferredServerID string
		if cfg.PreferredProfile != nil {
			out.ProfileId = strings.TrimSpace(cfg.PreferredProfile.ProfileId)
			preferredServerID = strings.TrimSpace(cfg.PreferredProfile.ServerId)
		}

		if cfg.LinuxSettings != nil {
			out.PrefixPath = strings.TrimSpace(cfg.LinuxSettings.PrefixPath)
		}

		var rawAddr string
		if preferredServerID != "" {
			for _, srv := range cfg.Servers {
				if strings.TrimSpace(srv.ServerId) == preferredServerID && strings.TrimSpace(srv.IpAddress) != "" {
					rawAddr = strings.TrimSpace(srv.IpAddress)
					break
				}
			}
		}
		if rawAddr == "" && len(cfg.Servers) > 0 {
			rawAddr = strings.TrimSpace(cfg.Servers[0].IpAddress)
		}
		if rawAddr == "" && cfg.Server != nil {
			rawAddr = strings.TrimSpace(cfg.Server.Url)
		}
		if rawAddr == "" && out.ProfileId != "" {
			// Local SPT launcher installs leave Servers empty when connecting to localhost.
			rawAddr = "https://127.0.0.1:6969"
		}

		if rawAddr != "" {
			out.ServerUrl = normalizeServerURL(rawAddr)
		}
		return out
	}
	return out
}

func normalizeServerURL(raw string) string {
	trimmed := strings.TrimRight(strings.TrimSpace(raw), "/")
	if trimmed == "" {
		return ""
	}
	if !strings.Contains(trimmed, "://") {
		trimmed = "https://" + trimmed
	}
	return trimmed
}
