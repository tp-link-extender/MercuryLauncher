module Files

open System.IO
open System.Threading

// Only one launcher at a time can move installs in this folder into place. The system unlocks the file if a launcher is interrupted, and moving a folder is quick, so there's never long to wait.
let lockInstalls (folder: string) (action: unit -> unit) =
    let rec openLock attempts =
        try
            new FileStream(Path.Combine(folder, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)
        with :? IOException when attempts > 1 ->
            Thread.Sleep 50
            openLock (attempts - 1)

    use _lock = openLock 200
    action ()

// Copies everything in a folder which the destination doesn't already have, keeping permissions and modification times. `cp -n` would do, but it reports files it skips as a failure in GNU coreutils 9.2 to 9.4.
let rec copyMissing followLinks (source: string) (destination: string) =
    Directory.CreateDirectory destination |> ignore

    for entry in DirectoryInfo(source).GetFileSystemInfos() do
        let target = Path.Combine(destination, entry.Name)
        // a link counts as there even if what it points to isn't
        let targetIsLink = not (isNull (FileInfo(target).LinkTarget))
        let missing = not (targetIsLink || Path.Exists target)

        if not followLinks && not (isNull entry.LinkTarget) then
            if missing then
                File.CreateSymbolicLink(target, entry.LinkTarget) |> ignore
        elif entry :? DirectoryInfo then
            // don't copy through a link to somewhere else, such as the user's own documents
            if not targetIsLink then
                copyMissing followLinks entry.FullName target

                if missing then
                    File.SetUnixFileMode(target, File.GetUnixFileMode entry.FullName)
                    Directory.SetLastWriteTimeUtc(target, Directory.GetLastWriteTimeUtc entry.FullName)
        elif missing then
            // this follows links, and keeps the permissions and modification time
            File.Copy(entry.FullName, target)
