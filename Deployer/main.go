// Mercury Setup Deployer 5
// The only setup deployer that isn't overengineered (again!)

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
	"encoding/base32"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"encoding/pem"
	"errors"
	"flag"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"strings"
	"time"
)

const (
	output = "./setup"
	name = "Mercury"
	staging = "./staging"
	stagingD = staging + "/%s"
	defaultSigningKey = "signing-key.pem"
	algorithm = "sha3-256"
)

var launchers = map[string]string{
	name + "Launcher_win-x64.exe": "./launchers/" + name + "Launcher.exe",
	name + "Launcher_linux-x64": "./launchers/" + name + "Launcher",
}

var encoding = base32.NewEncoding("0123456789abcdefghijklmnopqrstuv").WithPadding(base32.NoPadding)

type ManifestEntry struct {
	Version string `json:"version"`
	Size int64 `json:"size"`
	Hash string `json:"hash"`
}

type LauncherEntry struct {
	Size int64 `json:"size"`
	Hash string `json:"hash"`
}

type ManifestPayload struct {
	Algorithm string `json:"algorithm"`
	Years map[string]ManifestEntry `json:"years"`
	Launchers map[string]LauncherEntry `json:"launchers"`
}

type Manifest struct {
	Payload string `json:"payload"`
	Signature string `json:"signature"`
}

func loadSigningKey(path string) (*ecdsa.PrivateKey, error) {
	data, err := os.ReadFile(path)
	if err != nil {
		return nil, fmt.Errorf("read signing key %s: %w", path, err)
	}

	block, _ := pem.Decode(data)
	if block == nil {
		return nil, fmt.Errorf("signing key %s is not PEM encoded", path)
	}

	parsed, err := x509.ParsePKCS8PrivateKey(block.Bytes)
	if err != nil {
		return nil, fmt.Errorf("parse signing key %s: %w", path, err)
	}

	key, ok := parsed.(*ecdsa.PrivateKey)
	if !ok {
		return nil, fmt.Errorf("signing key %s is not an ECDSA private key", path)
	}

	if key.Curve != elliptic.P256() {
		return nil, errors.New("signing key must use the P-256 curve")
	}

	return key, nil
}

func buildManifest(years map[string]ManifestEntry, launchers map[string]LauncherEntry, key *ecdsa.PrivateKey) ([]byte, error) {
	payload := ManifestPayload{
		Algorithm: algorithm,
		Years: years,
		Launchers: launchers,
	}

	payloadBytes, err := json.Marshal(payload)
	if err != nil {
		return nil, fmt.Errorf("marshal manifest payload: %w", err)
	}

	digest := sha256.Sum256(payloadBytes)

	signature, err := ecdsa.SignASN1(rand.Reader, key, digest[:])
	if err != nil {
		return nil, fmt.Errorf("sign manifest payload: %w", err)
	}

	manifest := Manifest{
		Payload: base64.StdEncoding.EncodeToString(payloadBytes),
		Signature: base64.StdEncoding.EncodeToString(signature),
	}

	data, err := json.MarshalIndent(manifest, "", "  ")
	if err != nil {
		return nil, fmt.Errorf("marshal manifest: %w", err)
	}

	return append(data, '\n'), nil
}

func writeManifest(outputDir string, years map[string]ManifestEntry, launchers map[string]LauncherEntry, key *ecdsa.PrivateKey) error {
	data, err := buildManifest(years, launchers, key)
	if err != nil {
		return err
	}

	temp, err := os.CreateTemp(outputDir, ".manifest-*")
	if err != nil {
		return fmt.Errorf("create temporary manifest file: %w", err)
	}
	tempPath := temp.Name()
	defer os.Remove(tempPath)

	if _, err := temp.Write(data); err != nil {
		temp.Close()
		return fmt.Errorf("write manifest file: %w", err)
	}

	if err := temp.Chmod(0o644); err != nil {
		temp.Close()
		return fmt.Errorf("set manifest file permissions: %w", err)
	}

	if err := temp.Close(); err != nil {
		return fmt.Errorf("close manifest file: %w", err)
	}

	if err := os.Rename(tempPath, filepath.Join(outputDir, "manifest.json")); err != nil {
		return fmt.Errorf("replace manifest file: %w", err)
	}

	return nil
}

