module SelfUpdate

open Download
open Paths
open System
open System.IO
open System.Net.Http
open Types
open Verify
open Window

let verifyLauncher (entry: LauncherEntry) =
    verifyDownload "launcher" LauncherMismatch entry.Size entry.Hash

// Windows won't replace or delete a running program, but it will rename one, so a launcher in use is moved aside under this suffix and removed by a later run
let replacedLauncherSuffix = ".old"

let removeReplacedLaunchers (path: string) =
    try
        for old in Directory.GetFiles(Path.GetDirectoryName path, $".{Path.GetFileName path}.*{replacedLauncherSuffix}") do
            try
                File.Delete old
            with _ ->
                ()
    with _ ->
        ()

let replaceLauncher (tempPath: string) (path: string) =
    try
        File.Move(tempPath, path, true)
    with _ when File.Exists path ->
        let oldPath =
            Path.Combine(
                Path.GetDirectoryName path,
                $".{Path.GetFileName path}.{Path.GetRandomFileName()}{replacedLauncherSuffix}"
            )

        File.Move(path, oldPath)

        try
            File.Move(tempPath, path)
        with _ ->
            // the URL handler points at this path, so never leave it empty
            if not (File.Exists path) then
                File.Move(oldPath, path)

            reraise ()

let saveLauncher install (sourcePath: string) =
    let path = launcherPath install

    let tempPath =
        Path.Combine(Path.GetDirectoryName path, $".{Path.GetFileName path}.{Path.GetRandomFileName()}")

    try
        File.Copy(sourcePath, tempPath)

        // Studio runs don't register the URL handler, which is what otherwise makes the launcher executable
        if not (OperatingSystem.IsWindows()) then
            File.SetUnixFileMode(tempPath, enum<UnixFileMode> 0o755)

        replaceLauncher tempPath path
        Ok install
    with e ->
        try
            File.Delete tempPath
        with _ ->
            ()

        Error(FailedToInstall("launcher", e))

// Installs the launcher the manifest describes, replacing an older one. The new one is used from the next run onwards.
let installLauncher (client: HttpClient) (u: Event<Update list>) (manifest: SetupManifest) install =
    let path = launcherPath install
    removeReplacedLaunchers path

    let exists = File.Exists path

    if exists && (verifyLauncher manifest.Launcher path).IsOk then
        Ok install
    else
        u.Trigger [ Text "Downloading launcher..." ]

        let installed =
            download client u setupUrl "launcher" (launcherFilename ()) maxLauncherDownloadSize (fun downloadPath ->
                verifyLauncher manifest.Launcher downloadPath
                >>= trigger u [ Text "Installing launcher..." ]
                >>= saveLauncher install)

        match installed with
        | Error e when exists && File.Exists path ->
            // the launcher that's already there still works, so a failed update shouldn't stop anyone playing
            eprintfn $"Could not update the launcher: {e}"
            Ok install
        | result -> result
