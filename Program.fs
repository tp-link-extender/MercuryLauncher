module Program

open Avalonia
open Config
open FSharp.Core.Result
open System.IO
open System.Diagnostics
open System.IO.Compression
open System.Formats.Tar
open System.Net
open System.Net.Http
open System
open System.Security.Cryptography
open System.Text.Json
open System.Threading
open Window
open Microsoft.Win32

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

let log i =
    printfn $"[LOG] {i}"
    Ok i

let url = $"https://{domain}"
let setupUrl = $"https://setup.{domain}"
let authUrl = $"{url}/negotiate" // /Login/Negotiate.ashx

let joinUrl (ticket: string) year =
    let ticket = Uri.EscapeDataString ticket

    match year with
    // the 2013 client fetches its join script through WinInet, which under Wine fails to read the HTTPS response (the client just shows "Unable to join game"), so use plain HTTP there. the 2016 client uses a newer HTTP stack and handles HTTPS fine. use the www host so the request is not redirected to HTTPS first. the join script is signed and the ticket is single-use, so this does not let the client run untrusted code.
    | Client2013 when Environment.OSVersion.Platform <> PlatformID.Win32NT ->
        $"http://www.{domain}/game/join?ticket=%s{ticket}"
    | Client2013 -> $"https://{domain}/game/join?ticket=%s{ticket}"
    | Client2016 -> $"https://{domain}/game/join/2016?ticket=%s{ticket}"

let setupUrlFor year =
    $"{setupUrl}/{versionString year}/{launcherPlatform ()}"

let launcherScheme = $"{name.ToLowerInvariant()}-launcher"
let authTicket = "test" // LRORL

let validateVersion (v: string) =
    if v.Length = 0 then
        Error VersionMissing
    elif v.Length > 13 then
        Error VersionTooLong
    elif v.Length < 13 then
        Error VersionInvalid
    elif not (v |> Seq.forall (fun c -> (c >= '0' && c <= '9') || (c >= 'a' && c <= 'v'))) then
        // the deployer names each version with 13 characters of base32 using the alphabet 0-9 and a-v, so only allow exactly that
        Error VersionInvalid
    else
        Ok v

// add the versions directory to the path
let versionsPath s = Path.Combine(s, "Versions")

// add the year (2013 / 2016) directory to the path
let yearPath s =
    function
    | Client2013 -> Path.Combine(versionsPath s, "2013")
    | Client2016 -> Path.Combine(versionsPath s, "2016")

// add the version to the path
let versionPath s year v = Path.Combine(yearPath s year, $"version-%s{v}")

let launcherFilename () =
    if Environment.OSVersion.Platform = PlatformID.Win32NT then
        $"{name}Launcher_win-x64.exe"
    else
        $"{name}Launcher_linux-x64"

let launcherPath s year v =
    Path.Combine(versionPath s year v, launcherFilename ())

let playerPath s year v =
    Path.Combine(versionPath s year v, $"{name}PlayerBeta.exe")

let studioPath s year v =
    Path.Combine(versionPath s year v, $"{name}StudioBeta.exe")

let appData () =
    if Environment.OSVersion.Platform = PlatformID.Win32NT then
        Environment.GetFolderPath Environment.SpecialFolder.LocalApplicationData
    else
        // there is probably a better way but this works
        let home =
            Environment.GetEnvironmentVariable "HOME"
            |> fun h ->
                if String.IsNullOrWhiteSpace h then
                    Environment.GetFolderPath Environment.SpecialFolder.UserProfile
                else
                    h

        System.IO.Path.Combine(home, ".local/share")

let getPath year (v: string) =
    let path = [| appData (); name |]

    Ok(path |> Path.Combine, year, v)

let downloadBuffer = 8192
// the deployer's client archive is compressed, and the launcher is a single-file bundle; bound both so a response without Content-Length cannot fill the disk
let maxClientDownloadSize = 2L * 1024L * 1024L * 1024L
let maxLauncherDownloadSize = 512L * 1024L * 1024L

// HttpClient's own timeout stops at the response headers, so a server that goes quiet partway through the body would otherwise be waited on forever
let stallTimeout = TimeSpan.FromSeconds 60.

