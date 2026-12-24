module Launch

open Config
open Paths
open System
open System.Diagnostics
open System.IO
open Types

let startProcess (exePath: string) (args: string array) = Process.Start(exePath, args)

let applyNvidiaEnvironment (psi: ProcessStartInfo) =
    if File.Exists "/proc/driver/nvidia/version" then
        psi.Environment["__NV_PRIME_RENDER_OFFLOAD"] <- "1"
        psi.Environment["__GLX_VENDOR_LIBRARY_NAME"] <- "nvidia"

// MERCURY_LAUNCH_MODE selects how Linux starts a Windows executable: "proton" (the default) runs Proton's wine directly, and "umu" runs it through umu-run
let launchMode () =
    match Environment.GetEnvironmentVariable "MERCURY_LAUNCH_MODE" with
    | null
    | ""
    | "proton" -> "proton"
    | "umu" -> "umu"
    | other -> failwith $"MERCURY_LAUNCH_MODE must be umu or proton, not {other}"

// the newest Proton install in Steam's compatibilitytools.d folders (the same places umu and Steam use), found by its wine binary
let findProton () =
    let home = Environment.GetFolderPath Environment.SpecialFolder.UserProfile

    [ Path.Combine(appData (), "Steam", "compatibilitytools.d")
      Path.Combine(home, ".steam", "root", "compatibilitytools.d")
      Path.Combine(home, ".steam", "steam", "compatibilitytools.d") ]
    |> List.filter Directory.Exists
    |> List.collect (fun dir -> Directory.GetDirectories dir |> List.ofArray)
    |> List.filter (fun folder -> File.Exists(Path.Combine(folder, "files", "bin", "wine")))
    |> List.sortByDescending Directory.GetLastWriteTimeUtc
    |> List.tryHead

// the MERCURY_PROTON environment variable picks the Proton install folder; when it is not set, the newest Proton install found is used
let protonFolder () =
    match Environment.GetEnvironmentVariable "MERCURY_PROTON" with
    | null
    | "" ->
        match findProton () with
        | Some folder -> folder
        | None -> failwith "no Proton install found in Steam's compatibilitytools.d folders; set the MERCURY_PROTON environment variable to a Proton install folder"
    | path -> path

// Copies everything in a folder which the destination doesn't already have, keeping permissions and modification times. `cp -n` would do, but it reports files it skips as a failure in GNU coreutils 9.2 to 9.4.
let rec copyMissing followLinks (source: string) (destination: string) =
    Directory.CreateDirectory destination |> ignore

    for entry in DirectoryInfo(source).GetFileSystemInfos() do
        let target = Path.Combine(destination, entry.Name)
        // a link counts as there even if what it points to isn't
        let targetIsLink = not (isNull (FileInfo(target).LinkTarget))
        let missing = not (targetIsLink || Path.Exists target)

        if not followLinks && not (isNull entry.LinkTarget) then
            if missing then
                File.CreateSymbolicLink(target, entry.LinkTarget) |> ignore
        elif entry :? DirectoryInfo then
            // don't copy through a link to somewhere else, such as the user's own documents
            if not targetIsLink then
                copyMissing followLinks entry.FullName target

                if missing then
                    File.SetUnixFileMode(target, File.GetUnixFileMode entry.FullName)
                    Directory.SetLastWriteTimeUtc(target, Directory.GetLastWriteTimeUtc entry.FullName)
        elif missing then
            // this follows links, and keeps the permissions and modification time
            File.Copy(entry.FullName, target)

// Wine only makes the drives when it makes the dosdevices folder itself, and Proton's default prefix comes with an empty one, so add them as Proton does
let addDrives (prefix: string) =
    let dosdevices = Path.Combine(prefix, "dosdevices")
    Directory.CreateDirectory dosdevices |> ignore

    for drive, target in [ "c:", "../drive_c"; "z:", "/" ] do
        let path = Path.Combine(dosdevices, drive)

        if isNull (FileInfo(path).LinkTarget) then
            File.CreateSymbolicLink(path, target) |> ignore

