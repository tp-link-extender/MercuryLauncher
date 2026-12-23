module Install

open Config
open Download
open Paths
open System
open System.Formats.Tar
open System.IO
open System.IO.Compression
open System.Net.Http
open Types
open Window

let verifyDownload thing (mismatch: string -> ErrorType) (expectedSize: int64) (expectedHash: string) (path: string) =
    try
        let size = FileInfo(path).Length

        if size <> expectedSize then
            Error(mismatch $"The downloaded {thing} is {size} bytes, but the manifest specifies {expectedSize} bytes.")
        else
            let hash: byte array =
                use stream = File.OpenRead path
                Sha3.sha3_256_stream stream

            if Convert.ToHexString(hash).ToLowerInvariant() = expectedHash then
                Ok path
            else
                Error(mismatch $"The downloaded {thing} does not match the SHA3-256 hash in the manifest.")
    with e ->
        Error(FailedToDownload(thing, e))

let verifyClient (manifest: ManifestEntry) =
    verifyDownload "client" ClientMismatch manifest.Size manifest.Hash

let verifyLauncher (entry: LauncherEntry) =
    verifyDownload "launcher" LauncherMismatch entry.Size entry.Hash

let writeTarFile (entry: TarEntry) (target: string) =
    use output = File.Create target

    if not (isNull entry.DataStream) then
        entry.DataStream.CopyTo output

    // Keep the archive's permissions, such as the execute bit on the Linux CEF helper. Windows has no Unix modes, and SetUnixFileMode throws there.
    if not (OperatingSystem.IsWindows()) then
        File.SetUnixFileMode(target, entry.Mode)

let extractTar (source: Stream) (destination: string) =
    let root = Path.GetFullPath(destination).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
    let rootPrefix = root + string Path.DirectorySeparatorChar

    let resolveEntryPath (entry: TarEntry) =
        let target = Path.GetFullPath(Path.Combine(root, entry.Name))

        if target <> root && not (target.StartsWith(rootPrefix, StringComparison.Ordinal)) then
            raise (InvalidOperationException $"The tar entry '{entry.Name}' would be extracted outside the destination directory.")

        target

    use reader = new TarReader(source)

    let mutable entry = reader.GetNextEntry()

    while not (isNull entry) do
        let target = resolveEntryPath entry

        match entry.EntryType with
        | TarEntryType.RegularFile
        | TarEntryType.V7RegularFile
        | TarEntryType.ContiguousFile ->
            let parent = Path.GetDirectoryName target

            if not (String.IsNullOrEmpty parent) then
                Directory.CreateDirectory parent |> ignore

            writeTarFile entry target
        | TarEntryType.Directory -> Directory.CreateDirectory target |> ignore
        | entryType -> raise (InvalidOperationException $"The tar entry '{entry.Name}' has unsupported type {entryType}.")

        entry <- reader.GetNextEntry()

let untarClient executable basePath year v (archivePath: string) =
    let path = versionPath basePath year v
    let installParent = yearPath basePath year
    let stagingDir = Path.Combine(installParent, $".version-{v}-{Path.GetRandomFileName()}")
    let backupDir = Path.Combine(installParent, $".version-{v}-backup-{Path.GetRandomFileName()}")

    let tryDeleteDirectory directory =
        try
            if Directory.Exists directory then
                Directory.Delete(directory, true)
        with _ -> ()

    // each install is staged in full before it's moved into place, so its executable being there means the install is complete
    let installed () = File.Exists(executable basePath year v)

    try
        printfn $"Staging install for {path}"

        Directory.CreateDirectory stagingDir |> ignore

        // decompress straight from the archive file into the staging folder, which starts out empty, and only extract regular files and directories so no entry can redirect a later one through a symlink
        do
            use gz = new GZipStream(File.OpenRead archivePath, CompressionMode.Decompress)
            extractTar gz stagingDir

        // Another launcher may have finished installing this version during the download, and its client may be running from there, so leave that install alone.
        if installed () then
            tryDeleteDirectory stagingDir
        else
            // Keep the existing installation until the full replacement has been extracted.
            if Directory.Exists path then
                Directory.Move(path, backupDir)

            try
                Directory.Move(stagingDir, path)
            with _ ->
                if Directory.Exists backupDir && not (Directory.Exists path) then
                    Directory.Move(backupDir, path)

                // another launcher moving its own install into place first is as good as this one succeeding
                if not (installed ()) then
                    reraise()

                tryDeleteDirectory stagingDir

            // A leftover backup is preferable to reporting a failed install after the new version is live.
            tryDeleteDirectory backupDir

        printfn $"Client installed to {path}"

        Ok(basePath, year, v)

    with e ->
        tryDeleteDirectory stagingDir
        Error(FailedToInstall("client", e))

