// Mercury Setup Deployer 5
// The only setup deployer that isn't overengineered (again!)

package main

import (
	"flag"
	"fmt"
	"os"
	"path/filepath"
	"strings"
)

const (
	algorithm = "sha3-256"
	defaultSigningKey = "signing-key.pem"
	name = "Mercury"
	output = "./setup"
	staging = "./staging"
	stagingD = staging + "/%s"
)

func deployerRoot() string {
	if exe, err := os.Executable(); err == nil && strings.EqualFold(filepath.Base(exe), "Deployer.exe") {
		return filepath.Dir(exe)
	}

	return "."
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

	release := flag.String("release", "", "complete 2016 release directory for local packages")
	android := flag.Bool("android", false, "stage the signed Mercury ARM64 APK and update feed")
	apk := flag.String("apk", "", "signed APK path for -android (defaults to the sibling AndroidTools release)")
	buildTools := flag.String("build-tools", "", "Android SDK build-tools directory for -android")
	signed := flag.Bool("signed", false, "build the signed setup from staging without prompting")
	keyFlag := flag.String("key", "", "path to the ECDSA P-256 PKCS#8 signing key (default $MERCURY_SIGNING_KEY or signing-key.pem)")

	flag.Parse()

	if flag.NArg() != 0 || *release != "" && (*signed || *keyFlag != "") || *android && (*release != "" || *signed || *keyFlag != "") || !*android && (*apk != "" || *buildTools != "") {
		flag.Usage()
		os.Exit(2)
	}

	plan := deployment{
		desktop: !*android,
		android: *android,
		release: *release,
	}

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
			if err := deploySigned(resolveSigningKeyPath(*keyFlag)); err != nil {
				fmt.Println("Signed deployment failed:", err)
				os.Exit(1)
			}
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
