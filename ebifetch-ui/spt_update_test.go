package main

import (
	"bytes"
	"context"
	"crypto/sha256"
	"encoding/binary"
	"encoding/hex"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"strings"
	"testing"
)

func buildSyntheticPEWithVersion(maj, min, build, rev uint16) []byte {
	// Minimal valid PE32 file with a single ".rsrc" section containing VS_FIXEDFILEINFO.
	var rsrc bytes.Buffer
	_ = binary.Write(&rsrc, binary.LittleEndian, uint32(0xFEEF04BD)) // dwSignature
	_ = binary.Write(&rsrc, binary.LittleEndian, uint32(0x00010000)) // dwStrucVersion
	_ = binary.Write(&rsrc, binary.LittleEndian, (uint32(maj)<<16)|uint32(min))
	_ = binary.Write(&rsrc, binary.LittleEndian, (uint32(build)<<16)|uint32(rev))
	_ = binary.Write(&rsrc, binary.LittleEndian, (uint32(maj)<<16)|uint32(min))
	_ = binary.Write(&rsrc, binary.LittleEndian, (uint32(build)<<16)|uint32(rev))
	for rsrc.Len() < 0x200 {
		rsrc.WriteByte(0)
	}

	buf := make([]byte, 0x400)
	// DOS header
	buf[0] = 'M'
	buf[1] = 'Z'
	binary.LittleEndian.PutUint32(buf[0x3C:0x40], 0x80) // e_lfanew

	// PE signature + COFF header at 0x80
	copy(buf[0x80:0x84], []byte{'P', 'E', 0, 0})
	binary.LittleEndian.PutUint16(buf[0x84:0x86], 0x014C) // Machine: i386
	binary.LittleEndian.PutUint16(buf[0x86:0x88], 1)      // NumberOfSections
	binary.LittleEndian.PutUint16(buf[0x94:0x96], 0xE0)   // SizeOfOptionalHeader (PE32)

	// Optional header magic at 0x98
	binary.LittleEndian.PutUint16(buf[0x98:0x9A], 0x10B)    // PE32
	binary.LittleEndian.PutUint32(buf[0x98+92:0x98+96], 16) // NumberOfRvaAndSizes

	// Section header at 0x98 + 0xE0 = 0x178
	secOff := 0x178
	copy(buf[secOff:secOff+8], []byte(".rsrc\x00\x00\x00"))
	binary.LittleEndian.PutUint32(buf[secOff+8:secOff+12], uint32(rsrc.Len()))  // VirtualSize
	binary.LittleEndian.PutUint32(buf[secOff+12:secOff+16], 0x1000)             // VirtualAddress
	binary.LittleEndian.PutUint32(buf[secOff+16:secOff+20], uint32(rsrc.Len())) // SizeOfRawData
	binary.LittleEndian.PutUint32(buf[secOff+20:secOff+24], 0x200)              // PointerToRawData

	copy(buf[0x200:], rsrc.Bytes())
	return buf
}

func TestDetectLocalSPT_ReadsPEVersions(t *testing.T) {
	root := t.TempDir()
	coreDLL := filepath.Join(root, "BepInEx", "plugins", "spt", "spt-core.dll")
	if err := os.MkdirAll(filepath.Dir(coreDLL), 0o755); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(coreDLL, buildSyntheticPEWithVersion(4, 1, 6, 0), 0o644); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(root, "EscapeFromTarkov.exe"), buildSyntheticPEWithVersion(0, 16, 9, 40743), 0o644); err != nil {
		t.Fatal(err)
	}

	got := DetectLocalSPT(root)
	if got.Version != "4.1.6" {
		_, _, _, _, dbgErr := readPEFileVersion(coreDLL)
		t.Fatalf("expected version 4.1.6, got %q (readPEFileVersion err=%v)", got.Version, dbgErr)
	}
	if got.EftBuild != "40743" {
		t.Fatalf("expected EFT build 40743, got %q", got.EftBuild)
	}

	// SPT 5.0 layout uses BepInEx/plugins/sptushonka/SPTushonka.Core.dll
	root5 := t.TempDir()
	core5 := filepath.Join(root5, "BepInEx", "plugins", "sptushonka", "SPTushonka.Core.dll")
	if err := os.MkdirAll(filepath.Dir(core5), 0o755); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(core5, buildSyntheticPEWithVersion(5, 0, 0, 0), 0o644); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(root5, "EscapeFromTarkov.exe"), buildSyntheticPEWithVersion(1, 3, 5, 48982), 0o644); err != nil {
		t.Fatal(err)
	}
	got5 := DetectLocalSPT(root5)
	if got5.Version != "5.0.0" || got5.EftBuild != "48982" {
		t.Fatalf("expected 5.0.0/48982, got %q/%q", got5.Version, got5.EftBuild)
	}
}

