module Tests

open Cleanup
open Install
open Paths
open Register
open System
open System.Diagnostics
open System.Formats.Tar
open System.IO
open System.IO.Compression
open System.Security.Cryptography
open Types
open Xunit

let withBase (test: string -> unit) =
    let folder = Directory.CreateTempSubdirectory("mercury-launcher-tests-").FullName

    try
        test folder
    finally
        Directory.Delete(folder, true)

let install folder version =
    { Base = folder; Year = Client2013; Version = version }

// a finished install of a version, with a file in it for every executable
let addInstall folder version =
    let install = install folder version
    Directory.CreateDirectory(versionPath install) |> ignore

    for path in [ playerPath install; studioPath install; launcherPath install ] do
        File.WriteAllText(path, version)

    install

[<Fact>]
let ``both SHA3 implementations agree`` () =
    // sizes around the 136-byte blocks SHA3-256 works in, and the 8192-byte reads
    for size in [ 0; 1; 135; 136; 137; 271; 272; 8191; 8192; 8193; 100000 ] do
        let data = RandomNumberGenerator.GetBytes size
        Assert.Equal<byte array>(SHA3_256.HashData data, Sha3.sha3_256_stream_managed (new MemoryStream(data)))

[<Fact>]
let ``clearing old versions keeps the current one and other years`` () =
    withBase (fun folder ->
        let old = addInstall folder "old"
        let current = addInstall folder "current"
        let otherYear = { old with Year = Client2016 }
        Directory.CreateDirectory(versionPath otherYear) |> ignore
        clearOldVersions current
        Assert.False(Directory.Exists(versionPath old))
        Assert.True(File.Exists(playerPath current))
        Assert.True(Directory.Exists(versionPath otherYear)))

[<Fact>]
let ``clearing old versions only removes leftovers from another day`` () =
    withBase (fun folder ->
        let current = addInstall folder "current"
        let leftover = Path.Combine(yearPath folder Client2013, ".version-a-leftover")
        let inProgress = Path.Combine(yearPath folder Client2013, ".version-a-progress")

        for path in [ leftover; inProgress ] do
            Directory.CreateDirectory path |> ignore

        Directory.SetLastWriteTimeUtc(leftover, DateTime.UtcNow.AddDays -2.)
        clearOldVersions current
        Assert.False(Directory.Exists leftover)
        Assert.True(Directory.Exists inProgress))

[<Fact>]
let ``clearing old versions keeps one which is running`` () =
    if not (OperatingSystem.IsWindows()) then
        withBase (fun folder ->
            let old = addInstall folder "old"
            let current = addInstall folder "current"
            let info = ProcessStartInfo("sleep", "60", WorkingDirectory = versionPath old)
            use running = Process.Start info

            try
                clearOldVersions current
                Assert.True(File.Exists(playerPath old))
            finally
                running.Kill()
                running.WaitForExit()

            clearOldVersions current
            Assert.False(Directory.Exists(versionPath old)))

[<Fact>]
let ``clearing old versions keeps the one which opens links`` () =
    if not (OperatingSystem.IsWindows()) then
        withBase (fun folder ->
            let dataHome = Environment.GetEnvironmentVariable "XDG_DATA_HOME"
            Environment.SetEnvironmentVariable("XDG_DATA_HOME", folder)

            try
                let old = addInstall (Path.Combine(folder, "100% $odd")) "old"
                let current = { old with Version = "current" }
                Directory.CreateDirectory(versionPath current) |> ignore
                writeDesktopFile old
                clearOldVersions current
                Assert.True(File.Exists(launcherPath old))
                writeDesktopFile current
                clearOldVersions current
                Assert.False(Directory.Exists(versionPath old))
            finally
                Environment.SetEnvironmentVariable("XDG_DATA_HOME", dataHome))

[<Fact>]
let ``saving a launcher replaces the old one and makes it executable`` () =
    withBase (fun folder ->
        let current = addInstall folder "current"
        let download = Path.Combine(folder, "download")
        File.WriteAllText(download, "new")
        Assert.True((saveLauncher current download).IsOk)
        Assert.Equal("new", File.ReadAllText(launcherPath current))
        Assert.Equal(3, Directory.GetFiles(versionPath current).Length)

        if not (OperatingSystem.IsWindows()) then
            Assert.True((File.GetUnixFileMode(launcherPath current)).HasFlag UnixFileMode.UserExecute))

let clientArchive folder (files: (string * string) list) =
    let path = Path.Combine(folder, Path.GetRandomFileName())
    use gz = new GZipStream(File.Create path, CompressionLevel.Fastest)
    use tar = new TarWriter(gz)

    for name, contents in files do
        tar.WriteEntry(PaxTarEntry(TarEntryType.RegularFile, name, DataStream = new MemoryStream(Text.Encoding.UTF8.GetBytes contents)))

    path

[<Fact>]
let ``launchers installing the same version at once all succeed`` () =
    withBase (fun folder ->
        for round in 1..20 do
            let install = install folder $"v{round}"
            let archive = clientArchive folder [ Path.GetFileName(playerPath install), "player"; "content/a.txt", "a" ]
            let results = Array.Parallel.init 4 (fun _ -> untarClient playerPath install archive)
            Assert.All(results, fun result -> Assert.True(result.IsOk, $"{result}"))
            Assert.Equal("a", File.ReadAllText(Path.Combine(versionPath install, "content", "a.txt")))
            Assert.Empty(Directory.GetDirectories(yearPath folder Client2013, ".version-*")))

[<Fact>]
let ``launchers repairing the same install at once all succeed`` () =
    withBase (fun folder ->
        for round in 1..20 do
            let install = install folder $"v{round}"
            Directory.CreateDirectory(versionPath install) |> ignore
            File.WriteAllText(Path.Combine(versionPath install, "damaged"), "")
            let archive = clientArchive folder [ Path.GetFileName(playerPath install), "player" ]
            let results = Array.Parallel.init 4 (fun _ -> untarClient playerPath install archive)
            Assert.All(results, fun result -> Assert.True(result.IsOk, $"{result}"))
            Assert.False(File.Exists(Path.Combine(versionPath install, "damaged"))))

[<Fact>]
let ``registering the handler only has to work without a ticket`` () =
    withBase (fun folder ->
        // there is no launcher in this folder to make executable, so registering it fails
        let install = install folder "missing"
        Assert.True((Program.registerHandler "" install).IsError)
        Assert.True((Program.registerHandler "ticket" install).IsOk))

[<Fact>]
let ``an archive can't write outside its install`` () =
    withBase (fun folder ->
        let install = install folder "v"
        let archive = clientArchive folder [ "../../escaped", "x" ]
        Assert.True((untarClient playerPath install archive).IsError)
        Assert.Empty(Directory.GetFiles(folder, "escaped", SearchOption.AllDirectories))
        Assert.False(Directory.Exists(versionPath install)))
