module Fixtures

open Paths
open System.Formats.Tar
open System.IO
open System.IO.Compression
open Types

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

let clientArchive folder (files: (string * string) list) =
    let path = Path.Combine(folder, Path.GetRandomFileName())
    use gz = new GZipStream(File.Create path, CompressionLevel.Fastest)
    use tar = new TarWriter(gz)

    for name, contents in files do
        tar.WriteEntry(
            PaxTarEntry(
                TarEntryType.RegularFile,
                name,
                DataStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes contents)
            )
        )

    path