func TestEvaluateSptUpdate_Matrix(t *testing.T) {
	validSha := strings.Repeat("a", 64)
	validRel := &SptReleaseMetadata{
		Version:     "4.1.7",
		EftBuild:    "40743",
		FileName:    "SPT-4.1.7-40743-2ef1a5a.7z",
		DownloadUrl: "https://github.com/SP-Tushonka/build/releases/download/4.1.7/SPT-4.1.7-40743-2ef1a5a.7z",
		Size:        165529399,
		Sha256:      validSha,
	}

	tests := []struct {
		name      string
		local     LocalSptInfo
		health    *ServerHealthResponse
		canUpdate bool
		upToDate  bool
	}{
		{
			name:      "eligible upgrade",
			local:     LocalSptInfo{Version: "4.1.6", EftBuild: "40743"},
			health:    &ServerHealthResponse{SptVersion: "4.1.7", SptRelease: validRel},
			canUpdate: true,
		},
		{
			name:     "already up to date",
			local:    LocalSptInfo{Version: "4.1.7", EftBuild: "40743"},
			health:   &ServerHealthResponse{SptVersion: "4.1.7", SptRelease: validRel},
			upToDate: true,
		},
		{
			name:   "downgrade blocked",
			local:  LocalSptInfo{Version: "4.1.8", EftBuild: "40743"},
			health: &ServerHealthResponse{SptVersion: "4.1.7", SptRelease: validRel},
		},
		{
			name:  "major version upgrade blocked",
			local: LocalSptInfo{Version: "4.1.7", EftBuild: "48982"},
			health: &ServerHealthResponse{
				SptVersion: "5.0.0",
				SptRelease: &SptReleaseMetadata{
					Version:     "5.0.0",
					EftBuild:    "48982",
					FileName:    "SPT-5.0.0-48982-6f2bddd.7z",
					DownloadUrl: "https://github.com/SP-Tushonka/build/releases/download/5.0.0/SPT-5.0.0-48982-6f2bddd.7z",
					Size:        165529399,
					Sha256:      validSha,
				},
			},
		},
		{
			name:   "EFT build mismatch blocked",
			local:  LocalSptInfo{Version: "4.1.6", EftBuild: "39999"},
			health: &ServerHealthResponse{SptVersion: "4.1.7", SptRelease: validRel},
		},
		{
			name:  "untrusted download url blocked",
			local: LocalSptInfo{Version: "4.1.6", EftBuild: "40743"},
			health: &ServerHealthResponse{
				SptVersion: "4.1.7",
				SptRelease: &SptReleaseMetadata{
					Version:     "4.1.7",
					EftBuild:    "40743",
					FileName:    "SPT-4.1.7-40743-2ef1a5a.7z",
					DownloadUrl: "https://evil.example.com/SPT-4.1.7-40743-2ef1a5a.7z",
					Size:        1000,
					Sha256:      validSha,
				},
			},
		},
		{
			name:  "missing sha256 blocked",
			local: LocalSptInfo{Version: "4.1.6", EftBuild: "40743"},
			health: &ServerHealthResponse{
				SptVersion: "4.1.7",
				SptRelease: &SptReleaseMetadata{
					Version:     "4.1.7",
					EftBuild:    "40743",
					FileName:    "SPT-4.1.7-40743-2ef1a5a.7z",
					DownloadUrl: validRel.DownloadUrl,
					Size:        1000,
					Sha256:      "short",
				},
			},
		},
	}

	for _, tc := range tests {
		t.Run(tc.name, func(t *testing.T) {
			st := EvaluateSptUpdate(tc.local, tc.health, defaultSptDownloadPrefix)
			if st.CanUpdate != tc.canUpdate {
				t.Fatalf("CanUpdate=%v, want %v (reason=%q)", st.CanUpdate, tc.canUpdate, st.Reason)
			}
			if st.UpToDate != tc.upToDate {
				t.Fatalf("UpToDate=%v, want %v", st.UpToDate, tc.upToDate)
			}
		})
	}
}

