module Launch

open Paths
open System
open System.Diagnostics
open System.Net.Http
open System.Threading
open Types
open Wine

// starts an executable, through Wine on Linux. The environment variables are only set on Windows.
let startProgram (windowsEnvironment: (string * string) list) (exePath: string) (args: string array) =
    if OperatingSystem.IsWindows() then
        try
            let psi = processInfo exePath args

            for key, value in windowsEnvironment do
                psi.Environment[key] <- value

            Ok(Process.Start psi)
        with e ->
            Error(FailedToLaunch e)
    else
        try
            Ok(startWithWine exePath args)
        with e ->
            Error(FailedToLaunchWine e)

// Preserve the signed bytes through the pipe. The Client verifies the signature before parsing the JSON.
let startWithConfig (exePath: string) (args: string array) (config: byte array) =
    if config.Length = 0 || config.Length > 65536 then
        invalidArg "config" "Invalid game configuration length"
    let info = processInfo exePath args
    info.RedirectStandardInput <- true
    let player = Process.Start info
    try
        use timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20.0))
        use stream = player.StandardInput.BaseStream
        stream.WriteAsync(config, 0, config.Length, timeout.Token).GetAwaiter().GetResult()
        player
    with _ ->
        player.Dispose()
        reraise ()

let launch session install =
    let endpoint = joinUrl session install.Year
    let arguments source = [| "--play"; "-a"; authUrl; "-t"; authTicket; "-j"; source |]

    if OperatingSystem.IsWindows() && install.Year = Client2016 then
        try
            use handler = new HttpClientHandler(AllowAutoRedirect = false, UseCookies = false)

            use http =
                new HttpClient(handler, Timeout = TimeSpan.FromSeconds(15.0), MaxResponseContentBufferSize = 65536L)

            let bytes = http.GetByteArrayAsync(endpoint).GetAwaiter().GetResult()
            Ok(startWithConfig (playerPath install) (arguments "mercury-signed-config") bytes)
        with e ->
            Error(FailedToLaunch e)
    else
        startProgram [] (playerPath install) (arguments endpoint)
