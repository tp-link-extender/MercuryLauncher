module Program

open Avalonia
open Cleanup
open Config
open Errors
open Install
open Launch
open Manifest
open Paths
open Register
open System
open System.Diagnostics
open System.IO
open System.Net.Http
open Types
open Window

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

let registerHandler ticket install =
    let registered =
        if Environment.OSVersion.Platform = PlatformID.Win32NT then
            registerURIWindows install
        else
            registerURILinux install

    match registered with
    | Error e when ticket <> "" ->
        // a ticket comes from a link, so a handler is already registered and works, even if it's for an older version
        eprintfn $"Could not register the link handler: {errorMessage e}"
        Ok install
    | result -> result

let init ticket year (c: Event<Control>) (u: Event<Update list>) =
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

let startApp xfn =
    // nothing awaits this once the window starts it, so an exception that got out would end the process without showing the user anything
    let run (c: Event<Control>) (u: Event<Update list>) =
        try
            xfn c u
        with e ->
            eprintfn $"{e}"
            handleError c (UnexpectedError e)

    AppBuilder
        .Configure(fun () -> App run)
        .UsePlatformDetect()
        .UseSkia()
        .UseHarfBuzz()
        .WithInterFont()
        .StartWithClassicDesktopLifetime
        [||]

// Mercury Core issues each play session a 20-character SurrealDB record id made of lowercase alphanumeric characters.
let isValidTicket (ticket: string) =
    ticket.Length = 20
    && (ticket |> Seq.forall (fun c -> (c >= '0' && c <= '9') || (c >= 'a' && c <= 'z')))

// Parse the "2013" / "2016" client version prefix from a launcher URI,
// e.g. "mercury-launcher:2016<rest>" -> ticket "<rest>".
let parseLauncherArgument (mainArg: string) =
    let prefix = $"{launcherScheme}:"

    if not (mainArg.StartsWith prefix) then
        Error $"The first argument must be a {launcherScheme} URL."
    elif mainArg.Length < prefix.Length + 4 then
        Error "The ticket must start with 2013 or 2016."
    else
        let value = mainArg.Substring prefix.Length
        let ticket = value.Substring 4

        let year =
            match value.Substring(0, 4) with
            | "2013" -> Some Version.Client2013
            | "2016" -> Some Version.Client2016
            | _ -> None

        match year with
        | None -> Error "The ticket must start with 2013 or 2016."
        | Some year when not (isValidTicket ticket) -> Error "The ticket must be 20 lowercase letters or digits."
        | Some year -> Ok(ticket, year)

let launcherMain args =
    printfn "Starting application"

    // Without a URL argument this is a plain install run and there is no ticket.
    let ticket, version =
        if args = [||] then
            "", Version.Client2013
        else
            match parseLauncherArgument args[0] with
            | Ok parsed -> parsed
            | Error message ->
                printfn $"{message}" |> ignore
                Environment.Exit 1
                "", Version.Client2013

    // start app as a thread
    startApp (init ticket version)

// Mariner sets this when a Studio opened directly hands over to the launcher, and the launcher sets it on the Studio it starts so that one doesn't hand over again
let studioMarker = "MERCURY_STUDIO_LAUNCHED"

let startStudio (args: string array) exe =
    if Environment.OSVersion.Platform = PlatformID.Win32NT then
        try
            let info = ProcessStartInfo(FileName = exe, UseShellExecute = false)
            info.Environment[studioMarker] <- "1"
            args |> Array.iter info.ArgumentList.Add
            Ok(Process.Start info)
        with e ->
            Error(FailedToLaunch e)
    else
        try
            Ok(startProcessUmu exe args)
        with e ->
            Error(FailedToLaunchUmu e)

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

// starts the installed client directly, without the launcher window or an update check, waits for it to close, and returns its exit code
let runInstalled (exeName: string) year (args: string array) =
    match installedVersionFolder year with
    | None ->
        eprintfn $"{name} {versionString year} is not installed. Run the launcher once to install it."
        1
    | Some folder ->
        let exe = Path.Combine(folder, $"{name}{exeName}")

        if not (File.Exists exe) then
            eprintfn $"{exe} is missing. Run the launcher once to reinstall {name} {versionString year}."
            1
        else
            try
                // there's no window here, so progress goes nowhere
                match ensureRuntime (Event<Update list>()) with
                | Error error ->
                    eprintfn $"{errorMessage error}"
                    1
                | Ok() ->
                    use proc =
                        if Environment.OSVersion.Platform = PlatformID.Win32NT then
                            startProcess exe args
                        else
                            startProcessUmu exe args

                    // stay in the foreground until it closes, otherwise the shell takes the terminal back while Wine is still printing to it
                    proc.WaitForExit()
                    proc.ExitCode
            with e ->
                eprintfn $"Failed to start {exe}: {e.Message}"
                1

// an optional 2013 or 2016 year comes first, defaulting to 2013; everything after it is passed to the program
let commandYear (args: string array) =
    match args |> Array.tryHead with
    | Some "2013" -> Client2013, Array.tail args
    | Some "2016" -> Client2016, Array.tail args
    | _ -> Client2013, args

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
