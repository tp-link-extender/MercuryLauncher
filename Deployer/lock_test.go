package main

import (
	"bufio"
	"os"
	"os/exec"
	"testing"
)

func TestLockDir(t *testing.T) {
	// run as the child below, which holds the lock until it's killed
	if dir := os.Getenv("DEPLOYER_TEST_LOCK"); dir != "" {
		if _, err := lockDir(dir); err != nil {
			t.Fatal(err)
		}

		os.Stdout.WriteString("locked\n")

		select {}
	}

	dir := t.TempDir()
	child := exec.Command(os.Args[0], "-test.run=^TestLockDir$")

	child.Env = append(os.Environ(), "DEPLOYER_TEST_LOCK="+dir)

	stdout, err := child.StdoutPipe()
	if err != nil {
		t.Fatal(err)
	}

	if err := child.Start(); err != nil {
		t.Fatal(err)
	}

	defer child.Process.Kill()

	if line, err := bufio.NewReader(stdout).ReadString('\n'); err != nil || line != "locked\n" {
		t.Fatalf("the child did not lock the directory: %q, %v", line, err)
	}

	if _, err := lockDir(dir); err == nil {
		t.Fatal("locked a directory which another process has locked")
	}

	// an interrupted deployment must not block the next one
	child.Process.Kill()
	child.Wait()

	for range 2 {
		unlock, err := lockDir(dir)
		if err != nil {
			t.Fatal(err)
		}

		unlock()
	}

	if files, err := os.ReadDir(dir); err != nil || len(files) != 0 {
		t.Errorf("locking left files behind: %v, %v", files, err)
	}
}
