package main

import (
	"crypto/sha256"
	"fmt"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

func TestAndroidRelease(t *testing.T) {
	cert := "Signer #1 certificate SHA-256 digest: " + androidSigner + "\r\n"
	apk := "package: name='com.mercury.client' versionCode='103' versionName='2.99.100'\r\nnative-code: 'arm64-v8a'\r\n"
	got, err := parseAndroidRelease(cert, apk)
	if err != nil || got.VersionCode != 103 || got.File != "Mercury-103.apk" || got.VersionName != "2.99.100" {
		t.Fatalf("unexpected release %+v: %v", got, err)
	}
	for _, tc := range []struct{ name, certs, info string }{
		{"unknown certificate", strings.ReplaceAll(cert, androidSigner, "unknown"), apk},
		{"multiple signers", cert + cert, apk},
		{"debug", cert, apk + "application-debuggable\n"},
		{"other app", cert, strings.ReplaceAll(apk, androidPackage, "other")},
		{"another ABI", cert, strings.ReplaceAll(apk, "arm64-v8a", "x86")},
		{"missing code", cert, strings.ReplaceAll(apk, "103", "")},
		{"overflow", cert, strings.ReplaceAll(apk, "103", "2147483648")},
	} {
		if _, err := parseAndroidRelease(tc.certs, tc.info); err == nil {
			t.Errorf("accepted %s", tc.name)
		}
	}
}

func TestAndroidPublish(t *testing.T) {
	dir := t.TempDir()
	webDir := filepath.Join(dir, "android")
	publish := func(code int, content string) error {
		tmp := filepath.Join(dir, "pending")
		if err := os.WriteFile(tmp, []byte(content), 0600); err != nil {
			t.Fatal(err)
		}
		return publishAndroid(dir, webDir, tmp, androidRelease{
			PackageName: androidPackage, VersionName: "2.99.100", VersionCode: code,
			Size: int64(len(content)), SHA256: fmt.Sprintf("%x", sha256.Sum256([]byte(content))), File: fmt.Sprintf("Mercury-%d.apk", code),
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
		if read("android/Mercury.apk") != fmt.Sprint(code) {
			t.Fatal("direct download did not follow the latest release")
		}
	}
	feed := read("version.json")
	for _, code := range []int{102, 103} {
		if err := publish(code, "replaced"); err == nil {
			t.Errorf("accepted conflicting build %d", code)
		}
	}
	if err := os.WriteFile(filepath.Join(dir, "Mercury-104.apk"), []byte("unrelated"), 0644); err != nil {
		t.Fatal(err)
	}
	if err := publish(104, "next"); err == nil {
		t.Error("overwrote conflicting file")
	}
	if read("Mercury-102.apk") != "102" || read("Mercury-103.apk") != "103" || read("Mercury-104.apk") != "unrelated" ||
		!strings.Contains(feed, "Mercury-103.apk") || read("version.json") != feed || read("android/Mercury.apk") != "103" {
		t.Error("unexpected feed or APK content")
	}
}
