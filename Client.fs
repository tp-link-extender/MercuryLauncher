module Client

open Config
open Errors
open Install
open Launch
open System.IO
open Types
open Window
open Wine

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
                    match startProgram [] exe args with
                    | Error error ->
                        eprintfn $"{errorMessage error}"
                        1
                    | Ok proc ->
                        use proc = proc
                        // stay in the foreground until it closes, otherwise the shell takes the terminal back while Wine is still printing to it
                        proc.WaitForExit()
                        proc.ExitCode
            with e ->
                eprintfn $"Failed to start {exe}: {e.Message}"
                1
