module Player

open Cleanup
open Config
open Errors
open Install
open Launch
open Manifest
open Paths
open Register
open System
open System.Net.Http
open Types
open Window
open Wine

let launchAndComplete connected (c: Event<Control>) (u: Event<Update list>) ticket install =
    if ticket = "" then
        u.Trigger [ Text $"Clearing old versions..." ]
        clearOldVersions install
        u.Trigger [ Progress 100; Indeterminate false; Text "Done!" ]
        c.Trigger(SuccessMessage $"{name} has been successfully installed and is ready to use!")
        // TODO: redirect to site
        Ok()
    else
        u.Trigger [ Text $"Starting {name}..." ]

        let relay = new Relay.GameRelay()
        try
            let session = relay.Connect(install.Year, ticket).GetAwaiter().GetResult()
            match launch session install with
            | Ok player when not player.HasExited ->
                connected (task {
                    use active = relay
                    do! active.Run(player)
                })
                u.Trigger [ Text "Clearing old versions..." ]
                Ok(clearOldVersions install)
            | Ok player ->
                player.Dispose()
                (relay :> IDisposable).Dispose()
                Error ClientNotFound
            | Error error ->
                (relay :> IDisposable).Dispose()
                Error error
        with e ->
            (relay :> IDisposable).Dispose()
            Error(FailedToLaunch e)

let installAndPlay connected ticket year (c: Event<Control>) (u: Event<Update list>) =
    u.Trigger [ Text $"Connecting to {name}..."; Indeterminate false ]

    use client = new HttpClient()

    let result =
        requestManifest client year
        >>= log
        >>= installVersion client u year playerPath
        >>= fun install -> ensureRuntime u |> Result.map (fun () -> install)
        >>= trigger u [ Text "Registering protocol..." ]
        >>= registerHandler ticket
        >>= launchAndComplete connected c u ticket

    match result with
    | Ok _ ->
        u.Trigger [ Text "Done!"; Indeterminate false; Progress 100 ]
        c.Trigger Shutdown
    | Error e -> handleError c e // this will trigger the shutdown itself

    printfn "done"
