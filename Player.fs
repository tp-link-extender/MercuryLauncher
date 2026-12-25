module Player

open Cleanup
open Config
open Errors
open Install
open Launch
open Manifest
open Paths
open Register
open System.Net.Http
open Types
open Window
open Wine

let launchAndComplete (c: Event<Control>) (u: Event<Update list>) ticket install =
    if ticket = "" then
        u.Trigger [ Text $"Clearing old versions..." ]
        clearOldVersions install
        u.Trigger [ Progress 100; Indeterminate false; Text "Done!" ]
        c.Trigger(SuccessMessage $"{name} has been successfully installed and is ready to use!")
        // TODO: redirect to site
        Ok()
    else
        u.Trigger [ Text $"Starting {name}..." ]

        launch ticket install
        >>= trigger u [ Text $"Finishing up..." ]
        >>= checkThatItLaunchedCorrectly
        >>= trigger u [ Text $"Clearing old versions..." ]
        >>= fun () -> Ok(clearOldVersions install)

let installAndPlay ticket year (c: Event<Control>) (u: Event<Update list>) =
    u.Trigger [ Text $"Connecting to {name}..."; Indeterminate false ]

    use client = new HttpClient()

    let result =
        requestManifest client year
        >>= log
        >>= installVersion client u year playerPath
        >>= fun install -> ensureRuntime u |> Result.map (fun () -> install)
        >>= trigger u [ Text "Registering protocol..." ]
        >>= registerHandler ticket
        >>= launchAndComplete c u ticket

    match result with
    | Ok _ ->
        u.Trigger [ Text "Done!"; Indeterminate false; Progress 100 ]
        c.Trigger Shutdown
    | Error e -> handleError c e // this will trigger the shutdown itself

    printfn "done"
