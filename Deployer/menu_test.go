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
			name: "desktop",
			input: "1\r\n\"D:\\Client Build\"\r\n",
			want: {
				desktop: true,
				release: `D:\Client Build`,
			},
		},
		{
			name: "desktop signed",
			input: "1\n\n",
			want: {
				desktop: true,
			},
		},
		{
			name: "android",
			input: "2\n",
			want: {
				android: true,
			},
		},
		{
			name: "both",
			input: " 3 \nReleaseClient\n",
			want: {
				desktop: true,
				android: true,
				release: "ReleaseClient",
			},
		},
		{
			name: "both signed",
			input: "3\n\n",
			want: {
				desktop: true,
				android: true,
			},
		},
		{
			name: "retry",
			input: "\n4\n2\n",
			want: {
				android: true,
			},
		},
		{
			name: "cancel",
			input: "Q\n",
			want: {},
		},
		{
			name: "closed input",
			input: "",
			want: {},
		},
		{
			name: "missing path response",
			input: "3\n",
			want: {},
		},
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
