module Verify

open System
open System.IO
open Types

let verifyDownload thing (mismatch: string -> ErrorType) (expectedSize: int64) (expectedHash: string) (path: string) =
    try
        let size = FileInfo(path).Length

        if size <> expectedSize then
            Error(mismatch $"The downloaded {thing} is {size} bytes, but the manifest specifies {expectedSize} bytes.")
        else
            let hash: byte array =
                use stream = File.OpenRead path
                Sha3.sha3_256_stream stream

            if Convert.ToHexString(hash).ToLowerInvariant() = expectedHash then
                Ok path
            else
                Error(mismatch $"The downloaded {thing} does not match the SHA3-256 hash in the manifest.")
    with e ->
        Error(FailedToDownload(thing, e))
