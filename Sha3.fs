module Sha3

open System.IO
open System.Security.Cryptography

// Keccak-f[1600] round constants.
let private roundConstants =
    [| 0x0000000000000001UL
       0x0000000000008082UL
       0x800000000000808aUL
       0x8000000080008000UL
       0x000000000000808bUL
       0x0000000080000001UL
       0x8000000080008081UL
       0x8000000000008009UL
       0x000000000000008aUL
       0x0000000000000088UL
       0x0000000080008009UL
       0x000000008000000aUL
       0x000000008000808bUL
       0x800000000000008bUL
       0x8000000000008089UL
       0x8000000000008003UL
       0x8000000000008002UL
       0x8000000000000080UL
       0x000000000000800aUL
       0x800000008000000aUL
       0x8000000080008081UL
       0x8000000000008080UL
       0x0000000080000001UL
       0x8000000080008008UL |]

// Rotation offsets for the rho step, indexed by x + 5 * y.
let private rotationOffsets =
    [| 0
       1
       62
       28
       27
       36
       44
       6
       55
       20
       3
       10
       43
       25
       39
       41
       45
       15
       21
       8
       18
       2
       61
       56
       14 |]

let private rotl (value: uint64) (bits: int) =
    if bits = 0 then value else (value <<< bits) ||| (value >>> (64 - bits))

let private keccakF (state: uint64 array) =
    let columns = Array.zeroCreate<uint64> 5
    let next = Array.zeroCreate<uint64> 25

    for rc in roundConstants do
        // theta
        for x in 0..4 do
            columns.[x] <- state.[x] ^^^ state.[x + 5] ^^^ state.[x + 10] ^^^ state.[x + 15] ^^^ state.[x + 20]

        for x in 0..4 do
            let d = columns.[(x + 4) % 5] ^^^ rotl columns.[(x + 1) % 5] 1

            for y in 0..4 do
                state.[x + 5 * y] <- state.[x + 5 * y] ^^^ d

        // rho and pi
        for x in 0..4 do
            for y in 0..4 do
                let rotated = rotl state.[x + 5 * y] rotationOffsets.[x + 5 * y]
                next.[y + 5 * ((2 * x + 3 * y) % 5)] <- rotated

        // chi
        for x in 0..4 do
            for y in 0..4 do
                state.[x + 5 * y] <- next.[x + 5 * y] ^^^ ((~~~next.[((x + 1) % 5) + 5 * y]) &&& next.[((x + 2) % 5) + 5 * y])

        // iota
        state.[0] <- state.[0] ^^^ rc

// SHA3-256 absorbed in 1088-bit blocks and squeezed to 256 bits.
type Sha3_256() =
    let rate = 136
    let state = Array.zeroCreate<uint64> 25
    let block = Array.zeroCreate<byte> rate
    let mutable blockLength = 0
    let mutable finished = false

    let xorBlock () =
        for laneIndex in 0..(rate / 8) - 1 do
            let offset = laneIndex * 8

            let lane =
                uint64 block.[offset]
                ||| (uint64 block.[offset + 1] <<< 8)
                ||| (uint64 block.[offset + 2] <<< 16)
                ||| (uint64 block.[offset + 3] <<< 24)
                ||| (uint64 block.[offset + 4] <<< 32)
                ||| (uint64 block.[offset + 5] <<< 40)
                ||| (uint64 block.[offset + 6] <<< 48)
                ||| (uint64 block.[offset + 7] <<< 56)

            state.[laneIndex] <- state.[laneIndex] ^^^ lane

    member _.Absorb(data: byte array, offset: int, count: int) =
        if finished then
            invalidOp "Cannot absorb data after the SHA3-256 hash has been finalised."

        let mutable index = offset
        let mutable remaining = count

        while remaining > 0 do
            let take = min (rate - blockLength) remaining
            Array.blit data index block blockLength take
            blockLength <- blockLength + take
            index <- index + take
            remaining <- remaining - take

            if blockLength = rate then
                xorBlock ()
                keccakF state
                blockLength <- 0

    member _.Finish() : byte array =
        if not finished then
            Array.fill block blockLength (rate - blockLength) 0uy
            block.[blockLength] <- block.[blockLength] ^^^ 0x06uy
            block.[rate - 1] <- block.[rate - 1] ^^^ 0x80uy
            xorBlock ()
            keccakF state
            finished <- true

        let output = Array.zeroCreate<byte> 32

        for laneIndex in 0..3 do
            let lane = state.[laneIndex]

            for byteIndex in 0..7 do
                output.[laneIndex * 8 + byteIndex] <- byte ((lane >>> (8 * byteIndex)) &&& 0xFFUL)

        output

let sha3_256 (data: byte array) : byte array =
    let hasher = Sha3_256()
    hasher.Absorb(data, 0, data.Length)
    hasher.Finish()

let sha3_256_stream_managed (stream: Stream) : byte array =
    let hasher = Sha3_256()
    let buffer = Array.zeroCreate<byte> 8192
    let mutable read = stream.Read(buffer, 0, buffer.Length)

    while read > 0 do
        hasher.Absorb(buffer, 0, read)
        read <- stream.Read(buffer, 0, buffer.Length)

    hasher.Finish()

// The system's own implementation is many times faster, but Windows only has one from Windows 11 24H2
let sha3_256_stream (stream: Stream) : byte array =
    if SHA3_256.IsSupported then
        SHA3_256.HashData stream
    else
        sha3_256_stream_managed stream