let copyWithLimit (source: Stream) (destination: Stream) maxSize thing (onProgress: int64 -> unit) =
    let buffer = Array.zeroCreate<byte> downloadBuffer

    let readBlock () =
        use timeout = new CancellationTokenSource(stallTimeout)

        try
            source.ReadAsync(buffer, 0, buffer.Length, timeout.Token).GetAwaiter().GetResult()
        with :? OperationCanceledException ->
            raise (TimeoutException $"The {thing} download stopped responding.")

    let mutable total = 0L
    let mutable bytesRead = readBlock ()

    while bytesRead > 0 do
        total <- total + int64 bytesRead

        if total > maxSize then
            raise (InvalidOperationException $"The {thing} download exceeded the maximum allowed size of {maxSize} bytes.")

        destination.Write(buffer, 0, bytesRead)
        onProgress total
        bytesRead <- readBlock ()

let download (client: HttpClient) (u: Event<Update list>) (baseUrl: string) thing path maxSize (consume: string -> Result<'a, ErrorType>) : Result<'a, ErrorType> =
    let tempPath = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName())

    let downloaded =
        try
            use response =
                client.GetAsync($"{baseUrl}/{path}", HttpCompletionOption.ResponseHeadersRead).Result

            u.Trigger [ Indeterminate false ]

            match response.StatusCode with
            | HttpStatusCode.OK ->
                let contentLength = response.Content.Headers.ContentLength

                if contentLength.HasValue && contentLength.Value > maxSize then
                    Error(FailedToDownload(thing, InvalidOperationException $"The {thing} download is larger than the maximum allowed size of {maxSize} bytes."))
                else
                    let upd =
                        match Option.ofNullable contentLength with
                        | Some length when length > 0L ->
                            // the window renders on every update, so limit how often they're sent rather than sending one for each block read
                            let sinceUpdate = Stopwatch.StartNew()

                            fun (r: int64) ->
                                if r = length || sinceUpdate.ElapsedMilliseconds >= 50L then
                                    sinceUpdate.Restart()

                                    u.Trigger [
                                        Progress(float (r * 100L) / float length)
                                        Text $"Downloading {thing}... ({r / 1000L}k / {length / 1000L}k)"
                                    ]
                        | _ -> fun (_: int64) -> ()

                    use stream = response.Content.ReadAsStreamAsync().Result
                    use output = File.Create tempPath

                    copyWithLimit stream output maxSize thing upd
                    Ok()
            | code -> Error(FailedToGet(thing, code))
        with
        | :? AggregateException as e -> Error(FailedToDownload(thing, e.InnerException))
        | e -> Error(FailedToDownload(thing, e))

    match downloaded with
    | Error e ->
        try File.Delete tempPath with _ -> ()
        Error e
    | Ok () ->
        try consume tempPath
        finally
            try File.Delete tempPath with _ -> ()

let setupSigningPublicKey =
    """-----BEGIN PUBLIC KEY-----
MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEgwzvXJNaycl/FzlIeWIfRDE0b+Ud
6dDHV6QkDOuiKjajQC/zReqATMILOK1991Tqv70VLkcYJJrn1tHlrhiqxg==
-----END PUBLIC KEY-----"""

let maxManifestSize = 64 * 1024

let tryGetProperty (name: string) (element: JsonElement) : Result<JsonElement, ErrorType> =
    let mutable value = Unchecked.defaultof<JsonElement>

    if element.ValueKind = JsonValueKind.Object && element.TryGetProperty(name, &value) then
        Ok value
    else
        Error(ManifestInvalid $"The manifest is missing the '{name}' field.")

let getString (name: string) (element: JsonElement) : Result<string, ErrorType> =
    if element.ValueKind = JsonValueKind.String then
        match element.GetString() with
        | null -> Error(ManifestInvalid $"The manifest field '{name}' must be a string.")
        | value -> Ok value
    else
        Error(ManifestInvalid $"The manifest field '{name}' must be a string.")

let getPositiveSize (name: string) (element: JsonElement) : Result<int64, ErrorType> =
    let mutable size = 0L

    if element.ValueKind = JsonValueKind.Number && element.TryGetInt64(&size) && size > 0L then
        Ok size
    else
        Error(ManifestInvalid $"The manifest field '{name}' must be a positive integer.")

