module Manifest

open Download
open Paths
open System
open System.IO
open System.Net
open System.Net.Http
open System.Security.Cryptography
open System.Text.Json
open Types

let setupSigningPublicKey =
    """-----BEGIN PUBLIC KEY-----
MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEgwzvXJNaycl/FzlIeWIfRDE0b+Ud
6dDHV6QkDOuiKjajQC/zReqATMILOK1991Tqv70VLkcYJJrn1tHlrhiqxg==
-----END PUBLIC KEY-----"""

let maxManifestSize = 64 * 1024

let tryGetProperty (name: string) (element: JsonElement) : Result<JsonElement, ErrorType> =
    let mutable value = Unchecked.defaultof<JsonElement>

    if element.ValueKind = JsonValueKind.Object && element.TryGetProperty(name, &value) then
        Ok value
    else
        Error(ManifestInvalid $"The manifest is missing the '{name}' field.")

let getString (name: string) (element: JsonElement) : Result<string, ErrorType> =
    if element.ValueKind = JsonValueKind.String then
        match element.GetString() with
        | null -> Error(ManifestInvalid $"The manifest field '{name}' must be a string.")
        | value -> Ok value
    else
        Error(ManifestInvalid $"The manifest field '{name}' must be a string.")

let getPositiveSize (name: string) (element: JsonElement) : Result<int64, ErrorType> =
    let mutable size = 0L

    if element.ValueKind = JsonValueKind.Number && element.TryGetInt64(&size) && size > 0L then
        Ok size
    else
        Error(ManifestInvalid $"The manifest field '{name}' must be a positive integer.")

let isValidSha3Hash (hash: string) =
    hash.Length = 64
    && (hash |> Seq.forall (fun c -> (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))

let decodeManifestOuter (bytes: byte array) : Result<byte array * byte array, ErrorType> =
    try
        use document = JsonDocument.Parse bytes
        let root = document.RootElement

        tryGetProperty "payload" root
        >>= getString "payload"
        >>= fun payload ->
            tryGetProperty "signature" root
            >>= getString "signature"
            >>= fun signature ->
                try
                    Ok(Convert.FromBase64String payload, Convert.FromBase64String signature)
                with :? FormatException ->
                    Error(ManifestInvalid "The manifest payload and signature must be valid base64.")
    with :? JsonException as e ->
        Error(ManifestInvalid $"The manifest is not valid JSON: {e.Message}")

let verifyManifestSignature (payload: byte array) (signature: byte array) =
    try
        use ecdsa = ECDsa.Create()
        ecdsa.ImportFromPem setupSigningPublicKey
        ecdsa.VerifyData(payload, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)
    with _ -> false

let parseManifestPayload (payload: byte array) year : Result<SetupManifest, ErrorType> =
    try
        use document = JsonDocument.Parse payload
        let root = document.RootElement

        let client =
            tryGetProperty "algorithm" root
            >>= getString "algorithm"
            >>= fun algorithm ->
                if algorithm <> "sha3-256" then
                    Error(ManifestInvalid $"The manifest uses unsupported hash algorithm '{algorithm}'.")
                else
                    tryGetProperty "years" root
                    >>= fun years ->
                        tryGetProperty (versionString year) years
                        >>= fun platforms ->
                            tryGetProperty (launcherPlatform ()) platforms
                            >>= fun entry ->
                                tryGetProperty "version" entry
                                >>= getString "version"
                                >>= fun version ->
                                    validateVersion version
                                    >>= fun version ->
                                        tryGetProperty "size" entry
                                        >>= getPositiveSize "size"
                                        >>= fun size ->
                                            tryGetProperty "hash" entry
                                            >>= getString "hash"
                                            >>= fun hash ->
                                                if isValidSha3Hash hash then
                                                    Ok { Version = version; Size = size; Hash = hash }
                                                else
                                                    Error(ManifestInvalid "The manifest hash must be 64 lowercase hexadecimal characters.")

        client
        >>= fun client ->
            tryGetProperty "launchers" root
            >>= fun launchers ->
                tryGetProperty (launcherPlatform ()) launchers
                >>= fun entry ->
                    tryGetProperty "size" entry
                    >>= getPositiveSize "size"
                    >>= fun size ->
                        tryGetProperty "hash" entry
                        >>= getString "hash"
                        >>= fun hash ->
                            if isValidSha3Hash hash then
                                Ok { Client = client; Launcher = { Size = size; Hash = hash } }
                            else
                                Error(ManifestInvalid "The launcher hash must be 64 lowercase hexadecimal characters.")
    with :? JsonException as e ->
        Error(ManifestInvalid $"The manifest payload is not valid JSON: {e.Message}")

let requestManifest (client: HttpClient) year : Result<SetupManifest, ErrorType> =
    let downloaded =
        try
            use response = client.GetAsync($"{setupUrl}/manifest.json", HttpCompletionOption.ResponseHeadersRead).Result

            match response.StatusCode with
            | HttpStatusCode.OK ->
                let contentLength = response.Content.Headers.ContentLength

                if contentLength.HasValue && contentLength.Value > int64 maxManifestSize then
                    Error(ManifestInvalid $"The manifest is larger than the maximum allowed size of {maxManifestSize} bytes.")
                else
                    use stream = response.Content.ReadAsStreamAsync().Result
                    use output = new MemoryStream()
                    copyWithLimit stream output (int64 maxManifestSize) "setup manifest" ignore
                    Ok(output.ToArray())
            | code -> Error(ManifestFailedToGet code)
        with
        | :? AggregateException as e -> Error(FailedToConnect e.InnerException)
        | :? InvalidOperationException as e -> Error(ManifestInvalid e.Message)
        | e -> Error(FailedToConnect e)

    match downloaded with
    | Error e -> Error e
    | Ok bytes ->
        decodeManifestOuter bytes
        >>= fun (payload, signature) ->
            if verifyManifestSignature payload signature then
                parseManifestPayload payload year
            else
                Error ManifestSignatureInvalid