// runs Proton's wine directly, with the same prefix and environment variables umu-run sets, and without the seccomp filter that umu-run's WINELOADERNOEXEC brings
let startProcessProton (exePath: string) (args: string array) =
    let proton = protonFolder ()

    let wine = Path.Combine(proton, "files", "bin", "wine")

    if not (File.Exists wine) then
        failwith $"{wine} does not exist"

    let prefix =
        match Environment.GetEnvironmentVariable "MERCURY_WINEPREFIX" with
        | null
        | "" -> Path.Combine(appData (), name, "prefix")
        | path -> path

    let configure (psi: ProcessStartInfo) =
        psi.Environment["WINEPREFIX"] <- prefix
        psi.Environment["WINEFSYNC"] <- "1"
        psi.Environment["WINE_LARGE_ADDRESS_AWARE"] <- "1"
        // Wine prints a fixme: line for every unimplemented call it runs into, which fills the terminal with stub notices. Turn those channels off, keeping err: lines, unless the user asked for a specific WINEDEBUG.
        let winedebug =
            match psi.Environment.TryGetValue "WINEDEBUG" with
            | true, value -> value
            | _ -> null
        if String.IsNullOrEmpty winedebug then
            psi.Environment["WINEDEBUG"] <- "fixme-all"
        // Wine normally runs 32-bit programs with 32-bit Linux libraries. Where the system can't load those (such as NixOS), wow64 mode runs them with only the 64-bit ones.
        if not (File.Exists "/lib/ld-linux.so.2" || psi.Environment.ContainsKey "WINEARCH") then
            psi.Environment["WINEARCH"] <- "wow64"
        applyNvidiaEnvironment psi

    // a prefix needs filling and booting when it has never been run, or when its first boot was cut short; Studio is 32-bit, so syswow64 must be complete too
    let complete =
        File.Exists(Path.Combine(prefix, "drive_c", "windows", "system32", "kernel32.dll"))
        && File.Exists(Path.Combine(prefix, "drive_c", "windows", "syswow64", "user32.dll"))

    if not complete then
        // as Proton does on first run, copy Proton's default prefix in first. Most of drive_c is links into Proton's own lib folder, which would dangle in the new prefix, so drive_c is copied with the links followed. The top level keeps its links, since the drive letters (dosdevices) point at ../drive_c. What is already there is never overwritten.
        let defaultPrefix = Path.Combine(proton, "files", "share", "default_pfx")

        if Directory.Exists defaultPrefix then
            copyMissing true (Path.Combine(defaultPrefix, "drive_c")) (Path.Combine(prefix, "drive_c"))
            copyMissing false defaultPrefix prefix

    // outside the check above, to also repair a prefix made without them
    addDrives prefix

    if not complete then
        let boot = ProcessStartInfo(FileName = wine, UseShellExecute = false)
        boot.ArgumentList.Add "wineboot"
        boot.ArgumentList.Add "-u"
        configure boot

        use bootProcess = Process.Start boot
        bootProcess.WaitForExit()

    let psi =
        ProcessStartInfo(FileName = wine, UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName exePath)

    psi.ArgumentList.Add exePath
    args |> Array.iter psi.ArgumentList.Add
    configure psi

    Process.Start psi

let startProcessUmu (exePath: string) (args: string array) =
    match launchMode () with
    | "proton" -> startProcessProton exePath args
    | _ ->
        // pass the arguments directly instead of building a shell command, so characters in the join URL (e.g. '?' or '&') are not interpreted by bash
        let psi =
            ProcessStartInfo(FileName = "umu-run", UseShellExecute = false)

        psi.ArgumentList.Add exePath
        args |> Array.iter psi.ArgumentList.Add
        applyNvidiaEnvironment psi

        Process.Start psi

let launch ticket install =
    let procArgs = [| $"--play"; "-a"; authUrl; "-t"; authTicket; "-j"; joinUrl ticket install.Year |]

    if Environment.OSVersion.Platform = PlatformID.Win32NT then
        try
            Ok(startProcess (playerPath install) procArgs)
        with e ->
            Error(FailedToLaunch e)
    else
        try
            Ok(startProcessUmu (playerPath install) procArgs)
        with e ->
            Error(FailedToLaunchUmu e)

let checkThatItLaunchedCorrectly (p: Process) =
    if p.HasExited then Error ClientNotFound else Ok()