let isValidSha3Hash (hash: string) =
    hash.Length = 64
    && (hash |> Seq.forall (fun c -> (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))

let decodeManifestOuter (bytes: byte array) : Result<byte array * byte array, ErrorType> =
    try
        use document = JsonDocument.Parse bytes
        let root = document.RootElement

        tryGetProperty "payload" root
        >>= getString "payload"
        >>= fun payload ->
            tryGetProperty "signature" root
            >>= getString "signature"
            >>= fun signature ->
                try
                    Ok(Convert.FromBase64String payload, Convert.FromBase64String signature)
                with :? FormatException ->
                    Error(ManifestInvalid "The manifest payload and signature must be valid base64.")
    with :? JsonException as e ->
        Error(ManifestInvalid $"The manifest is not valid JSON: {e.Message}")

let verifyManifestSignature (payload: byte array) (signature: byte array) =
    try
        use ecdsa = ECDsa.Create()
        ecdsa.ImportFromPem setupSigningPublicKey
        ecdsa.VerifyData(payload, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)
    with _ -> false

let parseManifestPayload (payload: byte array) year : Result<SetupManifest, ErrorType> =
    try
        use document = JsonDocument.Parse payload
        let root = document.RootElement

        let client =
            tryGetProperty "algorithm" root
            >>= getString "algorithm"
            >>= fun algorithm ->
                if algorithm <> "sha3-256" then
                    Error(ManifestInvalid $"The manifest uses unsupported hash algorithm '{algorithm}'.")
                else
                    tryGetProperty "years" root
                    >>= fun years ->
                        tryGetProperty (versionString year) years
                        >>= fun platforms ->
                            tryGetProperty (launcherPlatform ()) platforms
                            >>= fun entry ->
                                tryGetProperty "version" entry
                                >>= getString "version"
                                >>= fun version ->
                                    validateVersion version
                                    >>= fun version ->
                                        tryGetProperty "size" entry
                                        >>= getPositiveSize "size"
                                        >>= fun size ->
                                            tryGetProperty "hash" entry
                                            >>= getString "hash"
                                            >>= fun hash ->
                                                if isValidSha3Hash hash then
                                                    Ok { Version = version; Size = size; Hash = hash }
                                                else
                                                    Error(ManifestInvalid "The manifest hash must be 64 lowercase hexadecimal characters.")

        client
        >>= fun client ->
            tryGetProperty "launchers" root
            >>= fun launchers ->
                tryGetProperty (launcherPlatform ()) launchers
                >>= fun entry ->
                    tryGetProperty "size" entry
                    >>= getPositiveSize "size"
                    >>= fun size ->
                        tryGetProperty "hash" entry
                        >>= getString "hash"
                        >>= fun hash ->
                            if isValidSha3Hash hash then
                                Ok { Client = client; Launcher = { Size = size; Hash = hash } }
                            else
                                Error(ManifestInvalid "The launcher hash must be 64 lowercase hexadecimal characters.")
    with :? JsonException as e ->
        Error(ManifestInvalid $"The manifest payload is not valid JSON: {e.Message}")

let requestManifest (client: HttpClient) year : Result<SetupManifest, ErrorType> =
    let downloaded =
        try
            use response = client.GetAsync($"{setupUrl}/manifest.json", HttpCompletionOption.ResponseHeadersRead).Result

            match response.StatusCode with
            | HttpStatusCode.OK ->
                let contentLength = response.Content.Headers.ContentLength

                if contentLength.HasValue && contentLength.Value > int64 maxManifestSize then
                    Error(ManifestInvalid $"The manifest is larger than the maximum allowed size of {maxManifestSize} bytes.")
                else
                    use stream = response.Content.ReadAsStreamAsync().Result
                    use output = new MemoryStream()
                    copyWithLimit stream output (int64 maxManifestSize) "setup manifest" ignore
                    Ok(output.ToArray())
            | code -> Error(ManifestFailedToGet code)
        with
        | :? AggregateException as e -> Error(FailedToConnect e.InnerException)
        | :? InvalidOperationException as e -> Error(ManifestInvalid e.Message)
        | e -> Error(FailedToConnect e)

    match downloaded with
    | Error e -> Error e
    | Ok bytes ->
        decodeManifestOuter bytes
        >>= fun (payload, signature) ->
            if verifyManifestSignature payload signature then
                parseManifestPayload payload year
            else
                Error ManifestSignatureInvalid

let verifyClient (manifest: ManifestEntry) (path: string) =
    try
        let size = FileInfo(path).Length

        if size <> manifest.Size then
            Error(ClientMismatch $"The downloaded client archive is {size} bytes, but the manifest specifies {manifest.Size} bytes.")
        else
            let hash: byte array =
                use stream = File.OpenRead path
                Sha3.sha3_256_stream stream

            let hashString = Convert.ToHexString(hash).ToLowerInvariant()

            if hashString = manifest.Hash then
                Ok path
            else
                Error(ClientMismatch "The downloaded client archive does not match the SHA3-256 hash in the manifest.")
    with e ->
        Error(FailedToDownload("client", e))

let verifyLauncher (entry: LauncherEntry) (path: string) =
    try
        let size = FileInfo(path).Length

        if size <> entry.Size then
            Error(LauncherMismatch $"The downloaded launcher is {size} bytes, but the manifest specifies {entry.Size} bytes.")
        else
            let hash: byte array =
                use stream = File.OpenRead path
                Sha3.sha3_256_stream stream

            let hashString = Convert.ToHexString(hash).ToLowerInvariant()

            if hashString = entry.Hash then
                Ok path
            else
                Error(LauncherMismatch "The downloaded launcher does not match the SHA3-256 hash in the manifest.")
    with e ->
        Error(FailedToDownload("launcher", e))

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

let startProcess (exePath: string) (args: string array) = Process.Start(exePath, args)

let applyNvidiaEnvironment (psi: ProcessStartInfo) =
    if File.Exists "/proc/driver/nvidia/version" then
        psi.Environment["__NV_PRIME_RENDER_OFFLOAD"] <- "1"
        psi.Environment["__GLX_VENDOR_LIBRARY_NAME"] <- "nvidia"

// MERCURY_LAUNCH_MODE selects how Linux starts a Windows executable: "proton" (the default) runs Proton's wine directly, and "umu" runs it through umu-run
let launchMode () =
    match Environment.GetEnvironmentVariable "MERCURY_LAUNCH_MODE" with
    | null
    | ""
    | "proton" -> "proton"
    | "umu" -> "umu"
    | other -> failwith $"MERCURY_LAUNCH_MODE must be umu or proton, not {other}"

// the newest Proton install in Steam's compatibilitytools.d folders (the same places umu and Steam use), found by its wine binary
let findProton () =
    let home = Environment.GetFolderPath Environment.SpecialFolder.UserProfile

    [ Path.Combine(appData (), "Steam", "compatibilitytools.d")
      Path.Combine(home, ".steam", "root", "compatibilitytools.d")
      Path.Combine(home, ".steam", "steam", "compatibilitytools.d") ]
    |> List.filter Directory.Exists
    |> List.collect (fun dir -> Directory.GetDirectories dir |> List.ofArray)
    |> List.filter (fun folder -> File.Exists(Path.Combine(folder, "files", "bin", "wine")))
    |> List.sortByDescending Directory.GetLastWriteTimeUtc
    |> List.tryHead

// MERCURY_PROTON picks the Proton install folder; when it is not set, the newest Proton install found is used
let protonFolder () =
    match Environment.GetEnvironmentVariable "MERCURY_PROTON" with
    | null
    | "" ->
        match findProton () with
        | Some folder -> folder
        | None -> failwith "no Proton install found in Steam's compatibilitytools.d folders; set MERCURY_PROTON to a Proton install folder"
    | path -> path

// runs Proton's wine directly, with the same prefix and environment variables umu-run sets, and without the seccomp filter that umu-run's WINELOADERNOEXEC brings
let startProcessProton (exePath: string) (args: string array) =
    let proton = protonFolder ()

    let wine = Path.Combine(proton, "files", "bin", "wine")

    if not (File.Exists wine) then
        failwith $"{wine} does not exist"

    let prefix =
        match Environment.GetEnvironmentVariable "MERCURY_WINEPREFIX" with
        | null
        | "" -> Path.Combine(appData (), name, "prefix")
        | path -> path

    let configure (psi: ProcessStartInfo) =
        psi.Environment["WINEPREFIX"] <- prefix
        psi.Environment["WINEFSYNC"] <- "1"
        psi.Environment["WINE_LARGE_ADDRESS_AWARE"] <- "1"
        // Wine prints a fixme: line for every unimplemented call it runs into, which fills the terminal with stub notices. Turn those channels off, keeping err: lines, unless the user asked for a specific WINEDEBUG.
        let winedebug =
            match psi.Environment.TryGetValue "WINEDEBUG" with
            | true, value -> value
            | _ -> null
        if String.IsNullOrEmpty winedebug then
            psi.Environment["WINEDEBUG"] <- "fixme-all"
        // Wine normally runs 32-bit programs with 32-bit Linux libraries. Where the system can't load those (such as NixOS), wow64 mode runs them with only the 64-bit ones.
        if not (File.Exists "/lib/ld-linux.so.2" || psi.Environment.ContainsKey "WINEARCH") then
            psi.Environment["WINEARCH"] <- "wow64"
        applyNvidiaEnvironment psi

    // a prefix needs filling and booting when it has never been run, or when its first boot was cut short; Studio is 32-bit, so syswow64 must be complete too
    let complete =
        File.Exists(Path.Combine(prefix, "drive_c", "windows", "system32", "kernel32.dll"))
        && File.Exists(Path.Combine(prefix, "drive_c", "windows", "syswow64", "user32.dll"))

    if not complete then
        // as Proton does on first run, copy Proton's default prefix in first. Most of drive_c is links into Proton's own lib folder, which would dangle in the new prefix, so drive_c is copied with the links followed. The top level keeps its links, since the drive letters (dosdevices) point at ../drive_c. cp -n never overwrites what is already there.
        let defaultPrefix = Path.Combine(proton, "files", "share", "default_pfx")

        if Directory.Exists defaultPrefix then
            let copyTree (source: string) (destination: string) (followLinks: bool) =
                Directory.CreateDirectory destination |> ignore
                let copy = ProcessStartInfo(FileName = "cp", UseShellExecute = false)
                copy.ArgumentList.Add "-a"

                if followLinks then
                    copy.ArgumentList.Add "-L"

                copy.ArgumentList.Add "-n"
                copy.ArgumentList.Add(Path.Combine(source, "."))
                copy.ArgumentList.Add destination

                use copyProcess = Process.Start copy
                copyProcess.WaitForExit()

                if copyProcess.ExitCode <> 0 then
                    failwith $"copying {source} into {destination} failed with exit code {copyProcess.ExitCode}"

            copyTree (Path.Combine(defaultPrefix, "drive_c")) (Path.Combine(prefix, "drive_c")) true
            copyTree defaultPrefix prefix false

        let boot = ProcessStartInfo(FileName = wine, UseShellExecute = false)
        boot.ArgumentList.Add "wineboot"
        boot.ArgumentList.Add "-u"
        configure boot

        use bootProcess = Process.Start boot
        bootProcess.WaitForExit()

    let psi =
        ProcessStartInfo(FileName = wine, UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName exePath)

    psi.ArgumentList.Add exePath
    args |> Array.iter psi.ArgumentList.Add
    configure psi

    Process.Start psi

let startProcessUmu (exePath: string) (args: string array) =
    match launchMode () with
    | "proton" -> startProcessProton exePath args
    | _ ->
        // pass the arguments directly instead of building a shell command, so characters in the join URL (e.g. '?' or '&') are not interpreted by bash
        let psi =
            ProcessStartInfo(FileName = "umu-run", UseShellExecute = false)

        psi.ArgumentList.Add exePath
        args |> Array.iter psi.ArgumentList.Add
        applyNvidiaEnvironment psi

        Process.Start psi



let launch ticket year (p, _, v) =
    let procArgs = [| $"--play"; "-a"; authUrl; "-t"; authTicket; "-j"; joinUrl ticket year |]

    if Environment.OSVersion.Platform = PlatformID.Win32NT then
        try
            Ok(startProcess (playerPath p year v) procArgs)
        with e ->
            Error(FailedToLaunch e)
    else
        try
            Ok(startProcessUmu (playerPath p year v) procArgs)
        with e ->
            Error(FailedToLaunchUmu e)

// Register the protocol handler to this application
let registerURIWindows (p, year, v) =
    try
        let key =
            Registry.CurrentUser.CreateSubKey($"Software\\Classes\\{launcherScheme}", true)

        // same as reg structure created by 2016 launcher
        key.SetValue("", $"URL: {name} Protocol")
        key.SetValue("URL Protocol", "")

        let shellKey = key.CreateSubKey "shell"
        let openKey = shellKey.CreateSubKey "open"
        let commandKey = openKey.CreateSubKey "command"

        let exePath = launcherPath p year v
        commandKey.SetValue("", $"\"{exePath}\" \"%%1\"")

        Ok(p, year, v)
    with e ->
        Error(FailedToRegister e)

let runRegistrationCommand fileName (args: string array) =
    let psi = ProcessStartInfo(FileName = fileName, UseShellExecute = false)
    args |> Array.iter psi.ArgumentList.Add

    try
        use proc = Process.Start psi
        proc.WaitForExit()

        if proc.ExitCode <> 0 then
            Error(FailedToRegister(Exception $"{fileName} exited with code {proc.ExitCode}"))
        else
            Ok()
    with e ->
        Error(FailedToRegister e)

let chmodExec execPath = runRegistrationCommand "chmod" [| "+x"; execPath |]

// Quote a path for a desktop file's Exec key. The quoting rules apply after the ones for every string value, where a backslash is written as 2, so each backslash the quoting adds has to be doubled as well.
let escapeDesktopExecArg (value: string) =
    let sb = Text.StringBuilder()

    for c in value do
        match c with
        | '\\' -> sb.Append(@"\\\\") |> ignore
        | '"' | '`' | '$' -> sb.Append(@"\\").Append(c) |> ignore
        | '%' -> sb.Append("%%") |> ignore
        | _ -> sb.Append(c) |> ignore

    sb.ToString()

let registerURILinux (p, year, v) =
    // $XDG_DATA_HOME, or ~/.local/share when it's not set; desktop files anywhere else are never found. Without DoNotVerify this is empty when the folder doesn't exist yet.
    let dataHome =
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify)

    let applicationsDir = Path.Combine(dataHome, "applications")

    printfn "%s" applicationsDir

    let execPath = launcherPath p year v
    let desktopFilename = $"{name.ToLowerInvariant()}-launcher.desktop"
    let desktopPath = Path.Combine(applicationsDir, desktopFilename)

    let desktopContents =
        $"""
[Desktop Entry]
Name={name} Launcher
Comment=Handle {launcherScheme} links
Exec="{escapeDesktopExecArg execPath}" %%U
Type=Application
Terminal=false
NoDisplay=false
Categories=Utility;Application;
MimeType=x-scheme-handler/{launcherScheme};
"""

    try
        Directory.CreateDirectory applicationsDir |> ignore
        File.WriteAllText(desktopPath, desktopContents)

        match chmodExec execPath with
        | Error e -> Error e
        | Ok () ->
            match runRegistrationCommand "xdg-mime" [| "default"; desktopFilename; $"x-scheme-handler/{launcherScheme}" |] with
            | Error e -> Error e
            | Ok () -> Ok(p, year, v)
    with e ->
        Error(FailedToRegister e)

