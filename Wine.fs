module Wine

open Config
open Files
open Paths
open Proton
open System
open System.Diagnostics
open System.IO
open Types
open Window

let applyNvidiaEnvironment (psi: ProcessStartInfo) =
    if File.Exists "/proc/driver/nvidia/version" then
        psi.Environment["__NV_PRIME_RENDER_OFFLOAD"] <- "1"
        psi.Environment["__GLX_VENDOR_LIBRARY_NAME"] <- "nvidia"

type LaunchMode =
    | Proton
    | Umu

// MERCURY_LAUNCH_MODE selects how Linux starts a Windows executable: "proton" (the default) runs Proton's wine directly, and "umu" runs it through umu-run
let launchMode () =
    match Environment.GetEnvironmentVariable "MERCURY_LAUNCH_MODE" with
    | null
    | ""
    | "proton" -> Proton
    | "umu" -> Umu
    | other -> failwith $"MERCURY_LAUNCH_MODE must be umu or proton, not {other}"

// Wine only makes the drives when it makes the dosdevices folder itself, and Proton's default prefix comes with an empty one, so add them as Proton does
let addDrives (prefix: string) =
    let dosdevices = Path.Combine(prefix, "dosdevices")
    Directory.CreateDirectory dosdevices |> ignore

    for drive, target in [ "c:", "../drive_c"; "z:", "/" ] do
        let path = Path.Combine(dosdevices, drive)

        if isNull (FileInfo(path).LinkTarget) then
            File.CreateSymbolicLink(path, target) |> ignore

let winePrefix () =
    match Environment.GetEnvironmentVariable "MERCURY_WINEPREFIX" with
    | null
    | "" -> Path.Combine(appData (), name, "prefix")
    | path -> path

// the same environment variables umu-run sets
let configureWine (prefix: string) (psi: ProcessStartInfo) =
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

// pass the arguments directly instead of building a shell command, so characters in the join URL (e.g. '?' or '&') are not interpreted by a shell
let processInfo (fileName: string) (args: string seq) =
    let psi = ProcessStartInfo(FileName = fileName, UseShellExecute = false)
    Seq.iter psi.ArgumentList.Add args
    psi

// a prefix needs filling and booting when it has never been run, or when its first boot was cut short; Studio is 32-bit, so syswow64 must be complete too
let isPrefixComplete (prefix: string) =
    File.Exists(Path.Combine(prefix, "drive_c", "windows", "system32", "kernel32.dll"))
    && File.Exists(Path.Combine(prefix, "drive_c", "windows", "syswow64", "user32.dll"))

// as Proton does on first run, copy Proton's default prefix in. Most of drive_c is links into Proton's own lib folder, which would dangle in the new prefix, so drive_c is copied with the links followed. The top level keeps its links, since the drive letters (dosdevices) point at ../drive_c. What is already there is never overwritten.
let fillPrefix (proton: string) (prefix: string) =
    let defaultPrefix = Path.Combine(proton, "files", "share", "default_pfx")

    if Directory.Exists defaultPrefix then
        copyMissing true (Path.Combine(defaultPrefix, "drive_c")) (Path.Combine(prefix, "drive_c"))
        copyMissing false defaultPrefix prefix

let preparePrefix (proton: string) (prefix: string) =
    let complete = isPrefixComplete prefix

    if not complete then
        fillPrefix proton prefix

    // even for a complete prefix, to repair one made without them
    addDrives prefix

    if not complete then
        let boot = processInfo (winePath proton) [ "wineboot"; "-u" ]
        configureWine prefix boot

        use bootProcess = Process.Start boot
        bootProcess.WaitForExit()

// runs Proton's wine directly, without the seccomp filter that umu-run's WINELOADERNOEXEC brings
let startWithProton (exePath: string) (args: string array) =
    let proton = protonFolder ()
    let wine = winePath proton

    if not (File.Exists wine) then
        failwith $"{wine} does not exist"

    let prefix = winePrefix ()
    preparePrefix proton prefix

    let psi = processInfo wine (Array.append [| exePath |] args)
    psi.WorkingDirectory <- Path.GetDirectoryName exePath
    configureWine prefix psi

    Process.Start psi

let startWithUmu (exePath: string) (args: string array) =
    let psi = processInfo "umu-run" (Array.append [| exePath |] args)
    applyNvidiaEnvironment psi

    Process.Start psi

// starts a Windows executable on Linux
let startWithWine (exePath: string) (args: string array) =
    match launchMode () with
    | Umu -> startWithUmu exePath args
    | _ -> startWithProton exePath args

// installs Proton if this system needs it to start anything
let ensureRuntime (u: Event<Update list>) =
    if not (OperatingSystem.IsWindows()) && launchMode () = Proton then
        ensureProton u
    else
        Ok()
