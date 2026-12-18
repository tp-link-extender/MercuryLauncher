package main

import (
	"archive/tar"
	"compress/gzip"
	"crypto/ecdsa"
	"crypto/elliptic"
	"crypto/rand"
	"crypto/sha256"
	"crypto/sha3"
	"crypto/x509"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"encoding/pem"
	"io"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

func generateTestKey(t *testing.T) *ecdsa.PrivateKey {
	t.Helper()

	key, err := ecdsa.GenerateKey(elliptic.P256(), rand.Reader)
	if err != nil {
		t.Fatal(err)
	}

	return key
}

func goTestManifest(t *testing.T, key *ecdsa.PrivateKey, years map[string]map[string]ManifestEntry, launchers map[string]LauncherEntry) (Manifest, ManifestPayload) {
	t.Helper()

	data, err := buildManifest(years, launchers, key)
	if err != nil {
		t.Fatal(err)
	}

	var manifest Manifest
	if err := json.Unmarshal(data, &manifest); err != nil {
		t.Fatal(err)
	}

	payloadBytes, err := base64.StdEncoding.DecodeString(manifest.Payload)
	if err != nil {
		t.Fatal(err)
	}

	signature, err := base64.StdEncoding.DecodeString(manifest.Signature)
	if err != nil {
		t.Fatal(err)
	}

	digest := sha256.Sum256(payloadBytes)
	if !ecdsa.VerifyASN1(&key.PublicKey, digest[:], signature) {
		t.Fatal("manifest signature did not verify")
	}

	var payload ManifestPayload
	if err := json.Unmarshal(payloadBytes, &payload); err != nil {
		t.Fatal(err)
	}

	return manifest, payload
}

func TestLoadSigningKey(t *testing.T) {
	key := generateTestKey(t)

	der, err := x509.MarshalPKCS8PrivateKey(key)
	if err != nil {
		t.Fatal(err)
	}

	dir := t.TempDir()
	keyPath := filepath.Join(dir, "key.pem")
	pemData := pem.EncodeToMemory(&pem.Block{Type: "PRIVATE KEY", Bytes: der})

	if err := os.WriteFile(keyPath, pemData, 0o600); err != nil {
		t.Fatal(err)
	}

	loaded, err := loadSigningKey(keyPath)
	if err != nil {
		t.Fatal(err)
	}

	if !loaded.Equal(key) {
		t.Error("loaded key differs from the generated key")
	}

	if _, err := loadSigningKey(filepath.Join(dir, "missing.pem")); err == nil {
		t.Error("a missing signing key was accepted")
	}

	invalidPath := filepath.Join(dir, "invalid.pem")
	if err := os.WriteFile(invalidPath, []byte("not a key"), 0o600); err != nil {
		t.Fatal(err)
	}

	if _, err := loadSigningKey(invalidPath); err == nil {
		t.Error("an invalid signing key was accepted")
	}
}

func TestBuildManifestSignsPayload(t *testing.T) {
	key := generateTestKey(t)

	years := map[string]map[string]ManifestEntry{
		"2013": {
			"win-x64": {Version: "version-2013-win", Size: 123, Hash: strings.Repeat("a", 64)},
			"linux-x64": {Version: "version-2013-linux", Size: 124, Hash: strings.Repeat("b", 64)},
		},
		"2016": {
			"win-x64": {Version: "version-2016-win", Size: 456, Hash: strings.Repeat("c", 64)},
			"linux-x64": {Version: "version-2016-linux", Size: 457, Hash: strings.Repeat("d", 64)},
		},
	}

	launchers := map[string]LauncherEntry{
		"win-x64": {Size: 789, Hash: strings.Repeat("e", 64)},
		"linux-x64": {Size: 101, Hash: strings.Repeat("f", 64)},
	}

	_, payload := goTestManifest(t, key, years, launchers)

	if payload.Algorithm != "sha3-256" {
		t.Errorf("algorithm = %q, want sha3-256", payload.Algorithm)
	}

	if len(payload.Years) != 2 {
		t.Fatalf("years = %d, want 2", len(payload.Years))
	}

	for year, platforms := range years {
		if len(payload.Years[year]) != len(platforms) {
			t.Fatalf("year %s has %d platforms, want %d", year, len(payload.Years[year]), len(platforms))
		}

		for platform, want := range platforms {
			if got := payload.Years[year][platform]; got != want {
				t.Errorf("year %s platform %s = %+v, want %+v", year, platform, got, want)
			}
		}
	}

	if len(payload.Launchers) != 2 {
		t.Fatalf("launchers = %d, want 2", len(payload.Launchers))
	}

	for platform, want := range launchers {
		if got := payload.Launchers[platform]; got != want {
			t.Errorf("launcher %s = %+v, want %+v", platform, got, want)
		}
	}
}

func TestDeployYearMissingOverlay(t *testing.T) {
	root := t.TempDir()

	stagingDir := filepath.Join(root, "staging", "2013")
	if err := os.MkdirAll(stagingDir, 0o755); err != nil {
		t.Fatal(err)
	}

	if err := os.WriteFile(filepath.Join(stagingDir, "file.txt"), []byte("hello setup"), 0o644); err != nil {
		t.Fatal(err)
	}

	if _, err := deployYear(stagingDir, filepath.Join(root, "staging", "2013-win-x64"), filepath.Join(root, "setup", "2013", "win-x64")); err == nil {
		t.Error("a missing platform staging directory was accepted")
	}
}

func TestDeployYearHashesAndManifestWritesAtomically(t *testing.T) {
	key := generateTestKey(t)
	root := t.TempDir()

	stagingDir := filepath.Join(root, "staging", "2013")
	if err := os.MkdirAll(stagingDir, 0o755); err != nil {
		t.Fatal(err)
	}

	if err := os.WriteFile(filepath.Join(stagingDir, "file.txt"), []byte("hello setup"), 0o644); err != nil {
		t.Fatal(err)
	}

	overlayDir := filepath.Join(root, "staging", "2013-win-x64")
	if err := os.MkdirAll(overlayDir, 0o755); err != nil {
		t.Fatal(err)
	}

	if err := os.WriteFile(filepath.Join(overlayDir, "file.txt"), []byte("overlay wins"), 0o644); err != nil {
		t.Fatal(err)
	}

	if err := os.WriteFile(filepath.Join(overlayDir, "platform.txt"), []byte("platform file"), 0o644); err != nil {
		t.Fatal(err)
	}

	manifestDir := filepath.Join(root, "setup")
	if err := os.MkdirAll(manifestDir, 0o755); err != nil {
		t.Fatal(err)
	}

	outputDir := filepath.Join(manifestDir, "2013", "win-x64")
	entry, err := deployYear(stagingDir, overlayDir, outputDir)
	if err != nil {
		t.Fatal(err)
	}

	decodedVersion, err := encoding.DecodeString(entry.Version)
	if err != nil || len(decodedVersion) != 8 {
		t.Fatalf("version %q is not a 13 character encoded hash: %v", entry.Version, err)
	}

	archive, err := os.ReadFile(filepath.Join(outputDir, entry.Version))
	if err != nil {
		t.Fatal(err)
	}

	if entry.Size != int64(len(archive)) {
		t.Errorf("entry size = %d, want %d", entry.Size, len(archive))
	}

	sum := sha3.Sum256(archive)
	if entry.Hash != hex.EncodeToString(sum[:]) {
		t.Errorf("entry hash = %q, want %q", entry.Hash, hex.EncodeToString(sum[:]))
	}

	gz, err := gzip.NewReader(strings.NewReader(string(archive)))
	if err != nil {
		t.Fatal(err)
	}

	contents := map[string]string{}
	reader := tar.NewReader(gz)

	for {
		header, err := reader.Next()
		if err == io.EOF {
			break
		}

		if err != nil {
			t.Fatal(err)
		}

		if header.Typeflag != tar.TypeReg {
			continue
		}

		data, err := io.ReadAll(reader)
		if err != nil {
			t.Fatal(err)
		}

		contents[header.Name] = string(data)
	}

	gz.Close()

	if contents["file.txt"] != "overlay wins" {
		t.Errorf("archive file.txt = %q, want the overlay version", contents["file.txt"])
	}

	if contents["platform.txt"] != "platform file" {
		t.Errorf("archive platform.txt = %q, want %q", contents["platform.txt"], "platform file")
	}

	versionFile, err := os.ReadFile(filepath.Join(outputDir, "version"))
	if err != nil {
		t.Fatal(err)
	}

	if string(versionFile) != entry.Version {
		t.Errorf("version file = %q, want %q", versionFile, entry.Version)
	}

	years := map[string]map[string]ManifestEntry{"2013": {"win-x64": entry}}
	launchers := map[string]LauncherEntry{"win-x64": {Size: 42, Hash: strings.Repeat("e", 64)}}
	if err := writeManifest(manifestDir, years, launchers, key); err != nil {
		t.Fatal(err)
	}

	data, err := os.ReadFile(filepath.Join(manifestDir, "manifest.json"))
	if err != nil {
		t.Fatal(err)
	}

	var manifest Manifest
	if err := json.Unmarshal(data, &manifest); err != nil {
		t.Fatal(err)
	}

	payloadBytes, err := base64.StdEncoding.DecodeString(manifest.Payload)
	if err != nil {
		t.Fatal(err)
	}

	signature, err := base64.StdEncoding.DecodeString(manifest.Signature)
	if err != nil {
		t.Fatal(err)
	}

	digest := sha256.Sum256(payloadBytes)
	if !ecdsa.VerifyASN1(&key.PublicKey, digest[:], signature) {
		t.Error("written manifest signature did not verify")
	}

	matches, err := filepath.Glob(filepath.Join(manifestDir, ".manifest-*"))
	if err != nil {
		t.Fatal(err)
	}

	if len(matches) != 0 {
		t.Errorf("temporary manifest files left behind: %v", matches)
	}
}
