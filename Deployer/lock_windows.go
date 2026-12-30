package main

import (
	"path/filepath"
	"syscall"
)

// FILE_FLAG_DELETE_ON_CLOSE, which the syscall package leaves out
const deleteOnClose = 0x0400_0000

// lockDir stops other Deployers from locking the same directory until it's unlocked. The system unlocks it if the Deployer is interrupted.
func lockDir(dir string) (unlock func(), err error) {
	path, err := syscall.UTF16PtrFromString(filepath.Join(dir, ".lock"))
	if err != nil {
		return nil, err
	}

	// sharing the file with nobody makes opening it again fail for as long as it's open here
	handle, err := syscall.CreateFile(path, syscall.GENERIC_WRITE, 0, nil, syscall.OPEN_ALWAYS, deleteOnClose, 0)
	if err != nil {
		return nil, err
	}

	return func() {
		syscall.CloseHandle(handle)
	}, nil
}