let checkThatItLaunchedCorrectly (p: Process) =
    if p.HasExited then Error ClientNotFound else Ok()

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

let handleError (c: Event<Control>) =
    function
    | VersionTooLong ->
        c.Trigger(
            ErrorMessage
                $"There was an error when trying to get the version from {name}.\n\
                The version string for {name} is too long."
        )
    | VersionMissing ->
        c.Trigger(
            ErrorMessage
                $"There was an error when trying to get the version from {name}.\n\
                The version string for {name} is missing."
        )
    | VersionInvalid ->
        c.Trigger(
            ErrorMessage
                $"There was an error when trying to get the version from {name}.\n\
                The version string for {name} must be 13 characters from 0-9 and a-v."
        )
    | ManifestFailedToGet code ->
        c.Trigger(
            ErrorMessage
                $"There was an error when trying to get the setup manifest from {name}.\n\
                The server returned a {code} status code."
        )
    | ManifestInvalid message ->
        c.Trigger(
            ErrorMessage
                $"The setup manifest from {name} is invalid.\n\
                \n\
                Details: {message}"
        )
    | ManifestSignatureInvalid ->
        c.Trigger(
            ErrorMessage
                $"The setup manifest from {name} could not be verified.\n\
                Please try again or check for updates."
        )
    | FailedToGet(thing, code) ->
        c.Trigger(
            ErrorMessage
                $"There was an error when trying to download the {name} {thing}.\n\
                The server returned a {code} status code."
        )
    | FailedToDownload(thing, ex) ->
        c.Trigger(
            ErrorMessage
                $"Failed to download the {name} {thing}.\n\
                Please check your internet connection and try again.\n\
                \n\
                Details: {ex.Message}"
        )
    | FailedToInstall(thing, ex) ->
        c.Trigger(
            ErrorMessage
                $"Failed to install the {name} {thing}.\n\
                Please make sure write permissions are given to the installation directory, and there are no existing files with the same name.\n\
                \n\
                Details: {ex.Message}"
        )
    | FailedToConnect ex ->
        c.Trigger(
            ErrorMessage
                $"Failed to connect to {name}.\n\
                Please check your internet connection and try again.\n\
                \n\
                Details: {ex.Message}"
        )
    | ClientMismatch message ->
        c.Trigger(
            ErrorMessage
                $"The downloaded {name} client failed verification.\n\
                \n\
                Details: {message}"
        )
    | LauncherMismatch message ->
        c.Trigger(
            ErrorMessage
                $"The downloaded {name} launcher failed verification.\n\
                \n\
                Details: {message}"
        )
    | ClientNotFound ->
        c.Trigger(
            ErrorMessage
                $"The {name} client was not found.\n\
                Please make sure that the client is installed and try again."
        )
    | FailedToRemoveOldVersions n ->
        let ex = if n = 1 then "" else "s"

        c.Trigger(
            ErrorMessage
                $"Failed to remove {n} old version{ex} of the {name} client.\n\
                Please make sure write permissions are given to the versions directory."
        )
    | FailedToLaunch ex ->
        c.Trigger(
            ErrorMessage
                $"Failed to launch {name}.\n\
                \n\
                Details: {ex.Message}"
        )
    | FailedToLaunchUmu ex ->
        // umu-run is only involved when it's been asked for
        let advice =
            if Environment.GetEnvironmentVariable "MERCURY_LAUNCH_MODE" = "umu" then
                "Make sure you have umu-run installed and configured correctly.\n\n\
                https://github.com/Open-Wine-Components/umu-launcher"
            else
                "Make sure you have a version of Proton installed in Steam's compatibilitytools.d folder."

        c.Trigger(
            ErrorMessage
                $"Failed to launch {name}.\n\
                {advice}\n\
                \n\
                Details: {ex.Message}"
        )
    | FailedToRegister ex ->
        c.Trigger(
            ErrorMessage
                $"Failed to register the {name} protocol handler.\n\
                \n\
                Details: {ex.Message}"
        )
    | UnexpectedError ex ->
        c.Trigger(
            ErrorMessage
                $"Something went wrong while starting {name}.\n\
                \n\
                Details: {ex.Message}"
        )

