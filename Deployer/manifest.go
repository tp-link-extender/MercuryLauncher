package main

import (
	"crypto/ecdsa"
	"crypto/elliptic"
	"crypto/rand"
	"crypto/sha256"
	"crypto/x509"
	"encoding/base64"
	"encoding/json"
	"encoding/pem"
	"errors"
	"fmt"
	"os"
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

func writeManifest(outputDir string, years map[string]map[string]ManifestEntry, launchers map[string]LauncherEntry, key *ecdsa.PrivateKey) error {
	data, err := buildManifest(years, launchers, key)
	if err != nil {
		return err
	}

	return writeFileAtomic(outputDir, "manifest.json", data)
}