let ensurePath fn (p, year, v) = Ok(File.Exists(fn p year v), p, year, v)

// clear old versions of this client year only, leaving the other year's installation (e.g. 2013 alongside 2016) untouched. only completed "version-*" installs, and staging and backup folders older than a day left behind by an interrupted install, are removed, so another launcher's in-progress ".version-*" folders survive, and the folder this launcher is running from is kept since Windows cannot delete it.
let clearOldVersions (p: string) year v () =
    let path = yearPath p year
    let current = versionPath p year v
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

// Windows won't replace or delete a running program, but it will rename one, so a launcher in use is moved aside under this suffix and removed by a later run
let replacedLauncherSuffix = ".old"

let removeReplacedLaunchers (path: string) =
    try
        for old in Directory.GetFiles(Path.GetDirectoryName path, $".{Path.GetFileName path}.*{replacedLauncherSuffix}") do
            try File.Delete old with _ -> ()
    with _ -> ()

let replaceLauncher (tempPath: string) (path: string) =
    try
        File.Move(tempPath, path, true)
    with _ when File.Exists path ->
        let oldPath = Path.Combine(Path.GetDirectoryName path, $".{Path.GetFileName path}.{Path.GetRandomFileName()}{replacedLauncherSuffix}")
        File.Move(path, oldPath)

        try
            File.Move(tempPath, path)
        with _ ->
            // the URL handler points at this path, so never leave it empty
            if not (File.Exists path) then
                File.Move(oldPath, path)

            reraise()

let saveLauncher (p, year, v) (sourcePath: string) =
    let path = launcherPath p year v
    let tempPath = Path.Combine(Path.GetDirectoryName path, $".{Path.GetFileName path}.{Path.GetRandomFileName()}")

    try
        File.Copy(sourcePath, tempPath)

        // Studio runs don't register the URL handler, which is what otherwise makes the launcher executable
        if not (OperatingSystem.IsWindows()) then
            File.SetUnixFileMode(tempPath, enum<UnixFileMode> 0o755)

        replaceLauncher tempPath path
        Ok(p, year, v)
    with e ->
        try File.Delete tempPath with _ -> ()
        Error(FailedToInstall("launcher", e))

let downloadAndInstallClient (client: HttpClient) (u: Event<Update list>) executable (manifest: ManifestEntry) (d, p, year, v) =
    if d then
        Ok(p, year, v)
    else
        download client u (setupUrlFor year) "client" manifest.Version maxClientDownloadSize (fun archivePath ->
            verifyClient manifest archivePath
            >>= trigger u [ Indeterminate true; Text "Installing client..." ]
            >>= untarClient executable p year v)

// Installs the launcher the manifest describes, replacing an older one. The new one is used from the next run onwards.
let installLauncher (client: HttpClient) (u: Event<Update list>) (manifest: SetupManifest) (p, year, v) =
    let path = launcherPath p year v
    removeReplacedLaunchers path

    let exists = File.Exists path

    if exists && (verifyLauncher manifest.Launcher path).IsOk then
        Ok(p, year, v)
    else
        u.Trigger [ Text "Downloading launcher..." ]

        let installed =
            download client u setupUrl "launcher" (launcherFilename ()) maxLauncherDownloadSize (fun downloadPath ->
                verifyLauncher manifest.Launcher downloadPath
                >>= trigger u [ Text "Installing launcher..." ]
                >>= saveLauncher (p, year, v))

        match installed with
        | Error e when exists && File.Exists path ->
            // the launcher that's already there still works, so a failed update shouldn't stop anyone playing
            eprintfn $"Could not update the launcher: {e}"
            Ok(p, year, v)
        | result -> result

let installVersion client (u: Event<Update list>) year executable (manifest: SetupManifest) =
    getPath year manifest.Client.Version
    >>= log
    >>= trigger u [ Text "Getting client..." ]
    >>= ensurePath executable
    >>= log
    >>= trigger u [ Text "Downloading client..." ]
    >>= downloadAndInstallClient client u executable manifest.Client
    >>= installLauncher client u manifest
    >>= log

// the install folder the launcher puts each year's clients in
let installBase () = Path.Combine(appData (), name)

// the most recently written installed version folder for a year, or None when that year has no install
let installedVersionFolder year =
    let path = yearPath (installBase ()) year

    if Directory.Exists path then
        Directory.GetDirectories(path, "version-*")
        |> Array.sortByDescending Directory.GetLastWriteTimeUtc
        |> Array.tryHead
    else
        None