let trigger (u: Event<Update list>) updates d =
    u.Trigger updates
    Ok d

let saveLauncher (p, year, v) (sourcePath: string) =
    let path = launcherPath p year v
    let tempPath = Path.Combine(Path.GetDirectoryName path, $".{Path.GetFileName path}.{Path.GetRandomFileName()}")

    try
        File.Copy(sourcePath, tempPath)
        File.Move(tempPath, path, true)
        Ok(p, year, v)
    with e ->
        try File.Delete tempPath with _ -> ()
        Error(FailedToInstall("launcher", e))

let yes x a =
    x ()
    Ok a

let downloadAndInstallClient (client: HttpClient) (u: Event<Update list>) executable (manifest: ManifestEntry) (d, p, year, v) =
    if d then
        Ok(p, year, v)
    else
        download client u (setupUrlFor year) "client" manifest.Version maxClientDownloadSize (fun archivePath ->
            verifyClient manifest archivePath
            >>= trigger u [ Indeterminate true; Text "Installing client..." ]
            >>= untarClient executable p year v)

let downloadAndInstallLauncher (client: HttpClient) (u: Event<Update list>) (manifest: SetupManifest) (d, p, year, v) =
    if d then
        Ok(p, year, v)
    else
        download client u setupUrl "launcher" (launcherFilename ()) maxLauncherDownloadSize (fun downloadPath ->
            verifyLauncher manifest.Launcher downloadPath
            >>= trigger u [ Text "Installing launcher..." ]
            >>= saveLauncher (p, year, v))

