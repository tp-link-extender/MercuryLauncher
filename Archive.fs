module Archive

open System
open System.Formats.Tar
open System.IO

let writeTarFile (entry: TarEntry) (target: string) =
    use output = File.Create target

    if not (isNull entry.DataStream) then
        entry.DataStream.CopyTo output

    // Keep the archive's permissions, such as the execute bit on the Linux CEF helper. Windows has no Unix modes, and SetUnixFileMode throws there.
    if not (OperatingSystem.IsWindows()) then
        File.SetUnixFileMode(target, entry.Mode)

let extractTar (source: Stream) (destination: string) =
    let root =
        Path.GetFullPath(destination).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)

    let rootPrefix = root + string Path.DirectorySeparatorChar

    let resolveEntryPath (entry: TarEntry) =
        let target = Path.GetFullPath(Path.Combine(root, entry.Name))

        if target <> root && not (target.StartsWith(rootPrefix, StringComparison.Ordinal)) then
            raise (
                InvalidOperationException
                    $"The tar entry '{entry.Name}' would be extracted outside the destination directory."
            )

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
        | entryType ->
            raise (InvalidOperationException $"The tar entry '{entry.Name}' has unsupported type {entryType}.")

        entry <- reader.GetNextEntry()
