module Launch

open Paths
open System
open System.Diagnostics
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

let launch ticket install =
    startProgram [] (playerPath install) [|
        "--play"
        "-a"
        authUrl
        "-t"
        authTicket
        "-j"
        joinUrl ticket install.Year
    |]

let checkThatItLaunchedCorrectly (p: Process) =
    if p.HasExited then Error ClientNotFound else Ok()