func compressStagingDir(o *bytes.Buffer, staging string) (id string, err error) {
	gz, _ := gzip.NewWriterLevel(o, gzip.BestCompression)

	w := tar.NewWriter(gz)

	if err = w.AddFS(os.DirFS(staging)); err != nil {
		return
	}

	// close the writers before hashing so the buffer holds the complete archive and each year's content hashes uniquely
	if err = w.Close(); err != nil {
		return
	}

	if err = gz.Close(); err != nil {
		return
	}

	hash := sha3.SumSHAKE256(o.Bytes(), 8)
	enchash := encoding.EncodeToString(hash[:])

	return enchash, nil
}

func writeStagingDir(hash string, o *bytes.Buffer, output string) (err error) {
	// write to output file
	outputFile, err := os.Create(output + "/" + hash)
	if err != nil {
		return fmt.Errorf("error creating output file: %w", err)
	}
	defer outputFile.Close()

	if _, err = io.Copy(outputFile, o); err != nil {
		return fmt.Errorf("error writing to output file: %w", err)
	}

	return
}

// compress a single year's staging directory and write it to that year's output directory, e.g. staging/2013 -> setup/2013/{hash}
func deployYear(stagingDir, outputDir string) (ManifestEntry, error) {
	stagingFiles, err := os.ReadDir(stagingDir)
	if err != nil {
		return ManifestEntry{}, fmt.Errorf("error reading staging directory %s: %w", stagingDir, err)
	}
	if len(stagingFiles) == 0 {
		return ManifestEntry{}, fmt.Errorf("staging directory %s is empty. Please place your files in it", stagingDir)
	}

	// create output directory if it doesn't exist
	if _, err := os.Stat(outputDir); os.IsNotExist(err) {
		if err = os.Mkdir(outputDir, 0o755); err != nil {
			return ManifestEntry{}, fmt.Errorf("error creating output directory: %w", err)
		}
	}

	fmt.Printf("Deploying %s -> %s\n", stagingDir, outputDir)

	start := time.Now()

	o := &bytes.Buffer{}
	id, err := compressStagingDir(o, stagingDir)
	if err != nil {
		return ManifestEntry{}, fmt.Errorf("error compressing staging directory: %w", err)
	}

	fmt.Printf("Staging directory compressed in %s\n", time.Since(start))

	archive := o.Bytes()
	sum := sha3.Sum256(archive)

	entry := ManifestEntry{
		Version: id,
		Size: int64(len(archive)),
		Hash: hex.EncodeToString(sum[:]),
	}

	start = time.Now()

	if err := writeStagingDir(id, o, outputDir); err != nil {
		return ManifestEntry{}, fmt.Errorf("error compressing staging files: %w", err)
	}

	fmt.Printf("Staging files written to output directory in %s\n", time.Since(start))

	// create or overwrite the version file in the output directory atomically
	versionTmp, err := os.CreateTemp(outputDir, ".version-*")
	if err != nil {
		return ManifestEntry{}, fmt.Errorf("error creating temporary version file: %w", err)
	}
	versionTmpPath := versionTmp.Name()
	defer os.Remove(versionTmpPath)

	if _, err := versionTmp.WriteString(id); err != nil {
		versionTmp.Close()
		return ManifestEntry{}, fmt.Errorf("error writing to version file: %w", err)
	}

	if err := versionTmp.Chmod(0o644); err != nil {
		versionTmp.Close()
		return ManifestEntry{}, fmt.Errorf("error setting version file permissions: %w", err)
	}

	if err := versionTmp.Close(); err != nil {
		return ManifestEntry{}, fmt.Errorf("error closing version file: %w", err)
	}

	if err := os.Rename(versionTmpPath, outputDir+"/version"); err != nil {
		return ManifestEntry{}, fmt.Errorf("error replacing version file: %w", err)
	}

	fmt.Println("Version file created with ID", id)

	return entry, nil
}

