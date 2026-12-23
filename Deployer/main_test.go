package main

import (
	"archive/tar"
	"bytes"
	"compress/gzip"
	"io"
	"os"
	"path/filepath"
	"testing"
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

func TestArchiveLeavesOutOwner(t *testing.T) {
	dir := t.TempDir()
	writeTestFile(t, filepath.Join(dir, "content", "a.txt"), "hi", 0o644)
	writeTestFile(t, filepath.Join(dir, "helper"), "run", 0o755)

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

	if len(got) != 3 || got["content/a.txt"] != "hi" || got["helper"] != "run" || modes["helper"] != 0o755 {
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
