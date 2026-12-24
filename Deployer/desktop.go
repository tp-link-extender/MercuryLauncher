package main

import (
	"bytes"
	"crypto/sha3"
	"encoding/hex"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"strings"
	"time"
)

var (
	launchers = map[string]string{
		name + "Launcher_win-x64.exe": "./launchers/" + name + "Launcher.exe",
		name + "Launcher_linux-x64": "./launchers/" + name + "Launcher",
	}

	// client archives are built per platform, so each platform downloads only its own runtime files; the base staging directory is shared and the platform staging directory (staging/<year>-<platform>) is overlaid on it
	platforms = []string{"win-x64", "linux-x64"}
)

// the release directory already includes the runtime files, so Windows and Proton can use the same archive
func deployLocal(release, root string) error {
	for _, name := range []string{"MercuryPlayerBeta.exe", "MercuryStudioBeta.exe"} {
		path := filepath.Join(release, name)

		info, err := os.Lstat(path)
		if err != nil {
			return err
		}

		if !info.Mode().IsRegular() || info.Size() == 0 {
			return fmt.Errorf("invalid executable %s", path)
		}
	}

	setup := filepath.Join(root, output)

	if _, err := os.Stat(filepath.Join(setup, "manifest.json")); err == nil {
		return fmt.Errorf("existing signed manifest in %s, use -signed to update a signed setup", setup)
	} else if !os.IsNotExist(err) {
		return err
	}

	fmt.Println("Packaging", release)

	var archive bytes.Buffer

	id, err := compressStagingDir(&archive, release)
	if err != nil {
		return err
	}

	for _, platform := range platforms {
		dir := filepath.Join(setup, "2016", platform)

		if err := clearVersionArchives(dir); err != nil {
			return err
		}

		if _, err := publishArchive(dir, id, archive.Bytes()); err != nil {
			return err
		}

		fmt.Println("Packaged", dir)
	}

	return nil
}

// compress a single year's merged staging directory and write it to that platform's output directory, e.g. staging/2013 + staging/2013-win-x64 -> setup/2013/win-x64/{hash}
func deployYear(stagingDir, overlayDir, outputDir string) (ManifestEntry, error) {
	stagingFiles, err := os.ReadDir(stagingDir)
	if err != nil {
		return ManifestEntry{}, fmt.Errorf("error reading staging directory %s: %w", stagingDir, err)
	}

	if len(stagingFiles) == 0 {
		return ManifestEntry{}, fmt.Errorf("staging directory %s is empty. Please place your files in it", stagingDir)
	}

	merged, err := assembleStaging(stagingDir, overlayDir)
	if err != nil {
		return ManifestEntry{}, fmt.Errorf("error assembling staging directory: %w", err)
	}

	defer os.RemoveAll(merged)

	fmt.Printf("Deploying %s + %s -> %s\n", stagingDir, overlayDir, outputDir)

	start := time.Now()
	o := &bytes.Buffer{}

	id, err := compressStagingDir(o, merged)
	if err != nil {
		return ManifestEntry{}, fmt.Errorf("error compressing staging directory: %w", err)
	}

	fmt.Printf("Staging directory compressed in %s\n", time.Since(start))

	return publishArchive(outputDir, id, o.Bytes())
}

func deploySigned(keyPath string) error {
	key, err := loadSigningKey(keyPath)
	if err != nil {
		return fmt.Errorf("loading signing key: %w", err)
	}

	if err := os.Mkdir(output, 0o755); err != nil && !os.IsExist(err) {
		return fmt.Errorf("creating output directory: %w", err)
	}

	// a single launcher build serves both client years, so it is copied once to the setup root rather than into each year's directory
	launcherData := map[string][]byte{}
	launcherEntries := map[string]LauncherEntry{}

	for launcherName, path := range launchers {
		data, err := os.ReadFile(path)
		if err != nil {
			return fmt.Errorf("reading launcher %s, please ensure all launchers are present: %w", launcherName, err)
		}

		platform := "linux-x64"

		if strings.HasSuffix(launcherName, ".exe") {
			platform = "win-x64"
		}

		sum := sha3.Sum256(data)
		launcherData[launcherName] = data
		launcherEntries[platform] = LauncherEntry{
			Size: int64(len(data)),
			Hash: hex.EncodeToString(sum[:]),
		}
	}

	// each year and platform gets its own merged staging directory and output directory, so the Launcher can fetch per-platform clients from setup.<domain>/<year>/<platform>/...
	var failed bool

	years := map[string]map[string]ManifestEntry{}

	for _, year := range []string{"2013", "2016"} {
		years[year] = map[string]ManifestEntry{}

		for _, platform := range platforms {
			entry, err := deployYear(fmt.Sprintf(stagingD, year), fmt.Sprintf(stagingD, year+"-"+platform), output+"/"+year+"/"+platform)
			if err != nil {
				fmt.Printf("Error deploying %s for %s: %v\n", year, platform, err)
				fmt.Println("Skipping to next platform...")

				failed = true

				continue
			}

			years[year][platform] = entry
		}
	}

	if failed {
		return errors.New("not every client could be deployed")
	}

	// launchers keep the same names between deployments, so only replace them once the manifest which describes them is about to be. The launchers from a failed deployment wouldn't match the manifest still being served, and every new install would be refused
	for launcherName, data := range launcherData {
		if err := writeFileAtomic(output, launcherName, data); err != nil {
			return fmt.Errorf("copying launcher %s: %w", launcherName, err)
		}

		fmt.Printf("Launcher %s copied to output directory.\n", launcherName)
	}

	if err := writeManifest(output, years, launcherEntries, key); err != nil {
		return fmt.Errorf("writing manifest: %w", err)
	}

	fmt.Println("Setup manifest signed and written.")

	return nil
}
