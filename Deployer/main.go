// Mercury Setup Deployer 5
// The only setup deployer that isn't overengineered (again!)

package main

import (
	"archive/tar"
	"bufio"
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
	"io/fs"
	"os"
	"path/filepath"
	"strings"
	"time"
)

type (
	LauncherEntry struct {
		Size int64 `json:"size"`
		Hash string `json:"hash"`
	}

	Manifest struct {
		Payload string `json:"payload"`
		Signature string `json:"signature"`
	}

	ManifestEntry struct {
		Version string `json:"version"`
		Size int64 `json:"size"`
		Hash string `json:"hash"`
	}

	ManifestPayload struct {
		Algorithm string `json:"algorithm"`
		Years map[string]map[string]ManifestEntry `json:"years"`
		Launchers map[string]LauncherEntry `json:"launchers"`
	}
)

const (
	algorithm = "sha3-256"
	defaultSigningKey = "signing-key.pem"
	name = "Mercury"
	output = "./setup"
	staging = "./staging"
	stagingD = staging + "/%s"
)

var (
	launchers = map[string]string{
		name + "Launcher_win-x64.exe": "./launchers/" + name + "Launcher.exe",
		name + "Launcher_linux-x64": "./launchers/" + name + "Launcher",
	}

	// client archives are built per platform, so each platform downloads only its own runtime files; the base staging directory is shared and the platform staging directory (staging/<year>-<platform>) is overlaid on it
	platforms = []string{"win-x64", "linux-x64"}
	encoding = base32.NewEncoding("0123456789abcdefghijklmnopqrstuv").WithPadding(base32.NoPadding)
)