let launchAndComplete (c: Event<Control>) (u: Event<Update list>) ticket year (p, _, v) =
    if ticket = "" then
        u.Trigger [ Text $"Clearing old versions..." ]
        let r = clearOldVersions p year v ()

        if r.IsOk then
            u.Trigger [ Progress 100; Indeterminate false; Text "Done!" ]

            c.Trigger(SuccessMessage $"{name} has been successfully installed and is ready to use!")

        // TODO: redirect to site
        r
    else
        u.Trigger [ Text $"Starting {name}..." ]

        launch ticket year (p, year, v)
        >>= trigger u [ Text $"Finishing up..." ]
        >>= checkThatItLaunchedCorrectly
        >>= trigger u [ Text $"Clearing old versions..." ]
        >>= clearOldVersions p year v

let installVersion client (u: Event<Update list>) year executable (manifest: SetupManifest) =
    getPath year manifest.Client.Version
    >>= log
    >>= trigger u [ Text "Getting client..." ]
    >>= ensurePath executable
    >>= log
    >>= trigger u [ Text "Downloading client..." ]
    >>= downloadAndInstallClient client u executable manifest.Client
    >>= ensurePath launcherPath
    >>= log
    >>= trigger u [ Text "Downloading launcher..." ]
    >>= downloadAndInstallLauncher client u manifest
    >>= log

