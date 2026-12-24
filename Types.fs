module Types

open FSharp.Core.Result
open System
open System.Net
open Window

type ErrorType =
    | VersionTooLong
    | VersionMissing
    | VersionInvalid
    | ManifestFailedToGet of HttpStatusCode
    | ManifestInvalid of string
    | ManifestSignatureInvalid
    | FailedToGet of string * HttpStatusCode
    | FailedToDownload of string * exn
    | FailedToInstall of string * exn
    | FailedToConnect of exn
    | ClientMismatch of string
    | LauncherMismatch of string
    | ClientNotFound
    | FailedToRemoveOldVersions of int
    | FailedToLaunch of exn
    | FailedToLaunchUmu of exn
    | FailedToRegister of exn
    | UnexpectedError of exn

type Version =
    | Client2013
    | Client2016

type ManifestEntry =
    { Version: string
      Size: int64
      Hash: string }

type LauncherEntry =
    { Size: int64
      Hash: string }

type SetupManifest =
    { Client: ManifestEntry
      Launcher: LauncherEntry }

// One version of one year's client, and the folder every client is installed under
type ClientInstall =
    { Base: string
      Year: Version
      Version: string }

let versionString =
    function
    | Client2013 -> "2013"
    | Client2016 -> "2016"

let launcherPlatform () =
    if Environment.OSVersion.Platform = PlatformID.Win32NT then
        "win-x64"
    else
        "linux-x64"

let (>>=) f x = bind x f

// `result { ... }`, where each let! carries on with the value of an Ok and stops at the first Error
type ResultBuilder() =
    member _.Bind(value, next) = bind next value
    member _.Return value = Ok value
    member _.ReturnFrom(value: Result<_, _>) = value

let result = ResultBuilder()

let log i =
    printfn $"[LOG] {i}"
    Ok i

let trigger (u: Event<Update list>) updates d =
    u.Trigger updates
    Ok d
