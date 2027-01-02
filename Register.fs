module Register

open Config
open Errors
open Microsoft.Win32
open Paths
open System
open System.Diagnostics
open System.IO
open Types

let registryKey = $"Software\\Classes\\{launcherScheme}"

// Register the protocol handler to this application
let registerURIWindows install =
    try
        let exePath = launcherPath install

        // A missing launcher must leave the existing protocol handler intact.
        if not (File.Exists exePath) then
            raise (FileNotFoundException("Launcher not found.", exePath))

        use key = Registry.CurrentUser.CreateSubKey(registryKey, true)

        // same as reg structure created by 2016 launcher
        key.SetValue("", $"URL: {name} Protocol")
        key.SetValue("URL Protocol", "")

        use shellKey = key.CreateSubKey "shell"
        use openKey = shellKey.CreateSubKey "open"
        use commandKey = openKey.CreateSubKey "command"

        commandKey.SetValue("", $"\"{exePath}\" \"%%1\"")

        Ok install
    with e ->
        Error(FailedToRegister e)

let runRegistrationCommand fileName (args: string array) =
    let psi = ProcessStartInfo(FileName = fileName, UseShellExecute = false)
    args |> Array.iter psi.ArgumentList.Add

    try
        use proc = Process.Start psi
        proc.WaitForExit()

        if proc.ExitCode <> 0 then
            Error(FailedToRegister(Exception $"{fileName} exited with code {proc.ExitCode}"))
        else
            Ok()
    with e ->
        Error(FailedToRegister e)

// Quote a path for a desktop file's Exec key. The quoting rules apply after the ones for every string value, where a backslash is written as 2, so each backslash the quoting adds has to be doubled as well.
let escapeDesktopExecArg (value: string) =
    let sb = Text.StringBuilder()

    for c in value do
        match c with
        | '\\' -> sb.Append(@"\\\\") |> ignore
        | '"'
        | '`'
        | '$' -> sb.Append(@"\\").Append(c) |> ignore
        | '%' -> sb.Append("%%") |> ignore
        | _ -> sb.Append(c) |> ignore

    sb.ToString()

let desktopFilename = $"{launcherScheme}.desktop"

let applicationsFolder () =
    // $XDG_DATA_HOME, or ~/.local/share when it's not set; desktop files anywhere else are never found. Without DoNotVerify this is empty when the folder doesn't exist yet.
    let dataHome =
        Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify
        )

    Path.Combine(dataHome, "applications")

let desktopPath () =
    Path.Combine(applicationsFolder (), desktopFilename)

let writeDesktopFile install =
    let path = desktopPath ()

    let contents =
        $"""
[Desktop Entry]
Name={name} Launcher
Comment=Handle {launcherScheme} links
Exec="{escapeDesktopExecArg (launcherPath install)}" %%U
Type=Application
Terminal=false
NoDisplay=false
Categories=Utility;Application;
MimeType=x-scheme-handler/{launcherScheme};
"""

    Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
    File.WriteAllText(path, contents)

let registerURILinux install =
    try
        let launcher = launcherPath install

        let execute =
            UnixFileMode.UserExecute
            ||| UnixFileMode.GroupExecute
            ||| UnixFileMode.OtherExecute

        File.SetUnixFileMode(launcher, File.GetUnixFileMode launcher ||| execute)
        writeDesktopFile install

        runRegistrationCommand "xdg-mime" [| "default"; desktopFilename; $"x-scheme-handler/{launcherScheme}" |]
        >>= fun () -> Ok install
    with e ->
        Error(FailedToRegister e)

// whether the registered protocol handler is the launcher in this folder
let opensLinks (folder: string) =
    let folder = folder + string Path.DirectorySeparatorChar

    try
        if OperatingSystem.IsWindows() then
            use key = Registry.CurrentUser.OpenSubKey $"{registryKey}\\shell\\open\\command"

            not (isNull key)
            && (string (key.GetValue "")).Contains(folder, StringComparison.OrdinalIgnoreCase)
        else
            File.ReadAllText(desktopPath ()).Contains(escapeDesktopExecArg folder)
    with _ ->
        false

let registerHandler ticket install =
    let registered =
        if OperatingSystem.IsWindows() then
            registerURIWindows install
        else
            registerURILinux install

    match registered with
    | Error e when ticket <> "" ->
        // a ticket comes from a link, so a handler is already registered and works, even if it's for an older version
        eprintfn $"Could not register the link handler: {errorMessage e}"
        Ok install
    | result -> result