let init ticket year (c: Event<Control>) (u: Event<Update list>) =
    u.Trigger [ Text $"Connecting to {name}..."; Indeterminate false ]

    use client = new HttpClient()

    let result =
        requestManifest client year
        >>= log
        >>= installVersion client u year playerPath
        >>= yes (fun () -> log "register time" |> ignore)
        >>= trigger u [ Text "Registering protocol..." ]
        >>= (if Environment.OSVersion.Platform = PlatformID.Win32NT then
                 registerURIWindows
             else
                 registerURILinux)
        >>= yes (fun () -> log "registered" |> ignore)
        >>= launchAndComplete c u ticket year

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

// Mariner sets this when a Studio opened directly hands over to the launcher, and the launcher sets it on the Studio it starts so that one doesn't hand over again
let studioMarker = "MERCURY_STUDIO_LAUNCHED"

let startStudio (args: string array) exe =
    if Environment.OSVersion.Platform = PlatformID.Win32NT then
        try
            let info = ProcessStartInfo(FileName = exe, UseShellExecute = false)
            info.Environment[studioMarker] <- "1"
            args |> Array.iter info.ArgumentList.Add
            Ok(Process.Start info)
        with e -> Error(FailedToLaunch e)
    else
        try
            Ok(startProcessUmu exe args)
        with e -> Error(FailedToLaunchUmu e)

let initStudio year args (c: Event<Control>) (u: Event<Update list>) =
    u.Trigger [ Text "Checking for Studio updates..."; Indeterminate true ]
    use check = new HttpClient(Timeout = TimeSpan.FromSeconds 10.)
    let result =
        match requestManifest check year with
        | Ok manifest ->
            use client = new HttpClient()
            installVersion client u year studioPath manifest
            >>= fun (p, y, v) -> startStudio args (studioPath p y v)
        | Error (FailedToConnect _ | ManifestFailedToGet _ as failure) ->
            // Only fall back for availability failures, never failed verification.
            match installedVersionFolder year with
            | Some folder ->
                let exe = Path.Combine(folder, $"{name}StudioBeta.exe")
                if File.Exists exe then startStudio args exe else Error failure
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
