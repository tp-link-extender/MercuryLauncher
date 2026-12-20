package main

import (
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"os/exec"
	"path/filepath"
	"regexp"
	"strconv"
	"strings"
)

const (
	androidSigner  = "5eef59363ada2cd224523ba073ee536bfb49eaa3b189e4e27bf839f61cf83175"
	androidPackage = "com.mercury.client"
	maxAPKSize     = 512 << 20
)

type androidRelease struct {
	PackageName string `json:"packageName"`
	VersionCode int    `json:"versionCode"`
	VersionName string `json:"versionName"`
	Size        int64  `json:"size"`
	SHA256      string `json:"sha256"`
	File        string `json:"file"`
}

var apkPackage = regexp.MustCompile(`(?m)^package: name='([^']+)' versionCode='([1-9][0-9]*)' versionName='([0-9A-Za-z._-]{1,64})'`)
var apkSigner = regexp.MustCompile(`(?m)^Signer #[0-9]+ certificate SHA-256 digest: ([^\r\n]+)`)

func parseAndroidRelease(certs, badging string) (androidRelease, error) {
	var release androidRelease
	signers := apkSigner.FindAllStringSubmatch(certs, -1)
	if len(signers) != 1 || signers[0][1] != androidSigner {
		return release, errors.New("expected the Mercury Android release certificate")
	}
	match := apkPackage.FindStringSubmatch(badging)
	if match == nil || match[1] != androidPackage {
		return release, errors.New("invalid Mercury package or version")
	}
	code, err := strconv.ParseInt(match[2], 10, 32)
	if err != nil {
		return release, fmt.Errorf("invalid Android version code: %w", err)
	}
	arm64 := false
	for line := range strings.Lines(badging) {
		line = strings.TrimSpace(line)
		if strings.HasPrefix(line, "application-debuggable") {
			return release, errors.New("refusing a debuggable APK")
		}
		if strings.HasPrefix(line, "native-code:") {
			arm64 = line == "native-code: 'arm64-v8a'"
		}
	}
	if !arm64 {
		return release, errors.New("expected an ARM64-only APK")
	}
	release.PackageName = androidPackage
	release.VersionCode = int(code)
	release.VersionName = match[3]
	release.File = fmt.Sprintf("Mercury-%d.apk", code)
	return release, nil
}

func verifyAndroidAPK(java, tools, apk string) (androidRelease, error) {
	run := func(tool string, args ...string) (string, error) {
		data, err := exec.Command(tool, args...).CombinedOutput()
		if err != nil {
			return "", fmt.Errorf("%s: %w: %s", filepath.Base(tool), err, data)
		}
		return string(data), nil
	}
	certs, err := run(java, "-jar", filepath.Join(tools, "lib", "apksigner.jar"), "verify", "--print-certs", apk)
	if err != nil {
		return androidRelease{}, err
	}
	if _, err := run(filepath.Join(tools, "zipalign"), "-c", "-P", "16", "4", apk); err != nil {
		return androidRelease{}, err
	}
	info, err := run(filepath.Join(tools, "aapt2"), "dump", "badging", apk)
	if err != nil {
		return androidRelease{}, err
	}
	return parseAndroidRelease(certs, info)
}

