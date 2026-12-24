module Cleanup

open Paths
open Register
open System
open System.IO

// Whether a client, Studio, or another launcher is running from a folder
let inUse (folder: string) =
    if OperatingSystem.IsWindows() then
        // Windows won't open a running program for writing
        Directory.GetFiles(folder, "*.exe")
        |> Array.exists (fun exe ->
            try
                File.Open(exe, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose()
                false
            with _ ->
                true)
    else
        // Linux would let the files be deleted from under a client, but Wine runs each one in its own folder. Compare the end of the path, since the start may go through a symlink.
        let ending =
            Path.Combine("Versions", DirectoryInfo(folder).Parent.Name, Path.GetFileName folder)

        Directory.GetDirectories "/proc"
        |> Array.exists (fun proc ->
            try
                match DirectoryInfo(Path.Combine(proc, "cwd")).LinkTarget with
                | null -> false
                | cwd -> cwd.EndsWith(ending, StringComparison.Ordinal)
            with _ ->
                false)

// Old versions only take up space, so failing to remove one is no reason to stop, and the next run tries again
let tryRemove (folder: string) (remove: unit -> unit) =
    try
        remove ()
    with e ->
        eprintfn $"Could not remove {folder}: {e.Message}"

let removeVersion (folder: string) =
    tryRemove folder (fun () ->
        // A version can come back, and one missing some of its files would be taken for a complete install, so move it out of the way before deleting anything.
        let removed =
            Path.Combine(Path.GetDirectoryName folder, $".{Path.GetFileName folder}-old-{Path.GetRandomFileName()}")

        Directory.Move(folder, removed)
        Directory.Delete(removed, true))

// clear old versions of this client year only, leaving the other year's installation (e.g. 2013 alongside 2016) untouched. only completed "version-*" installs, and staging and backup folders older than a day left behind by an interrupted install or removal, are removed, so another launcher's in-progress ".version-*" folders survive. versions which are still in use are kept: the one this launcher is running from, the one whose launcher opens links (Studio updates don't change it), and any with a program running from it.
let clearOldVersions install =
    let current = versionPath install
    let path = Path.GetDirectoryName current
    let running = Path.GetDirectoryName(Environment.ProcessPath: string)
    let leftoverCutoff = DateTime.UtcNow.AddDays -1.0

    let obsoleteVersions =
        Directory.GetDirectories(path, "version-*")
        |> Array.filter (fun d -> d <> current && d <> running && not (opensLinks d) && not (inUse d))

    let leftovers =
        Directory.GetDirectories(path, ".version-*")
        |> Array.filter (fun d -> Directory.GetLastWriteTimeUtc d < leftoverCutoff)

    for folder in obsoleteVersions do
        removeVersion folder

    for folder in leftovers do
        tryRemove folder (fun () -> Directory.Delete(folder, true))
