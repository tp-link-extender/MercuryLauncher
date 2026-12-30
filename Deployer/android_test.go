package main

import (
	"crypto/sha256"
	"fmt"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

func TestAndroidPublish(t *testing.T) {
	dir := t.TempDir()
	publish := func(code int, content string) error {
		tmp := filepath.Join(dir, "pending")

		if err := os.WriteFile(tmp, []byte(content), 0o600); err != nil {
			t.Fatal(err)
		}

		return publishAndroid(dir, tmp, {
			PackageName: androidPackage,
			VersionName: "2.99.100",
			VersionCode: code,
			Size: int64(len(content)),
			SHA256: fmt.Sprintf("%x", sha256.Sum256([]byte(content))),
			File: "Mercury.apk",
		})
	}
	read := func(name string) string {
		b, err := os.ReadFile(filepath.Join(dir, name))
		if err != nil {
			t.Fatal(err)
		}

		return string(b)
	}

	for _, code := range []int{102, 103, 103} {
		if err := publish(code, fmt.Sprint(code)); err != nil {
			t.Fatal(err)
		}

		if read("Mercury.apk") != fmt.Sprint(code) {
			t.Fatal("direct download did not follow the latest release")
		}
	}

	files, err := os.ReadDir(dir)
	if err != nil || len(files) != 2 {
		t.Fatalf("expected only the shared APK and version.json: %v, %v", files, err)
	}

	feed := read("version.json")

	for _, code := range []int{102, 103} {
		if err := publish(code, "replaced"); err == nil {
			t.Errorf("accepted conflicting build %d", code)
		}
	}

	if err := publishAndroid(dir, filepath.Join(dir, "missing"), {
		VersionCode: 104,
		File: "Mercury.apk",
	}); err == nil {
		t.Fatal("published a missing APK")
	}

	if !strings.Contains(feed, "Mercury.apk") || read("version.json") != feed || read("Mercury.apk") != "103" {
		t.Error("unexpected feed or APK content")
	}
}

func TestAndroidRelease(t *testing.T) {
	const (
		cert string = "Signer #1 certificate SHA-256 digest: " + androidSigner + "\r\n"
		apk string = "package: name='com.mercury.client' versionCode='103' versionName='2.99.100'\r\nnative-code: 'arm64-v8a'\r\n"
	)

	got, err := parseAndroidRelease(cert, apk)
	if err != nil || got.VersionCode != 103 || got.File != "Mercury.apk" || got.VersionName != "2.99.100" {
		t.Fatalf("unexpected release %+v: %v", got, err)
	}

	for _, tc := range []struct {
		name, certs, info string
	}{
		{
			name: "unknown certificate",
			certs: strings.ReplaceAll(cert, androidSigner, "unknown"),
			info: apk,
		},
		{
			name: "multiple signers",
			certs: cert + cert,
			info: apk,
		},
		{
			name: "debug",
			certs: cert,
			info: apk + "application-debuggable\n",
		},
		{
			name: "other app",
			certs: cert,
			info: strings.ReplaceAll(apk, androidPackage, "other"),
		},
		{
			name: "another ABI",
			certs: cert,
			info: strings.ReplaceAll(apk, "arm64-v8a", "x86"),
		},
		{
			name: "missing code",
			certs: cert,
			info: strings.ReplaceAll(apk, "103", ""),
		},
		{
			name: "overflow",
			certs: cert,
			info: strings.ReplaceAll(apk, "103", "2147483648"),
		},
	} {
		if _, err := parseAndroidRelease(tc.certs, tc.info); err == nil {
			t.Errorf("accepted %s", tc.name)
		}
	}
}
