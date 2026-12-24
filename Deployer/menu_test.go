package main

import (
	"strings"
	"testing"
)

func TestPromptDeployment(t *testing.T) {
	for _, tc := range []struct {
		name, input string
		want deployment
	}{
		{
			"desktop",
			"1\r\n\"D:\\Client Build\"\r\n",
			deployment{
				desktop: true,
				release: `D:\Client Build`,
			},
		},
		{
			"desktop signed",
			"1\n\n",
			deployment{
				desktop: true,
			},
		},
		{
			"android",
			"2\n",
			deployment{
				android: true,
			},
		},
		{
			"both",
			" 3 \nReleaseClient\n",
			deployment{
				desktop: true,
				android: true,
				release: "ReleaseClient",
			},
		},
		{
			"both signed",
			"3\n\n",
			deployment{
				desktop: true,
				android: true,
			},
		},
		{
			"retry",
			"\n4\n2\n",
			deployment{
				android: true,
			},
		},
		{"cancel", "Q\n", deployment{}},
		{"closed input", "", deployment{}},
		{"missing path response", "3\n", deployment{}},
	} {
		t.Run(tc.name, func(t *testing.T) {
			var out strings.Builder

			got, err := promptDeployment(strings.NewReader(tc.input), &out)
			if err != nil || got != tc.want {
				t.Fatalf("got %+v, %v; want %+v", got, err, tc.want)
			}

			if got.android && !got.desktop && strings.Contains(out.String(), "release directory") {
				t.Fatal("Android-only deployment prompted for desktop files")
			}
		})
	}
}
