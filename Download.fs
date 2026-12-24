module Download

open System
open System.Diagnostics
open System.IO
open System.Net
open System.Net.Http
open System.Threading
open Types
open Window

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
            raise (
                InvalidOperationException $"The {thing} download exceeded the maximum allowed size of {maxSize} bytes."
            )

        destination.Write(buffer, 0, bytesRead)
        onProgress total
        bytesRead <- readBlock ()

let download
    (client: HttpClient)
    (u: Event<Update list>)
    (baseUrl: string)
    thing
    path
    maxSize
    (consume: string -> Result<'a, ErrorType>)
    : Result<'a, ErrorType> =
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
                    Error(
                        FailedToDownload(
                            thing,
                            InvalidOperationException
                                $"The {thing} download is larger than the maximum allowed size of {maxSize} bytes."
                        )
                    )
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
        try
            File.Delete tempPath
        with _ ->
            ()

        Error e
    | Ok() ->
        try
            consume tempPath
        finally
            try
                File.Delete tempPath
            with _ ->
                ()
