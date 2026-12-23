module Paths

open Config
open System
open System.IO
open Types

let url = $"https://{domain}"
let setupUrl = $"https://setup.{domain}"
let authUrl = $"{url}/negotiate" // /Login/Negotiate.ashx

let joinUrl (ticket: string) year =
    let ticket = Uri.EscapeDataString ticket

    match year with
    // the 2013 client fetches its join script through WinInet, which under Wine fails to read the HTTPS response (the client just shows "Unable to join game"), so use plain HTTP there. the 2016 client uses a newer HTTP stack and handles HTTPS fine. use the www host so the request is not redirected to HTTPS first. the join script is signed and the ticket is single-use, so this does not let the client run untrusted code.
    | Client2013 when Environment.OSVersion.Platform <> PlatformID.Win32NT ->
        $"http://www.{domain}/game/join?ticket=%s{ticket}"
    | Client2013 -> $"https://{domain}/game/join?ticket=%s{ticket}"
    | Client2016 -> $"https://{domain}/game/join/2016?ticket=%s{ticket}"

let setupUrlFor year =
    $"{setupUrl}/{versionString year}/{launcherPlatform ()}"

let launcherScheme = $"{name.ToLowerInvariant()}-launcher"
let authTicket = "test" // LRORL

let validateVersion (v: string) =
    if v.Length = 0 then
        Error VersionMissing
    elif v.Length > 13 then
        Error VersionTooLong
    elif v.Length < 13 then
        Error VersionInvalid
    elif not (v |> Seq.forall (fun c -> (c >= '0' && c <= '9') || (c >= 'a' && c <= 'v'))) then
        // the deployer names each version with 13 characters of base32 using the alphabet 0-9 and a-v, so only allow exactly that
        Error VersionInvalid
    else
        Ok v

// add the versions directory to the path
let versionsPath s = Path.Combine(s, "Versions")

// add the year (2013 / 2016) directory to the path
let yearPath s =
    function
    | Client2013 -> Path.Combine(versionsPath s, "2013")
    | Client2016 -> Path.Combine(versionsPath s, "2016")

// add the version to the path
let versionPath s year v = Path.Combine(yearPath s year, $"version-%s{v}")

let launcherFilename () =
    if Environment.OSVersion.Platform = PlatformID.Win32NT then
        $"{name}Launcher_win-x64.exe"
    else
        $"{name}Launcher_linux-x64"

let launcherPath s year v =
    Path.Combine(versionPath s year v, launcherFilename ())

let playerPath s year v =
    Path.Combine(versionPath s year v, $"{name}PlayerBeta.exe")

let studioPath s year v =
    Path.Combine(versionPath s year v, $"{name}StudioBeta.exe")

let appData () =
    if Environment.OSVersion.Platform = PlatformID.Win32NT then
        Environment.GetFolderPath Environment.SpecialFolder.LocalApplicationData
    else
        // there is probably a better way but this works
        let home =
            Environment.GetEnvironmentVariable "HOME"
            |> fun h ->
                if String.IsNullOrWhiteSpace h then
                    Environment.GetFolderPath Environment.SpecialFolder.UserProfile
                else
                    h

        System.IO.Path.Combine(home, ".local/share")

let getPath year (v: string) =
    let path = [| appData (); name |]

    Ok(path |> Path.Combine, year, v)
