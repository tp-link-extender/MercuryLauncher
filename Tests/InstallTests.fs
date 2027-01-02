module InstallTests

open Fixtures
open Install
open Paths
open SelfUpdate
open System
open System.IO
open System.Security.Cryptography
open Types
open Xunit

[<Fact>]
let ``both SHA3 implementations agree`` () =
    // sizes around the 136-byte blocks SHA3-256 works in, and the 8192-byte reads
    for size in [ 0; 1; 135; 136; 137; 271; 272; 8191; 8192; 8193; 100000 ] do
        let data = RandomNumberGenerator.GetBytes size
        Assert.Equal<byte array>(SHA3_256.HashData data, Sha3.sha3_256_stream_managed (new MemoryStream(data)))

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
let ``an archive can't write outside its install`` () =
    withBase (fun folder ->
        let install = install folder "v"
        let archive = clientArchive folder [ "../../escaped", "x" ]
        Assert.True((untarClient playerPath install archive).IsError)
        Assert.Empty(Directory.GetFiles(folder, "escaped", SearchOption.AllDirectories))
        Assert.False(Directory.Exists(versionPath install)))

[<Fact>]
let ``both Clients receive only a session reference over HTTPS`` () =
    for year in [ Client2013; Client2016 ] do
        let uri = Uri(joinUrl "local-session" year)
        Assert.Equal("https", uri.Scheme)
        Assert.Equal("?session=local-session", uri.Query)
        Assert.Equal((if year = Client2013 then "/game/join" else "/game/join/2016"), uri.AbsolutePath)
