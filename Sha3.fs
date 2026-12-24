module Sha3

open System
open System.Buffers.Binary
open System.IO
open System.Numerics
open System.Security.Cryptography

// Keccak-f[1600] round constants.
let private roundConstants = [|
    0x0000000000000001UL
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
    0x8000000080008008UL
|]

// The rho and pi steps move every lane but the first in a single cycle. These are the lanes in the order the cycle visits them, and how far each one is rotated on the way.
let private laneOrder = [|
    10
    7
    11
    17
    18
    3
    5
    16
    8
    21
    24
    4
    15
    23
    19
    13
    12
    2
    20
    14
    22
    9
    6
    1
|]

let private rotations = [|
    1
    3
    6
    10
    15
    21
    28
    36
    45
    55
    2
    14
    27
    41
    56
    8
    25
    43
    62
    18
    39
    61
    20
    44
|]

// Written with few array accesses, since a launcher checks itself with this every time it runs on a Windows version without SHA3
let private keccakF (state: uint64 array) =
    for rc in roundConstants do
        // theta
        let c0 = state[0] ^^^ state[5] ^^^ state[10] ^^^ state[15] ^^^ state[20]
        let c1 = state[1] ^^^ state[6] ^^^ state[11] ^^^ state[16] ^^^ state[21]
        let c2 = state[2] ^^^ state[7] ^^^ state[12] ^^^ state[17] ^^^ state[22]
        let c3 = state[3] ^^^ state[8] ^^^ state[13] ^^^ state[18] ^^^ state[23]
        let c4 = state[4] ^^^ state[9] ^^^ state[14] ^^^ state[19] ^^^ state[24]
        let d0 = c4 ^^^ BitOperations.RotateLeft(c1, 1)
        let d1 = c0 ^^^ BitOperations.RotateLeft(c2, 1)
        let d2 = c1 ^^^ BitOperations.RotateLeft(c3, 1)
        let d3 = c2 ^^^ BitOperations.RotateLeft(c4, 1)
        let d4 = c3 ^^^ BitOperations.RotateLeft(c0, 1)

        for row in 0..4 do
            let y = row * 5
            state[y] <- state[y] ^^^ d0
            state[y + 1] <- state[y + 1] ^^^ d1
            state[y + 2] <- state[y + 2] ^^^ d2
            state[y + 3] <- state[y + 3] ^^^ d3
            state[y + 4] <- state[y + 4] ^^^ d4

        // rho and pi
        let mutable moving = state[1]

        for i in 0 .. laneOrder.Length - 1 do
            let lane = laneOrder[i]
            let next = state[lane]
            state[lane] <- BitOperations.RotateLeft(moving, rotations[i])
            moving <- next

        // chi
        for row in 0..4 do
            let y = row * 5
            let a0 = state[y]
            let a1 = state[y + 1]
            let a2 = state[y + 2]
            let a3 = state[y + 3]
            let a4 = state[y + 4]
            state[y] <- a0 ^^^ (~~~a1 &&& a2)
            state[y + 1] <- a1 ^^^ (~~~a2 &&& a3)
            state[y + 2] <- a2 ^^^ (~~~a3 &&& a4)
            state[y + 3] <- a3 ^^^ (~~~a4 &&& a0)
            state[y + 4] <- a4 ^^^ (~~~a0 &&& a1)

        // iota
        state[0] <- state[0] ^^^ rc

// SHA3-256 absorbed in 1088-bit blocks and squeezed to 256 bits.
type Sha3_256() =
    let rate = 136
    let state = Array.zeroCreate<uint64> 25
    let block = Array.zeroCreate<byte> rate
    let mutable blockLength = 0
    let mutable finished = false

    let xorBlock () =
        for laneIndex in 0 .. rate / 8 - 1 do
            let offset = laneIndex * 8

            let lane = BinaryPrimitives.ReadUInt64LittleEndian(ReadOnlySpan(block, offset, 8))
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
                output.[laneIndex * 8 + byteIndex] <- byte (lane >>> 8 * byteIndex &&& 0xFFUL)

        output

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
