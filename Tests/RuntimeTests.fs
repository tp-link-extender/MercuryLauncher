module RuntimeTests

open Files
open Fixtures
open Proton
open System
open System.Formats.Tar
open System.IO
open System.IO.Compression
open Xunit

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
