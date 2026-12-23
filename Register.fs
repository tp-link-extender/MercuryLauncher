module Register

open Config
open Microsoft.Win32
open Paths
open System
open System.Diagnostics
open System.IO
open Types

// Register the protocol handler to this application
let registerURIWindows (p, year, v) =
    try
        let key =
            Registry.CurrentUser.CreateSubKey($"Software\\Classes\\{launcherScheme}", true)

        // same as reg structure created by 2016 launcher
        key.SetValue("", $"URL: {name} Protocol")
        key.SetValue("URL Protocol", "")

        let shellKey = key.CreateSubKey "shell"
        let openKey = shellKey.CreateSubKey "open"
        let commandKey = openKey.CreateSubKey "command"

        let exePath = launcherPath p year v
        commandKey.SetValue("", $"\"{exePath}\" \"%%1\"")

        Ok(p, year, v)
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

let chmodExec execPath = runRegistrationCommand "chmod" [| "+x"; execPath |]

// Quote a path for a desktop file's Exec key. The quoting rules apply after the ones for every string value, where a backslash is written as 2, so each backslash the quoting adds has to be doubled as well.
let escapeDesktopExecArg (value: string) =
    let sb = Text.StringBuilder()

    for c in value do
        match c with
        | '\\' -> sb.Append(@"\\\\") |> ignore
        | '"' | '`' | '$' -> sb.Append(@"\\").Append(c) |> ignore
        | '%' -> sb.Append("%%") |> ignore
        | _ -> sb.Append(c) |> ignore

    sb.ToString()

let registerURILinux (p, year, v) =
    // $XDG_DATA_HOME, or ~/.local/share when it's not set; desktop files anywhere else are never found. Without DoNotVerify this is empty when the folder doesn't exist yet.
    let dataHome =
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify)

    let applicationsDir = Path.Combine(dataHome, "applications")

    printfn "%s" applicationsDir

    let execPath = launcherPath p year v
    let desktopFilename = $"{name.ToLowerInvariant()}-launcher.desktop"
    let desktopPath = Path.Combine(applicationsDir, desktopFilename)

    let desktopContents =
        $"""
[Desktop Entry]
Name={name} Launcher
Comment=Handle {launcherScheme} links
Exec="{escapeDesktopExecArg execPath}" %%U
Type=Application
Terminal=false
NoDisplay=false
Categories=Utility;Application;
MimeType=x-scheme-handler/{launcherScheme};
"""

    try
        Directory.CreateDirectory applicationsDir |> ignore
        File.WriteAllText(desktopPath, desktopContents)

        match chmodExec execPath with
        | Error e -> Error e
        | Ok () ->
            match runRegistrationCommand "xdg-mime" [| "default"; desktopFilename; $"x-scheme-handler/{launcherScheme}" |] with
            | Error e -> Error e
            | Ok () -> Ok(p, year, v)
    with e ->
        Error(FailedToRegister e)
