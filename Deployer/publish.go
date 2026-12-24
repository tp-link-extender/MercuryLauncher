package main

import (
	"crypto/sha3"
	"encoding/hex"
	"fmt"
	"os"
	"path/filepath"
	"time"
)

// remove old client archives, leaving the version file and any unrelated files in place
func clearVersionArchives(dir string) error {
	files, err := os.ReadDir(dir)
	if os.IsNotExist(err) {
		return nil
	}

	if err != nil {
		return err
	}

	for _, file := range files {
		name := file.Name()
		if !file.Type().IsRegular() || len(name) != encoding.EncodedLen(8) {
			continue
		}

		id, err := encoding.DecodeString(name)
		if err != nil || encoding.EncodeToString(id) != name {
			continue
		}

		if err := os.Remove(filepath.Join(dir, name)); err != nil {
			return err
		}
	}

	return nil
}

// writeFileAtomic replaces a file in one step, so it's never served half-written
func writeFileAtomic(dir, filename string, data []byte) error {
	temp, err := os.CreateTemp(dir, "."+filename+"-*")
	if err != nil {
		return fmt.Errorf("create temporary file for %s: %w", filename, err)
	}

	tempPath := temp.Name()

	defer os.Remove(tempPath)

	if _, err := temp.Write(data); err != nil {
		temp.Close()
		return fmt.Errorf("write %s: %w", filename, err)
	}

	if err := temp.Chmod(0o644); err != nil {
		temp.Close()
		return fmt.Errorf("set permissions of %s: %w", filename, err)
	}

	if err := temp.Close(); err != nil {
		return fmt.Errorf("close %s: %w", filename, err)
	}

	if err := os.Rename(tempPath, filepath.Join(dir, filename)); err != nil {
		return fmt.Errorf("replace %s: %w", filename, err)
	}

	return nil
}

func publishArchive(outputDir, id string, archive []byte) (ManifestEntry, error) {
	if err := os.MkdirAll(outputDir, 0o755); err != nil {
		return ManifestEntry{}, err
	}

	existing, err := os.ReadFile(filepath.Join(outputDir, id))
	if err != nil && !os.IsNotExist(err) {
		return ManifestEntry{}, fmt.Errorf("error reading published client archive: %w", err)
	}

	// The same files can compress differently after a Go update. The manifest being served describes the archive that's already published, so keep that one, otherwise every install would fail until this deployment finishes.
	existingID, err := archiveID(existing)
	published := err == nil && existingID == id

	if published {
		archive = existing
	}

	sum := sha3.Sum256(archive)
	entry := ManifestEntry{
		Version: id,
		Size: int64(len(archive)),
		Hash: hex.EncodeToString(sum[:]),
	}

	if published {
		fmt.Println("Client archive is already in the output directory")
	} else {
		start := time.Now()

		if err := writeFileAtomic(outputDir, id, archive); err != nil {
			return ManifestEntry{}, fmt.Errorf("error writing client archive: %w", err)
		}

		fmt.Printf("Client archive written to output directory in %s\n", time.Since(start))
	}

	if err := writeFileAtomic(outputDir, "version", []byte(id)); err != nil {
		return ManifestEntry{}, fmt.Errorf("error writing version file: %w", err)
	}

	fmt.Println("Version file created with ID", id)

	return entry, nil
}
