# Mercury Launcher

Launcher for [Mercury Core](https://github.com/tp-link-extender/MercuryCore)-based game creation platforms

## Build

Comes with approximate sizes

### Windows

`dotnet publish --nologo -o ./out -r win-x64`  
20.55MB trimmed + no symbols

### Linux

`dotnet publish --nologo -o ./out -r linux-x64`  
20.78MB trimmed + no symbols

On NixOS, use `./publish-linux.sh` instead, which needs Podman. NixOS's own .NET SDK makes a launcher that only runs on NixOS.

## Linux environment variables

- `MERCURY_PROTON`: the Proton install folder to use. When it is not set, the newest Proton in Steam's `compatibilitytools.d` folders is used, or else the launcher's own.
- `MERCURY_WINEPREFIX`: the Wine prefix to use, instead of `~/.local/share/Mercury/prefix`.
- `MERCURY_LAUNCH_MODE`: `proton` (the default) runs Proton's Wine directly, and `umu` runs programs through `umu-run`.

## Proton

On Linux, when the `MERCURY_PROTON` environment variable is not set and Steam's `compatibilitytools.d` folders hold no Proton, the launcher downloads [UMU-Proton](https://github.com/Open-Wine-Components/umu-proton) (about 500MB) into `~/.local/share/Mercury/Proton`. The version and its SHA-256 hash are set in `Proton.fs`. After changing them, each launcher installs the new version on its next run and removes its old one. Proton installed by Steam or anything else is never changed.

## Tests

`dotnet test Tests` for the launcher, and `go test ./...` in the Deployer directory. Neither is part of a build or publish.

## Interactive deployment

Run `.\Deployer.exe` from the Deployer directory. Choose **1** for desktop clients, **2** for the Android APK, **3** for both, or **Q** to cancel. For desktop deployments, enter a local 2016 release directory or press Enter to use signed staging. Both runs desktop first and stops if it fails. Android uses the default signed APK. Explicit flags skip the menu.

## Launcher and client updates

Each time it runs, an installed launcher compares itself with the signed manifest and downloads the new one if they differ. The new launcher is used from the next run onwards.

A client's version comes from its files' contents, so redeploying unchanged files does not make players download them again.

Once a client or Studio has been updated, older versions of the same year are removed, apart from any which are still running or which contain the launcher that opens links.

## Android ARM64 releases

From the Deployer directory, build the Go program with `go build -o Deployer.exe .` and run `.\Deployer.exe -android`. The command reads the signed APK, Android SDK Build Tools and JDK from the sibling roblox-source checkout. Override the inputs with `-apk <file>` and `-build-tools <directory>`. If the bundled JDK is absent, the deployer uses JAVA_HOME or Java on PATH. The desktop launcher manifest stays unchanged.

For each new build, increase `versionCode` and set `versionName` in Android/Modern/build.gradle. Build with `assembleRelease` and sign with the original Mercury release key before deployment. The Go Deployer checks the signing certificate, package, ABI and alignment and refuses to reuse a version code for different bytes.

The website and in-app updater share one APK. Upload these two files from `setup/android/` in order:

1. `Mercury.apk` to `https://setup.mercs.dev/android/Mercury.apk`
2. `version.json` to `https://setup.mercs.dev/android/version.json`

Serve both directly over HTTPS without redirects and with `Cache-Control: no-cache`. Use `application/vnd.android.package-archive` for the APK. Build 103 checks the old update path, so users on that build must install build 104 or later manually once.

Release build 103 is the first with this updater. Install it manually once. Future builds prompt at login or session restore. Android may require enabling installs from Mercury and confirming the update. Debug builds use a different signing key and cannot update to a release in place.
