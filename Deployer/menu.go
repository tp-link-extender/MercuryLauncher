package main

import (
	"bufio"
	"fmt"
	"io"
	"strings"
)

type deployment struct {
	desktop, android bool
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
			return deployment{
				android: true,
			}, nil
		case "1", "3":
			fmt.Fprint(out, "2016 release directory (Enter for signed staging): ")

			if !scanner.Scan() {
				return deployment{}, scanner.Err()
			}

			path := strings.Trim(strings.TrimSpace(scanner.Text()), `"`)

			return deployment{
				desktop: true,
				android: choice == "3",
				release: path,
			}, nil
		}

		fmt.Fprintln(out, "Invalid choice. Please try again.")
	}
}
