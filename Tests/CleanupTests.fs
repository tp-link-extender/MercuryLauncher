module CleanupTests

open Cleanup
open Fixtures
open Paths
open Register
open System
open System.Diagnostics
open System.IO
open Types
open Xunit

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
let ``registering the handler only has to work without a ticket`` () =
    withBase (fun folder ->
        // there is no launcher in this folder to make executable, so registering it fails
        let install = install folder "missing"
        Assert.True((registerHandler "" install).IsError)
        Assert.True((registerHandler "ticket" install).IsOk))