func deployAndroid(root, apk, tools string) error {
	workspace := filepath.Join(root, "..", "..", "roblox-source", "AndroidTools")
	if apk == "" {
		apk = filepath.Join(workspace, "release", "Mercury-2016-arm64-release.apk")
	}
	if tools == "" {
		tools = filepath.Join(workspace, "sdk", "build-tools", "36.0.0")
	}
	java := "java"
	if jdks, _ := filepath.Glob(filepath.Join(workspace, "jdk", "jdk-17*")); len(jdks) > 0 {
		java = filepath.Join(jdks[0], "bin", "java")
	} else if home := os.Getenv("JAVA_HOME"); home != "" {
		java = filepath.Join(home, "bin", "java")
	}

	src, err := os.Open(apk)
	if err != nil {
		return err
	}
	defer src.Close()
	dir := filepath.Join(root, output, "2016", "android-arm64")
	if err := os.MkdirAll(dir, 0755); err != nil {
		return err
	}
	// Verify the exact copy we will publish, even if a new build replaces the source.
	temp, err := os.CreateTemp(dir, ".pending-*.apk")
	if err != nil {
		return err
	}
	defer os.Remove(temp.Name())
	hash := sha256.New()
	size, copyErr := io.Copy(io.MultiWriter(temp, hash), io.LimitReader(src, maxAPKSize+1))
	if err := errors.Join(copyErr, temp.Close()); err != nil {
		return err
	}
	if size == 0 || size > maxAPKSize {
		return errors.New("empty APK or larger than the 512 MiB updater limit")
	}
	release, err := verifyAndroidAPK(java, tools, temp.Name())
	if err != nil {
		return err
	}
	release.Size = size
	release.SHA256 = hex.EncodeToString(hash.Sum(nil))
	webDir := filepath.Join(root, output, "android")
	if err := publishAndroid(dir, webDir, temp.Name(), release); err != nil {
		return err
	}
	fmt.Printf("Staged %s and version.json in %s\n", release.File, dir)
	fmt.Printf("Staged direct download at %s\n", filepath.Join(webDir, "Mercury.apk"))
	return nil
}

func publishAndroid(dir, webDir, pending string, release androidRelease) error {
	// Serialize the version check and feed switch across concurrent deployments.
	lock := filepath.Join(dir, ".publish-lock")
	if err := os.Mkdir(lock, 0700); err != nil {
		return fmt.Errorf("acquire Android publish lock: %w", err)
	}
	defer os.Remove(lock)
	data, err := os.ReadFile(filepath.Join(dir, "version.json"))
	if err == nil {
		var previous androidRelease
		if err := json.Unmarshal(data, &previous); err != nil || previous.VersionCode <= 0 || previous.PackageName != androidPackage {
			return errors.New("invalid existing Android feed")
		}
		if release.VersionCode < previous.VersionCode || (release.VersionCode == previous.VersionCode && release != previous) {
			return errors.New("increase versionCode before publishing a different APK")
		}
	} else if !errors.Is(err, os.ErrNotExist) {
		return err
	}

	// Keep old APKs available and never replace the bytes at a published URL.
	dest := filepath.Join(dir, release.File)
	existing, err := os.Open(dest)
	switch {
	case err == nil:
		hash := sha256.New()
		n, err := io.Copy(hash, existing)
		existing.Close()
		if err != nil || n != release.Size || hex.EncodeToString(hash.Sum(nil)) != release.SHA256 {
			return fmt.Errorf("%s already exists with different content", dest)
		}
	case errors.Is(err, os.ErrNotExist):
		if err := os.Chmod(pending, 0644); err != nil {
			return err
		}
		if err := os.Rename(pending, dest); err != nil {
			return err
		}
	default:
		return err
	}
	feed, err := json.MarshalIndent(release, "", "  ")
	if err != nil {
		return err
	}
	if err := writeManifestFile(dir, "version.json", feed); err != nil {
		return err
	}
	// Keep the website's mutable download separate from immutable updater files.
	return stageAndroidDownload(webDir, dest)
}

func stageAndroidDownload(dir, apk string) error {
	if err := os.MkdirAll(dir, 0755); err != nil {
		return err
	}
	src, err := os.Open(apk)
	if err != nil {
		return err
	}
	defer src.Close()
	tmp, err := os.CreateTemp(dir, ".pending-*.apk")
	if err != nil {
		return err
	}
	defer os.Remove(tmp.Name())
	_, copyErr := io.Copy(tmp, src)
	if err := errors.Join(copyErr, tmp.Chmod(0644), tmp.Close()); err != nil {
		return err
	}
	return os.Rename(tmp.Name(), filepath.Join(dir, "Mercury.apk"))
}
