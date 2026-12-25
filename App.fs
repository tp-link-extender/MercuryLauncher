module App

open Avalonia
open Errors
open System
open Types
open Window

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