func buildManifest(years map[string]map[string]ManifestEntry, launchers map[string]LauncherEntry, key *ecdsa.PrivateKey) ([]byte, error) {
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

// addTree writes a directory's files and folders to a tar archive. Unlike tar.Writer.AddFS, it leaves out the user and group names and IDs of whoever runs the Deployer, since the archives are public
func addTree(w *tar.Writer, dir string) error {
	fsys := os.DirFS(dir)

	return fs.WalkDir(fsys, ".", func(path string, entry fs.DirEntry, err error) error {
		if err != nil || path == "." {
			return err
		}

		if !entry.IsDir() && !entry.Type().IsRegular() {
			return fmt.Errorf("unsupported file type at %s", filepath.Join(dir, path))
		}

		info, err := entry.Info()
		if err != nil {
			return err
		}

		header, err := tar.FileInfoHeader(info, "")
		if err != nil {
			return err
		}

		header.Name = path
		header.Uid, header.Gid = 0, 0
		header.Uname, header.Gname = "", ""

		if entry.IsDir() {
			header.Name += "/"
			return w.WriteHeader(header)
		}

		if err := w.WriteHeader(header); err != nil {
			return err
		}

		file, err := fsys.Open(path)
		if err != nil {
			return err
		}

		defer file.Close()

		_, err = io.Copy(w, file)

		return err
	})
}

func compressStagingDir(o *bytes.Buffer, staging string) (id string, err error) {
	gz, _ := gzip.NewWriterLevel(o, gzip.BestCompression)
	w := tar.NewWriter(gz)

	if err = addTree(w, staging); err != nil {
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

// copyTree copies src into dst, preserving file modes and following symlinks so the merged tree holds regular files and directories only (the launcher rejects symlink entries when extracting). Files already present in dst are replaced.
func copyTree(dst, src string) error {
	info, err := os.Stat(src)
	if err != nil {
		return err
	}

	if !info.IsDir() {
		return fmt.Errorf("%s is not a directory", src)
	}

	if err = os.MkdirAll(dst, info.Mode().Perm()); err != nil {
		return err
	}

	entries, err := os.ReadDir(src)
	if err != nil {
		return err
	}

	for _, entry := range entries {
		sourcePath := filepath.Join(src, entry.Name())
		targetPath := filepath.Join(dst, entry.Name())

		targetInfo, err := os.Stat(sourcePath)
		if err != nil {
			return err
		}

		if targetInfo.IsDir() {
			if err = copyTree(targetPath, sourcePath); err != nil {
				return err
			}

			continue
		}

		if !targetInfo.Mode().IsRegular() {
			return fmt.Errorf("unsupported file type at %s", sourcePath)
		}

		in, err := os.Open(sourcePath)
		if err != nil {
			return err
		}

		// opening a file that's already there would keep its old mode, so an overlay's executable could lose its execute bit
		if err := os.Remove(targetPath); err != nil && !os.IsNotExist(err) {
			in.Close()
			return err
		}

		out, err := os.OpenFile(targetPath, os.O_CREATE|os.O_EXCL|os.O_WRONLY, targetInfo.Mode().Perm())
		if err != nil {
			in.Close()
			return err
		}

		_, copyErr := io.Copy(out, in)
		closeErr := out.Close()

		in.Close()

		if copyErr != nil {
			return copyErr
		}

		if closeErr != nil {
			return closeErr
		}
	}

	return nil
}

// assembleStaging merges the shared base staging directory with the platform overlay directory into a temporary directory, so each platform archive holds the base client plus only its own runtime files. Overlay files replace base files with the same path.
func assembleStaging(stagingDir, overlayDir string) (string, error) {
	overlayFiles, err := os.ReadDir(overlayDir)
	if err != nil {
		return "", fmt.Errorf("reading platform staging directory %s: %w", overlayDir, err)
	}

	if len(overlayFiles) == 0 {
		return "", fmt.Errorf("staging directory %s is empty. Please place the platform files in it", overlayDir)
	}

	merged, err := os.MkdirTemp("", "mercury-staging-*")
	if err != nil {
		return "", err
	}

	if err = copyTree(merged, stagingDir); err != nil {
		os.RemoveAll(merged)
		return "", fmt.Errorf("copying staging directory %s: %w", stagingDir, err)
	}

	if err = copyTree(merged, overlayDir); err != nil {
		os.RemoveAll(merged)
		return "", fmt.Errorf("copying platform staging directory %s: %w", overlayDir, err)
	}

	return merged, nil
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

type deployment struct {
	desktop bool
	android bool
	release string // Empty uses signed desktop staging.
}

func promptDeployment(input io.Reader, out io.Writer) (deployment, error) {
	scanner := bufio.NewScanner(input)
	fmt.Fprintln(out, "What would you like to deploy?")
	fmt.Fprintln(out, "  1. Desktop clients")
	fmt.Fprintln(out, "  2. Android APK")
	fmt.Fprintln(out, "  3. Both")
	for {
		fmt.Fprint(out, "Choose 1, 2 or 3 (Q to cancel): ")
		if !scanner.Scan() {
			return deployment{}, scanner.Err()
		}
		switch choice := strings.ToLower(strings.TrimSpace(scanner.Text())); choice {
		case "q":
			return deployment{}, nil
		case "2":
			return deployment{android: true}, nil
		case "1", "3":
			fmt.Fprint(out, "2016 release directory (Enter for signed staging): ")
			if !scanner.Scan() {
				return deployment{}, scanner.Err()
			}
			path := strings.Trim(strings.TrimSpace(scanner.Text()), `"`)
			return deployment{desktop: true, android: choice == "3", release: path}, nil
		default:
			fmt.Fprintln(out, "Invalid choice. Please try again.")
		}
	}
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

func writeManifest(outputDir string, years map[string]map[string]ManifestEntry, launchers map[string]LauncherEntry, key *ecdsa.PrivateKey) error {
	data, err := buildManifest(years, launchers, key)
	if err != nil {
		return err
	}

	return writeManifestFile(outputDir, "manifest.json", data)
}

func writeManifestFile(outputDir, filename string, data []byte) error {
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

	if err := os.Rename(tempPath, filepath.Join(outputDir, filename)); err != nil {
		return fmt.Errorf("replace manifest file: %w", err)
	}

	return nil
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

func publishArchive(outputDir, id string, archive []byte) (ManifestEntry, error) {
	if err := os.MkdirAll(outputDir, 0o755); err != nil {
		return ManifestEntry{}, err
	}

	sum := sha3.Sum256(archive)
	entry := ManifestEntry{
		Version: id,
		Size: int64(len(archive)),
		Hash: hex.EncodeToString(sum[:]),
	}
	start := time.Now()

	if err := writeStagingDir(id, bytes.NewBuffer(archive), outputDir); err != nil {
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

func deployerRoot() string {
	if exe, err := os.Executable(); err == nil && strings.EqualFold(filepath.Base(exe), "Deployer.exe") {
		return filepath.Dir(exe)
	}
	return "."
}

func main() {
	fmt.Println("MERCURY SETUP DEPLOYER 5")

	release := flag.String("release", "", "complete 2016 release directory for local packages")
	android := flag.Bool("android", false, "stage the signed Mercury ARM64 APK and update feed")
	apk := flag.String("apk", "", "signed APK path for -android (defaults to the sibling AndroidTools release)")
	buildTools := flag.String("build-tools", "", "Android SDK build-tools directory for -android")
	signed := flag.Bool("signed", false, "build the signed setup from staging without prompting")
	keyFlag := flag.String("key", "", "path to the ECDSA P-256 PKCS#8 signing key (default $MERCURY_SIGNING_KEY or signing-key.pem)")
	flag.Parse()

	if flag.NArg() != 0 || (*release != "" && (*signed || *keyFlag != "")) ||
		(*android && (*release != "" || *signed || *keyFlag != "")) ||
		(!*android && (*apk != "" || *buildTools != "")) {
		flag.Usage()
		os.Exit(2)
	}
	plan := deployment{desktop: !*android, android: *android, release: *release}
	if len(os.Args) == 1 {
		var err error
		plan, err = promptDeployment(os.Stdin, os.Stdout)
		if err != nil {
			fmt.Println("Could not read deployment choice:", err)
			os.Exit(1)
		}
		if !plan.desktop && !plan.android {
			fmt.Println("Deployment cancelled.")
			return
		}
	}
	if plan.desktop {
		if plan.release == "" {
			deploySigned(resolveSigningKeyPath(*keyFlag))
		} else if err := deployLocal(plan.release, deployerRoot()); err != nil {
			fmt.Println("Local deployment failed:", err)
			os.Exit(1)
		}
	}
	if plan.android {
		if err := deployAndroid(deployerRoot(), *apk, *buildTools); err != nil {
			fmt.Println("Android deployment failed:", err)
			os.Exit(1)
		}
	}
	fmt.Println("Setup deployer completed successfully.")
}

func deploySigned(keyPath string) {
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
		launcherEntries[platform] = LauncherEntry{
			Size: int64(len(launcherData)),
			Hash: hex.EncodeToString(sum[:]),
		}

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
		fmt.Println("Setup deployer finished with errors.")
		os.Exit(1)
	}

	if err := writeManifest(output, years, launcherEntries, key); err != nil {
		fmt.Printf("Error writing manifest: %v\n", err)
		os.Exit(1)
	}

	fmt.Println("Setup manifest signed and written.")
}