func resolveSigningKeyPath(flagValue string) string {
	if flagValue != "" {
		return flagValue
	}

	if env := os.Getenv("MERCURY_SIGNING_KEY"); env != "" {
		return env
	}

	return defaultSigningKey
}

func main() {
	fmt.Println("MERCURY SETUP DEPLOYER 5")

	keyFlag := flag.String("key", "", "path to the ECDSA P-256 PKCS#8 signing key (default $MERCURY_SIGNING_KEY or signing-key.pem)")
	flag.Parse()

	keyPath := resolveSigningKeyPath(*keyFlag)
	key, err := loadSigningKey(keyPath)
	if err != nil {
		fmt.Println("Error loading signing key:", err)
		os.Exit(1)
	}

	if err := os.Mkdir(output, 0o755); err != nil && !os.IsExist(err) {
		fmt.Println("Error creating output directory:", err)
		os.Exit(1)
	}

	// a single launcher build serves both client years, so it is copied once to the setup root rather than into each year's directory
	for launcherName, path := range launchers {
		if _, err := os.Stat(path); os.IsNotExist(err) {
			fmt.Printf("Launcher %s not found at %s. Please ensure all launchers are present.\n", launcherName, path)
			os.Exit(1)
		}
	}

	launcherEntries := map[string]LauncherEntry{}

	for launcherName, path := range launchers {
		launcherData, err := os.ReadFile(path)
		if err != nil {
			fmt.Printf("Error reading launcher %s: %v\n", launcherName, err)
			os.Exit(1)
		}

		platform := "linux-x64"
		if strings.HasSuffix(launcherName, ".exe") {
			platform = "win-x64"
		}

		sum := sha3.Sum256(launcherData)
		launcherEntries[platform] = LauncherEntry{Size: int64(len(launcherData)), Hash: hex.EncodeToString(sum[:])}

		// copy launcher to output directory
		outputLauncherFile, err := os.Create(output + "/" + launcherName)
		if err != nil {
			fmt.Printf("Error creating output launcher file %s: %v\n", launcherName, err)
			os.Exit(1)
		}
		if _, err := outputLauncherFile.Write(launcherData); err != nil {
			fmt.Printf("Error writing to output launcher file %s: %v\n", launcherName, err)
			os.Exit(1)
		}
		if err := outputLauncherFile.Close(); err != nil {
			fmt.Printf("Error closing output launcher file %s: %v\n", launcherName, err)
			os.Exit(1)
		}

		fmt.Printf("Launcher %s copied to output directory.\n", launcherName)
	}

	// each year gets its own staging directory and output directory, so the Launcher can fetch per-year clients from setup.<domain>/<year>/...
	failed := false
	years := map[string]ManifestEntry{}

	for _, year := range []string{"2013", "2016"} {
		entry, err := deployYear(fmt.Sprintf(stagingD, year), output+"/"+year)
		if err != nil {
			fmt.Printf("Error deploying %s: %v\n", year, err)
			fmt.Println("Skipping to next year...")
			failed = true
			continue
		}

		years[year] = entry
	}

	if failed {
		fmt.Println("Setup deployer finished with errors.")
		os.Exit(1)
	}

	if err := writeManifest(output, years, launcherEntries, key); err != nil {
		fmt.Printf("Error writing manifest: %v\n", err)
		os.Exit(1)
	}

	fmt.Println("Setup manifest signed and written.")

	fmt.Println("Setup deployer completed successfully.")
}
