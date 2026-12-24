package main

import (
	"archive/tar"
	"bytes"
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
	"testing"
	"time"
)

func writeTestFile(t *testing.T, path, content string, mode os.FileMode) {
	t.Helper()

	if err := os.MkdirAll(filepath.Dir(path), 0o755); err != nil {
		t.Fatal(err)
	}

	if err := os.WriteFile(path, []byte(content), mode); err != nil {
		t.Fatal(err)
	}
}

func TestArchiveOwnersAndModes(t *testing.T) {
	dir := t.TempDir()

	writeTestFile(t, filepath.Join(dir, "content", "a.txt"), "hi", 0o644)
	writeTestFile(t, filepath.Join(dir, "helper"), elfMagic, 0o600)

	var archive bytes.Buffer

	if _, err := compressStagingDir(&archive, dir); err != nil {
		t.Fatal(err)
	}

	gz, err := gzip.NewReader(&archive)
	if err != nil {
		t.Fatal(err)
	}

	got := map[string]string{}
	modes := map[string]int64{}

	for r := tar.NewReader(gz); ; {
		header, err := r.Next()
		if err == io.EOF {
			break
		}

		if err != nil {
			t.Fatal(err)
		}

		if header.Uid != 0 || header.Gid != 0 || header.Uname != "" || header.Gname != "" {
			t.Errorf("%s records its owner: %d:%d %q:%q", header.Name, header.Uid, header.Gid, header.Uname, header.Gname)
		}

		data, err := io.ReadAll(r)
		if err != nil {
			t.Fatal(err)
		}

		got[header.Name] = string(data)
		modes[header.Name] = header.Mode
	}

	if len(got) != 3 || got["content/a.txt"] != "hi" || got["helper"] != elfMagic || modes["helper"] != 0o755 || modes["content/a.txt"] != 0o644 || modes["content/"] != 0o755 {
		t.Errorf("unexpected archive contents %v with modes %v", got, modes)
	}
}

func TestOverlayReplacesFileAndMode(t *testing.T) {
	base, overlay := t.TempDir(), t.TempDir()

	writeTestFile(t, filepath.Join(base, "helper"), "base", 0o444)
	writeTestFile(t, filepath.Join(overlay, "helper"), "overlay", 0o755)

	merged, err := assembleStaging(base, overlay)
	if err != nil {
		t.Fatal(err)
	}

	defer os.RemoveAll(merged)

	path := filepath.Join(merged, "helper")

	data, err := os.ReadFile(path)
	if err != nil {
		t.Fatal(err)
	}

	info, err := os.Stat(path)
	if err != nil {
		t.Fatal(err)
	}

	if string(data) != "overlay" || info.Mode().Perm()&0o100 == 0 {
		t.Errorf("got %q with mode %o", data, info.Mode().Perm())
	}
}

func TestSignedDeployment(t *testing.T) {
	t.Chdir(t.TempDir())

	key, err := ecdsa.GenerateKey(elliptic.P256(), rand.Reader)
	if err != nil {
		t.Fatal(err)
	}

	der, err := x509.MarshalPKCS8PrivateKey(key)
	if err != nil {
		t.Fatal(err)
	}

	writeTestFile(t, "key.pem", string(pem.EncodeToMemory(&pem.Block{
		Type: "PRIVATE KEY",
		Bytes: der,
	})), 0o600)

	for _, dir := range []string{"2013", "2016", "2013-win-x64", "2013-linux-x64", "2016-win-x64", "2016-linux-x64"} {
		writeTestFile(t, filepath.Join(staging, dir, dir), dir, 0o644)
	}

	setLaunchers := func(content string) {
		for _, path := range launchers {
			writeTestFile(t, path, content, 0o755)
		}
	}

	// every file the signed manifest names must be served with the size and hash it gives
	check := func() {
		t.Helper()

		data, err := os.ReadFile(filepath.Join(output, "manifest.json"))
		if err != nil {
			t.Fatal(err)
		}

		var manifest Manifest

		if err := json.Unmarshal(data, &manifest); err != nil {
			t.Fatal(err)
		}

		payloadBytes, _ := base64.StdEncoding.DecodeString(manifest.Payload)
		signature, _ := base64.StdEncoding.DecodeString(manifest.Signature)

		if digest := sha256.Sum256(payloadBytes); !ecdsa.VerifyASN1(&key.PublicKey, digest[:], signature) {
			t.Fatal("the manifest signature is invalid")
		}

		var payload ManifestPayload

		if err := json.Unmarshal(payloadBytes, &payload); err != nil {
			t.Fatal(err)
		}

		matches := func(path string, size int64, hash string) {
			t.Helper()

			data, err := os.ReadFile(path)
			if err != nil {
				t.Fatal(err)
			}

			if sum := sha3.Sum256(data); int64(len(data)) != size || hex.EncodeToString(sum[:]) != hash {
				t.Errorf("%s does not match the manifest", path)
			}
		}

		for _, year := range []string{"2013", "2016"} {
			for _, platform := range platforms {
				entry := payload.Years[year][platform]

				matches(filepath.Join(output, year, platform, entry.Version), entry.Size, entry.Hash)
			}
		}

		for launcherName, platform := range map[string]string{
			name + "Launcher_win-x64.exe": "win-x64",
			name + "Launcher_linux-x64": "linux-x64",
		} {
			matches(filepath.Join(output, launcherName), payload.Launchers[platform].Size, payload.Launchers[platform].Hash)
		}
	}

	setLaunchers("old")

	if err := deploySigned("key.pem"); err != nil {
		t.Fatal(err)
	}

	check()
	setLaunchers("new")

	if err := os.RemoveAll(filepath.Join(staging, "2016-linux-x64")); err != nil {
		t.Fatal(err)
	}

	if err := deploySigned("key.pem"); err == nil {
		t.Fatal("a deployment with a missing platform succeeded")
	}

	check()
}

func TestVersionFollowsContents(t *testing.T) {
	dir := t.TempDir()
	path := filepath.Join(dir, "content", "a.txt")

	writeTestFile(t, path, "hi", 0o644)

	build := func() (string, []byte) {
		t.Helper()

		var archive bytes.Buffer

		id, err := compressStagingDir(&archive, dir)
		if err != nil {
			t.Fatal(err)
		}

		return id, archive.Bytes()
	}
	id, archive := build()

	for _, touched := range []string{path, filepath.Dir(path)} {
		later := time.Now().Add(time.Hour)

		if err := os.Chtimes(touched, later, later); err != nil {
			t.Fatal(err)
		}
	}

	// as another umask would
	if err := os.Chmod(path, 0o600); err != nil {
		t.Fatal(err)
	}

	if sameID, same := build(); sameID != id || !bytes.Equal(same, archive) {
		t.Error("unchanged files were given a new version")
	}

	writeTestFile(t, path, "ho", 0o644)

	if newID, _ := build(); newID == id {
		t.Error("changed files kept the same version")
	}
}
