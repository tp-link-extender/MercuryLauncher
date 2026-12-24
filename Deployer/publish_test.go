package main

import (
	"bytes"
	"compress/gzip"
	"crypto/sha3"
	"encoding/hex"
	"io"
	"os"
	"path/filepath"
	"testing"
)

// The manifest being served still describes the published archive until a deployment finishes, and a failed one never replaces it, so the same version has to keep the same bytes
func TestPublishedArchiveKeepsItsBytes(t *testing.T) {
	staged, dir := t.TempDir(), t.TempDir()
	writeTestFile(t, filepath.Join(staged, "a.txt"), "hello hello hello hello", 0o644)

	var first bytes.Buffer

	id, err := compressStagingDir(&first, staged)
	if err != nil {
		t.Fatal(err)
	}

	if _, err := publishArchive(dir, id, first.Bytes()); err != nil {
		t.Fatal(err)
	}

	// the same contents, as another version of Go could compress them
	gz, err := gzip.NewReader(bytes.NewReader(first.Bytes()))
	if err != nil {
		t.Fatal(err)
	}

	var second bytes.Buffer

	w := gzip.NewWriter(&second)
	w.Comment = "different"

	if _, err := io.Copy(w, gz); err != nil {
		t.Fatal(err)
	}

	w.Close()

	path := filepath.Join(dir, id)

	check := func(want []byte) {
		t.Helper()

		entry, err := publishArchive(dir, id, second.Bytes())
		if err != nil {
			t.Fatal(err)
		}

		got, err := os.ReadFile(path)
		if err != nil {
			t.Fatal(err)
		}

		if !bytes.Equal(got, want) {
			t.Error("unexpected archive contents")
		}

		if sum := sha3.Sum256(got); entry.Size != int64(len(got)) || entry.Hash != hex.EncodeToString(sum[:]) {
			t.Error("the manifest entry does not match the archive")
		}
	}

	check(first.Bytes())

	// a damaged archive is replaced
	writeTestFile(t, path, first.String()[:first.Len()-9], 0o644)
	check(second.Bytes())
}
