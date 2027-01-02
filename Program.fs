module Program

open App
open Arguments
open Client
open Player
open Studio
open System
open Types

let launcherMain args =
    printfn "Starting application"

    // Without a URL argument this is a plain install run and there is no ticket.
    let ticket, version =
        if args = [||] then
            "", Client2013
        else
            match parseLauncherArgument args[0] with
            | Ok parsed -> parsed
            | Error message ->
                printfn $"{message}"
                exit 1

    let mutable running = System.Threading.Tasks.Task.CompletedTask
    let status = startApp (installAndPlay (fun t -> running <- t) ticket version)
    // The window can close as soon as the Player starts. Keep its relay alive until the Player exits.
    running.GetAwaiter().GetResult()
    status

// `mercurylauncher studio [2013|2016] [args]` updates and starts Studio, and `mercurylauncher client [2013|2016] [args]` starts an installed client
[<EntryPoint; STAThread>]
let main args =
    match args |> Array.tryHead with
    | Some "studio" ->
        let year, rest = commandYear (Array.tail args)
        startApp (initStudio year rest)
    | Some "client" ->
        let year, rest = commandYear (Array.tail args)
        exit (runInstalled "PlayerBeta.exe" year rest)
    | _ -> launcherMain args
