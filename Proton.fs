module Proton

open Config
open Download
open Install
open Paths
open System
open System.Formats.Tar
open System.IO
open System.IO.Compression
open System.Net.Http
open System.Security.Cryptography
open Types
open Window

// The Proton the launcher installs for itself when there is no other. To update it, change all 3 of these from a release at https://github.com/Open-Wine-Components/umu-proton/releases
let protonRelease = "UMU-Proton-11.0-2e"
let protonName = $"{protonRelease}-x86_64"
let protonHash = "6c5c2fdcef91c5c2a604625ce75008e5a3bada1a5a3317db6dbff2f33211aa9a"

let protonUrl =
    $"https://github.com/Open-Wine-Components/umu-proton/releases/download/{protonRelease}"

let maxProtonDownloadSize = 2L * 1024L * 1024L * 1024L

// where the launcher keeps the Proton it installs, away from Steam's folders so it only ever removes its own
let managedProtonRoot () = Path.Combine(installBase (), "Proton")

let managedProton () =
    Path.Combine(managedProtonRoot (), protonName)

let winePath proton =
    Path.Combine(proton, "files", "bin", "wine")

// the newest Proton install in Steam's compatibilitytools.d folders (the same places umu and Steam use), found by its wine binary
let findProton () =
    let home = Environment.GetFolderPath Environment.SpecialFolder.UserProfile

    [
        Path.Combine(appData (), "Steam", "compatibilitytools.d")
        Path.Combine(home, ".steam", "root", "compatibilitytools.d")
        Path.Combine(home, ".steam", "steam", "compatibilitytools.d")
    ]
    |> List.filter Directory.Exists
    |> List.collect (fun dir -> Directory.GetDirectories dir |> List.ofArray)
    |> List.filter (winePath >> File.Exists)
    |> List.sortByDescending Directory.GetLastWriteTimeUtc
    |> List.tryHead

// the Proton set by the user or already installed for Steam, which the launcher uses as it is
let userProton () =
    match Environment.GetEnvironmentVariable "MERCURY_PROTON" with
    | null
    | "" -> findProton ()
    | path -> Some path

let protonFolder () =
    match userProton () with
    | Some folder -> folder
    | None when File.Exists(winePath (managedProton ())) -> managedProton ()
    | None ->
        failwith
            "Proton is not installed. Run the launcher once to install it, or set the MERCURY_PROTON environment variable to a Proton install folder."

let verifyProton (expectedHash: string) (path: string) =
    let hash =
        use stream = File.OpenRead path
        Convert.ToHexString(SHA256.HashData stream).ToLowerInvariant()

    if hash = expectedHash then
        Ok path
    else
        Error(
            FailedToInstall(
                "Proton runtime",
                InvalidDataException "The downloaded Proton does not match its expected SHA-256 hash."
            )
        )

// Unpacks an archive holding one folder called `folderName` into `root`. Like client installs, it's staged in full first, so the folder being there means it is complete. Proton's archive is full of links, which extractTar refuses, so this uses .NET's extraction.
let untarProton (root: string) (folderName: string) (archivePath: string) =
    let path = Path.Combine(root, folderName)
    let stagingDir = Path.Combine(root, $".{folderName}-{Path.GetRandomFileName()}")

    try
        try
            Directory.CreateDirectory stagingDir |> ignore

            do
                use gz = new GZipStream(File.OpenRead archivePath, CompressionMode.Decompress)
                TarFile.ExtractToDirectory(gz, stagingDir, false)

            lockInstalls root (fun () ->
                // another launcher may have finished first, and a game may be running from its install
                if not (File.Exists(winePath path)) then
                    if Directory.Exists path then
                        Directory.Delete(path, true)

                    Directory.Move(Path.Combine(stagingDir, folderName), path))

            Ok path
        with e ->
            Error(FailedToInstall("Proton runtime", e))
    finally
        try
            Directory.Delete(stagingDir, true)
        with _ ->
            ()

// whether any program, such as wineserver, is running from a folder
let runningFrom (folder: string) =
    let folder = folder + string Path.DirectorySeparatorChar

    Directory.GetDirectories "/proc"
    |> Array.exists (fun proc ->
        try
            match FileInfo(Path.Combine(proc, "exe")).LinkTarget with
            | null -> false
            | exe -> exe.StartsWith(folder, StringComparison.Ordinal)
        with _ ->
            false)

// removes Proton versions from earlier launchers, and staging folders left behind by interrupted installs
let removeOldProtons (root: string) (current: string) =
    let leftoverCutoff = DateTime.UtcNow.AddDays -1.0

    for folder in Directory.GetDirectories root do
        let folderName = Path.GetFileName folder
        let leftover = folderName.StartsWith '.'

        if
            folderName <> current
            && (not leftover || Directory.GetLastWriteTimeUtc folder < leftoverCutoff)
            && not (runningFrom folder)
        then
            try
                Directory.Delete(folder, true)
            with e ->
                eprintfn $"Could not remove {folder}: {e.Message}"

// Installs the launcher's own Proton if there is no other to use
let ensureProton (u: Event<Update list>) =
    if OperatingSystem.IsWindows() || (userProton ()).IsSome then
        Ok()
    else
        let root = managedProtonRoot ()

        let installed =
            if File.Exists(winePath (managedProton ())) then
                Ok(managedProton ())
            else
                printfn $"Installing {protonName} to {root}"
                u.Trigger [ Text "Downloading Proton..."; Indeterminate true ]
                use client = new HttpClient()

                download
                    client
                    u
                    protonUrl
                    "Proton runtime"
                    $"{protonName}.tar.gz"
                    maxProtonDownloadSize
                    (fun archivePath ->
                        u.Trigger [ Indeterminate true; Text "Installing Proton..." ]

                        verifyProton protonHash archivePath
                        >>= fun verified ->
                            Directory.CreateDirectory root |> ignore
                            untarProton root protonName verified)

        installed
        >>= fun _ ->
            removeOldProtons root protonName
            Ok()
