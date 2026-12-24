//go:build unix

package main

import (
	"os"
	"syscall"
)

// lockDir stops other Deployers from locking the same directory until it's unlocked. The system unlocks it if the Deployer is interrupted.
func lockDir(dir string) (unlock func(), err error) {
	file, err := os.Open(dir)
	if err != nil {
		return nil, err
	}

	if err := syscall.Flock(int(file.Fd()), syscall.LOCK_EX|syscall.LOCK_NB); err != nil {
		file.Close()
		return nil, err
	}

	return func() {
		file.Close()
	}, nil
}
