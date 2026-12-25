module Studio

open Cleanup
open Config
open Errors
open Install
open Launch
open Manifest
open Paths
open System
open System.IO
open System.Net.Http
open Types
open Window
open Wine

// Mariner sets this when a Studio opened directly hands over to the launcher, and the launcher sets it on the Studio it starts so that one doesn't hand over again
let studioMarker = "MERCURY_STUDIO_LAUNCHED"

let startStudio args exe =
    startProgram [ studioMarker, "1" ] exe args

let initStudio year args (c: Event<Control>) (u: Event<Update list>) =
    u.Trigger [ Text "Checking for Studio updates..."; Indeterminate true ]
    use check = new HttpClient(Timeout = TimeSpan.FromSeconds 10.)

    let result =
        match requestManifest check year with
        | Ok manifest ->
            use client = new HttpClient()

            installVersion client u year studioPath manifest
            >>= fun install -> ensureRuntime u |> Result.map (fun () -> install)
            >>= fun install ->
                startStudio args (studioPath install)
                >>= fun studio ->
                    clearOldVersions install
                    Ok studio
        | Error(FailedToConnect _ | ManifestFailedToGet _ as failure) ->
            // Only fall back for availability failures, never failed verification.
            match installedVersionFolder year with
            | Some folder ->
                let exe = Path.Combine(folder, $"{name}StudioBeta.exe")

                if File.Exists exe then
                    ensureRuntime u >>= fun () -> startStudio args exe
                else
                    Error failure
            | None -> Error failure
        | Error failure -> Error failure

    match result with
    | Ok studio when String.IsNullOrEmpty(Environment.GetEnvironmentVariable studioMarker) ->
        // started from the command line, so stay in the foreground until it closes, otherwise the shell takes the terminal back while Wine is still printing to it
        c.Trigger Hide
        studio.WaitForExit()
        Environment.Exit studio.ExitCode
    | Ok _ -> c.Trigger Shutdown
    | Error failure -> handleError c failure