func TestIsAllowedSptArchivePath(t *testing.T) {
	cases := []struct {
		path    string
		allowed bool
		seed    bool
	}{
		{"BepInEx/plugins/spt/spt-core.dll", true, false},
		{"BepInEx/core/BepInEx.dll", true, false},
		{"BepInEx/patchers/spt-prepatch.dll", true, false},
		{"BepInEx/config/BepInEx.cfg", true, true},
		{"SPT_Runtime/SPT.Launcher.Linux", true, false},
		{"SPT_Runtime/SPT_Data/configs/core.json", true, false},
		{"winhttp.dll", true, false},
		{"doorstop_config.ini", true, false},
		{".doorstop_version", true, false},
		{"LICENSE-BEPINEX.txt", false, false},
		{"README.md", false, false},
		{"SPT_Runtime/user/profiles/abc.json", false, false},
		{"SPT_Runtime/user/mods/MyMod/mod.dll", false, false},
		{"BepInEx/plugins/SomeOtherMod/mod.dll", false, false},
		{"EscapeFromTarkov_Data/Managed/Assembly-CSharp.dll", false, false},
		{"../outside.txt", false, false},
	}

	for _, c := range cases {
		allowed, seed := isAllowedSptArchivePath(c.path)
		if allowed != c.allowed || seed != c.seed {
			t.Errorf("path %q: got (%v,%v), want (%v,%v)", c.path, allowed, seed, c.allowed, c.seed)
		}
	}
}

