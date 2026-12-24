module Install

open Archive
open Config
open Download
open Files
open Paths
open SelfUpdate
open System
open System.IO
open System.IO.Compression
open System.Net.Http
open Types
open Verify
open Window

let verifyClient (manifest: ManifestEntry) =
    verifyDownload "client" ClientMismatch manifest.Size manifest.Hash

let untarClient executable install (archivePath: string) =
    let path = versionPath install
    let installParent = Path.GetDirectoryName path

    let stagingDir =
        Path.Combine(installParent, $".version-{install.Version}-{Path.GetRandomFileName()}")

    let backupDir =
        Path.Combine(installParent, $".version-{install.Version}-backup-{Path.GetRandomFileName()}")

    let tryDeleteDirectory directory =
        try
            if Directory.Exists directory then
                Directory.Delete(directory, true)
        with _ ->
            ()

    // each install is staged in full before it's moved into place, so its executable being there means the install is complete
    let installed () = File.Exists(executable install)

    try
        printfn $"Staging install for {path}"

        Directory.CreateDirectory stagingDir |> ignore

        // decompress straight from the archive file into the staging folder, which starts out empty, and only extract regular files and directories so no entry can redirect a later one through a symlink
        do
            use gz = new GZipStream(File.OpenRead archivePath, CompressionMode.Decompress)
            extractTar gz stagingDir

        lockInstalls installParent (fun () ->
            // Another launcher may have finished installing this version during the download, and its client may be running from there, so leave that install alone.
            if not (installed ()) then
                // Keep the existing installation until the full replacement has been extracted.
                if Directory.Exists path then
                    Directory.Move(path, backupDir)

                try
                    Directory.Move(stagingDir, path)
                with _ ->
                    if Directory.Exists backupDir then
                        Directory.Move(backupDir, path)

                    reraise ())

        // A leftover backup is preferable to reporting a failed install after the new version is live.
        tryDeleteDirectory stagingDir
        tryDeleteDirectory backupDir

        printfn $"Client installed to {path}"

        Ok install

    with e ->
        tryDeleteDirectory stagingDir
        Error(FailedToInstall("client", e))

let downloadAndInstallClient (client: HttpClient) (u: Event<Update list>) executable (manifest: ManifestEntry) install =
    if File.Exists(executable install) then
        Ok install
    else
        download client u (setupUrlFor install.Year) "client" manifest.Version maxClientDownloadSize (fun archivePath ->
            verifyClient manifest archivePath
            >>= trigger u [ Indeterminate true; Text "Installing client..." ]
            >>= untarClient executable install)

let installVersion client (u: Event<Update list>) year executable (manifest: SetupManifest) =
    log {
        Base = installBase ()
        Year = year
        Version = manifest.Client.Version
    }
    >>= trigger u [ Text "Downloading client..." ]
    >>= downloadAndInstallClient client u executable manifest.Client
    >>= installLauncher client u manifest
    >>= log

// the most recently written installed version folder for a year, or None when that year has no install
let installedVersionFolder year =
    let path = yearPath (installBase ()) year

    if Directory.Exists path then
        Directory.GetDirectories(path, "version-*")
        |> Array.sortByDescending Directory.GetLastWriteTimeUtc
        |> Array.tryHead
    else
        None
