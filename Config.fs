module Config

open System.IO
open System.Reflection

// Keep these in step with Name and Domain in mercury.core.ts. They're compiled into the launcher, so a change needs a rebuild.
let name = "Mercury"
let domain = "mercs.dev"

let readEmbeddedResource (resourceName: string) =
    let assembly = Assembly.GetExecutingAssembly()
    use stream = assembly.GetManifestResourceStream resourceName

    if isNull stream then
        failwithf $"Resource '{resourceName}' not found in assembly."
    else
        use memoryStream = new MemoryStream()
        stream.CopyTo memoryStream
        memoryStream.ToArray()

let icon = readEmbeddedResource "MercuryLauncher.iconlight.png"