func TestUpdateSPT_EndToEnd_7zExtractionAndVerification(t *testing.T) {
	if runtime.GOOS != "darwin" && ((runtime.GOOS != "linux" && runtime.GOOS != "windows") || runtime.GOARCH != "amd64") {
		t.Skip("fixture creation requires bundled Linux or Windows x64 7-Zip")
	}
	sevenZipBin, err := filepath.Abs(filepath.Join("..", "Server", "tools", "linux-x64", "7zzs"))
	if runtime.GOOS == "windows" {
		sevenZipBin, err = filepath.Abs(filepath.Join("..", "Server", "tools", "win-x64", "7za.exe"))
	}
	if err != nil {
		t.Fatal(err)
	}
	if _, err := os.Stat(sevenZipBin); err != nil {
		t.Skipf("7zip tool not found at %s: %v", sevenZipBin, err)
	}

	// Build a realistic test SPT 4.1.7 .7z archive.
	staging := t.TempDir()
	mustWrite := func(rel string, data []byte) {
		t.Helper()
		full := filepath.Join(staging, filepath.FromSlash(rel))
		if err := os.MkdirAll(filepath.Dir(full), 0o755); err != nil {
			t.Fatal(err)
		}
		if err := os.WriteFile(full, data, 0o644); err != nil {
			t.Fatal(err)
		}
	}

	mustWrite("BepInEx/plugins/spt/spt-core.dll", buildSyntheticPEWithVersion(4, 1, 7, 0))
	mustWrite("BepInEx/config/BepInEx.cfg", []byte("default-bepinex-cfg"))
	mustWrite("BepInEx/config/new-default.cfg", []byte("seeded-cfg"))
	mustWrite("SPT_Runtime/SPT.Launcher.Linux", []byte("#!/bin/sh\necho launcher\n"))
	mustWrite("SPT_Runtime/SPT_Data/configs/core.json", []byte(`{"compatibleTarkovVersion":"0.16.9.40743"}`))
	mustWrite("SPT_Runtime/user/profiles/injected.json", []byte(`{"bad":true}`))
	mustWrite("LICENSE-BEPINEX.txt", []byte("license clutter"))

	archivePath := filepath.Join(t.TempDir(), "SPT-4.1.7-40743-2ef1a5a.7z")
	cmd := exec.Command(sevenZipBin, "a", "-y", archivePath, ".")
	if runtime.GOOS == "darwin" {
		cmd = exec.Command("/usr/bin/tar", "--format", "7zip", "-cf", archivePath, "BepInEx", "SPT_Runtime", "LICENSE-BEPINEX.txt")
	}
	cmd.Dir = staging
	if out, err := cmd.CombinedOutput(); err != nil {
		t.Fatalf("failed to create test .7z archive: %v\n%s", err, string(out))
	}

	archiveBytes, err := os.ReadFile(archivePath)
	if err != nil {
		t.Fatal(err)
	}
	sum := sha256.Sum256(archiveBytes)
	archiveSha := hex.EncodeToString(sum[:])

	// Prepare local SPT 4.1.6 install.
	sptRoot := t.TempDir()
	writeLocal := func(rel string, data []byte) {
		t.Helper()
		full := filepath.Join(sptRoot, filepath.FromSlash(rel))
		if err := os.MkdirAll(filepath.Dir(full), 0o755); err != nil {
			t.Fatal(err)
		}
		if err := os.WriteFile(full, data, 0o644); err != nil {
			t.Fatal(err)
		}
	}
	writeLocal("BepInEx/plugins/spt/spt-core.dll", buildSyntheticPEWithVersion(4, 1, 6, 0))
	writeLocal("BepInEx/config/BepInEx.cfg", []byte("user-custom-bepinex-cfg"))
	writeLocal("EscapeFromTarkov.exe", buildSyntheticPEWithVersion(0, 16, 9, 40743))

	var advertisedSha string
	var ts *httptest.Server
	ts = httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		switch r.URL.Path {
		case "/ebifetch/api/health":
			_ = json.NewEncoder(w).Encode(ServerHealthResponse{
				ServerVersion: "1.2.1",
				SptVersion:    "4.1.7",
				SptRelease: &SptReleaseMetadata{
					Version:     "4.1.7",
					EftBuild:    "40743",
					FileName:    "SPT-4.1.7-40743-2ef1a5a.7z",
					DownloadUrl: ts.URL + "/releases/download/4.1.7/SPT-4.1.7-40743-2ef1a5a.7z",
					Size:        int64(len(archiveBytes)),
					Sha256:      advertisedSha,
				},
			})
		case "/releases/download/4.1.7/SPT-4.1.7-40743-2ef1a5a.7z":
			w.Header().Set("Content-Type", "application/octet-stream")
			_, _ = w.Write(archiveBytes)
		default:
			http.NotFound(w, r)
		}
	}))
	defer ts.Close()

	store := NewStateStore(sptRoot)
	engine := NewSyncEngine(sptRoot, store, ts.Client())
	engine.externalHTTP = ts.Client()
	engine.sptDownloadPrefix = ts.URL + "/releases/download/"

	// 1. Bad SHA-256 must fail BEFORE modifying any files and clean up temp archive.
	advertisedSha = strings.Repeat("0", 64)
	if _, err := engine.UpdateSPT(context.Background(), ts.URL, nil); err == nil || !strings.Contains(err.Error(), "SHA-256") {
		t.Fatalf("expected SHA-256 mismatch error, got: %v", err)
	}
	if _, err := os.Stat(filepath.Join(sptRoot, sptTempArchiveName)); !os.IsNotExist(err) {
		t.Fatalf("expected temp archive to be cleaned up after mismatch")
	}
	if got := DetectLocalSPT(sptRoot).Version; got != "4.1.6" {
		t.Fatalf("expected local SPT to remain 4.1.6 after failed SHA check, got %q", got)
	}

	// 2. Valid SHA-256 updates SPT to 4.1.7 while preserving user config and blocking user/ + LICENSE.
	advertisedSha = archiveSha
	res, err := engine.UpdateSPT(context.Background(), ts.URL, nil)
	if err != nil {
		t.Fatalf("UpdateSPT failed: %v", err)
	}
	if res.FromVersion != "4.1.6" || res.ToVersion != "4.1.7" {
		t.Fatalf("unexpected version transition: %+v", res)
	}
	if res.SkippedConfigs != 1 {
		t.Fatalf("expected 1 skipped config (BepInEx.cfg), got %d", res.SkippedConfigs)
	}
	if res.SkippedOther != 2 {
		t.Fatalf("expected 2 skipped entries (user/ and LICENSE), got %d", res.SkippedOther)
	}
	if got := DetectLocalSPT(sptRoot).Version; got != "4.1.7" {
		t.Fatalf("expected updated local SPT version 4.1.7, got %q", got)
	}

	cfgBytes, err := os.ReadFile(filepath.Join(sptRoot, "BepInEx", "config", "BepInEx.cfg"))
	if err != nil || string(cfgBytes) != "user-custom-bepinex-cfg" {
		t.Fatalf("existing BepInEx.cfg was overwritten: %q (err=%v)", string(cfgBytes), err)
	}
	seededBytes, err := os.ReadFile(filepath.Join(sptRoot, "BepInEx", "config", "new-default.cfg"))
	if err != nil || string(seededBytes) != "seeded-cfg" {
		t.Fatalf("missing config was not seeded: %q (err=%v)", string(seededBytes), err)
	}
	if _, err := os.Stat(filepath.Join(sptRoot, "SPT_Runtime", "user", "profiles", "injected.json")); !os.IsNotExist(err) {
		t.Fatalf("SPT_Runtime/user/ file should never be written")
	}
	if _, err := os.Stat(filepath.Join(sptRoot, "LICENSE-BEPINEX.txt")); !os.IsNotExist(err) {
		t.Fatalf("LICENSE file should be skipped")
	}
	if runtime.GOOS != "windows" {
		info, err := os.Stat(filepath.Join(sptRoot, "SPT_Runtime", "SPT.Launcher.Linux"))
		if err != nil {
			t.Fatalf("SPT.Launcher.Linux missing: %v", err)
		}
		if info.Mode()&0o111 == 0 {
			t.Fatalf("expected executable bit on SPT.Launcher.Linux, got mode %v", info.Mode())
		}
	}
}
