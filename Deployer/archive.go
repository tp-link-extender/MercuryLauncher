package main

import (
	"archive/tar"
	"bufio"
	"bytes"
	"compress/gzip"
	"crypto/sha3"
	"encoding/base32"
	"fmt"
	"io"
	"io/fs"
	"os"
	"path/filepath"
	"time"
)

const elfMagic = "\x7fELF"

var encoding = base32.NewEncoding("0123456789abcdefghijklmnopqrstuv").WithPadding(base32.NoPadding)

// addTree writes a directory's files and folders to a tar archive. Unlike tar.Writer.AddFS, it leaves out the user and group names and IDs of whoever runs the Deployer, since the archives are public, and modification times, so that unchanged files keep the same version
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
		header.ModTime = time.Time{}

		if entry.IsDir() {
			header.Name += "/"
			header.Mode = 0o755

			return w.WriteHeader(header)
		}

		file, err := fsys.Open(path)
		if err != nil {
			return err
		}

		defer file.Close()

		contents := bufio.NewReader(file)

		// The rest of the permissions depend on the umask of whoever runs the Deployer. Windows has no execute bits at all, so Linux programs are recognised by how they start.
		start, err := contents.Peek(len(elfMagic))
		if err != nil && err != io.EOF {
			return err
		}

		if info.Mode()&0o111 != 0 || string(start) == elfMagic {
			header.Mode = 0o755
		} else {
			header.Mode = 0o644
		}

		if err := w.WriteHeader(header); err != nil {
			return err
		}

		_, err = io.Copy(w, contents)

		return err
	})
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

func versionID(contents *sha3.SHAKE) string {
	sum := make([]byte, 8)

	contents.Read(sum)

	return encoding.EncodeToString(sum)
}

// archiveID works out the version of an existing archive from its contents
func archiveID(archive []byte) (string, error) {
	gz, err := gzip.NewReader(bytes.NewReader(archive))
	if err != nil {
		return "", err
	}

	hash := sha3.NewSHAKE256()

	if _, err := io.Copy(hash, gz); err != nil {
		return "", err
	}

	return versionID(hash), nil
}

func compressStagingDir(o *bytes.Buffer, staging string) (id string, err error) {
	gz, _ := gzip.NewWriterLevel(o, gzip.BestCompression)
	hash := sha3.NewSHAKE256()
	w := tar.NewWriter(io.MultiWriter(gz, hash))

	if err = addTree(w, staging); err != nil {
		return
	}

	// close the tar writer before reading the hash, so it covers the complete archive
	if err = w.Close(); err != nil {
		return
	}

	if err = gz.Close(); err != nil {
		return
	}

	// the version comes from the uncompressed contents, so a Go update that compresses differently doesn't make everyone download the same files again
	return versionID(hash), nil
}
