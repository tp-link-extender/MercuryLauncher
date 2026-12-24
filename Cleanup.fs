module Cleanup

open Paths
open System
open System.IO
open Types

// clear old versions of this client year only, leaving the other year's installation (e.g. 2013 alongside 2016) untouched. only completed "version-*" installs, and staging and backup folders older than a day left behind by an interrupted install, are removed, so another launcher's in-progress ".version-*" folders survive, and the folder this launcher is running from is kept since Windows cannot delete it.
let clearOldVersions install =
    let current = versionPath install
    let path = Path.GetDirectoryName current
    let running = Path.GetDirectoryName(Environment.ProcessPath: string)
    let leftoverCutoff = DateTime.UtcNow.AddDays -1.0

    if Directory.Exists path then
        let obsoleteVersions =
            Directory.GetDirectories(path, "version-*")
            |> Array.filter (fun d -> d <> current && d <> running)

        let leftovers =
            Directory.GetDirectories(path, ".version-*")
            |> Array.filter (fun d -> d <> current && d <> running && Directory.GetLastWriteTimeUtc d < leftoverCutoff)

        let failedVersions =
            Array.append obsoleteVersions leftovers
            |> Array.map (fun d ->
                try
                    Directory.Delete(d, true)
                    Ok()
                with e ->
                    Error e)
            |> Array.filter _.IsError
            |> _.Length

        if failedVersions = 0 then
            Ok()
        else
            Error(FailedToRemoveOldVersions failedVersions)
    else
        Error ClientNotFound
