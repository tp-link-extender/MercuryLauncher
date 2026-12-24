module Tests

open Cleanup
open Files
open Install
open Paths
open Proton
open Register
open SelfUpdate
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

let install folder version = {
    Base = folder
    Year = Client2013
    Version = version
}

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
        tar.WriteEntry(
            PaxTarEntry(
                TarEntryType.RegularFile,
                name,
                DataStream = new MemoryStream(Text.Encoding.UTF8.GetBytes contents)
            )
        )

    path

[<Fact>]
let ``launchers installing the same version at once all succeed`` () =
    withBase (fun folder ->
        for round in 1..20 do
            let install = install folder $"v{round}"

            let archive =
                clientArchive folder [ Path.GetFileName(playerPath install), "player"; "content/a.txt", "a" ]

            let results =
                Array.Parallel.init 4 (fun _ -> untarClient playerPath install archive)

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

            let archive =
                clientArchive folder [ Path.GetFileName(playerPath install), "player" ]

            let results =
                Array.Parallel.init 4 (fun _ -> untarClient playerPath install archive)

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

[<Fact>]
let ``filling a prefix only copies what is missing`` () =
    if not (OperatingSystem.IsWindows()) then
        withBase (fun folder ->
            let source = Path.Combine(folder, "source")
            let path name = Path.Combine(folder, "prefix", name)

            let write (path: string) (contents: string) =
                Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
                File.WriteAllText(path, contents)

            write (Path.Combine(folder, "proton.dll")) "dll"
            write (Path.Combine(source, "windows", "kept")) "default"
            write (Path.Combine(source, "windows", "tool")) "tool"
            write (Path.Combine(source, "documents", "a")) "default"
            let mode = UnixFileMode.UserRead ||| UnixFileMode.UserExecute
            File.SetUnixFileMode(Path.Combine(source, "windows", "tool"), mode)

            File.CreateSymbolicLink(Path.Combine(source, "linked.dll"), "../proton.dll")
            |> ignore

            write (path "windows/kept") "mine"
            Directory.CreateDirectory(Path.Combine(folder, "home")) |> ignore
            File.CreateSymbolicLink(path "documents", "../home") |> ignore

            // the second time, everything is already there
            for _ in 1..2 do
                copyMissing true source (path "")
                Assert.Equal("mine", File.ReadAllText(path "windows/kept"))
                Assert.Equal(mode, File.GetUnixFileMode(path "windows/tool"))
                Assert.Equal("dll", File.ReadAllText(path "linked.dll"))
                Assert.Null(FileInfo(path "linked.dll").LinkTarget)
                Assert.Empty(Directory.GetFiles(Path.Combine(folder, "home")))

            File.Delete(path "linked.dll")
            copyMissing false source (path "")
            Assert.Equal("../proton.dll", FileInfo(path "linked.dll").LinkTarget)

            // a real failure is still reported
            File.Delete(path "linked.dll")
            File.Delete(Path.Combine(folder, "proton.dll"))

            Assert.ThrowsAny<IOException>(fun () -> copyMissing true source (path ""))
            |> ignore)

[<Fact>]
let ``installing Proton keeps its links and permissions, and removes old versions`` () =
    if not (OperatingSystem.IsWindows()) then
        withBase (fun folder ->
            let source = Path.Combine(folder, "source")
            let bin = Path.Combine(source, "new", "files", "bin")
            Directory.CreateDirectory bin |> ignore
            File.WriteAllText(Path.Combine(bin, "wine64"), "wine")
            let mode = UnixFileMode.UserRead ||| UnixFileMode.UserExecute
            File.SetUnixFileMode(Path.Combine(bin, "wine64"), mode)
            File.CreateSymbolicLink(Path.Combine(bin, "wine"), "wine64") |> ignore
            let archive = Path.Combine(folder, "proton.tar.gz")

            do
                use gz = new GZipStream(File.Create archive, CompressionLevel.Fastest)
                TarFile.CreateFromDirectory(source, gz, false)

            let root = Path.Combine(folder, "Proton")
            Directory.CreateDirectory(Path.Combine(root, "old")) |> ignore

            Assert.True((verifyProton (String('0', 64)) archive).IsError)

            for _ in 1..2 do
                Assert.True((untarProton root "new" archive).IsOk)

            removeOldProtons root "new"
            let wine = winePath (Path.Combine(root, "new"))
            Assert.Equal("wine64", FileInfo(wine).LinkTarget)
            Assert.Equal(mode, File.GetUnixFileMode wine)
            Assert.Equal<string>([ Path.Combine(root, "new") ], Directory.GetDirectories root))
