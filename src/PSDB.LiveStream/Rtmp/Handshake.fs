/// RTMP handshake (C0/C1/C2 from the client, S0/S1/S2 from the server).
///
/// Two variants exist in the wild:
/// - Simple: S1 is random and S2 echoes C1.
/// - Complex (Flash Player 9+): C1 carries an HMAC-SHA256 digest keyed with the "Genuine Adobe Flash Player"
///   key, and the server must answer with digests keyed with the "Genuine Adobe Flash Media Server" key.
///   librtmp (the client OBS is built on) verifies those server digests, so they are computed exactly as
///   librtmp and ffmpeg expect.
module PSDB.LiveStream.Rtmp.Handshake

open System
open System.Security.Cryptography
open System.Text

[<Literal>]
let PacketSize = 1536

[<Literal>]
let private DigestLength = 32

let private flashPlayerKey = Encoding.ASCII.GetBytes "Genuine Adobe Flash Player 001"

let private mediaServerKey =
    Array.append
        (Encoding.ASCII.GetBytes "Genuine Adobe Flash Media Server 001")
        [| 0xF0uy; 0xEEuy; 0xC2uy; 0x4Auy; 0x80uy; 0x68uy; 0xBEuy; 0xE8uy
           0x2Euy; 0x00uy; 0xD0uy; 0xD1uy; 0x02uy; 0x9Euy; 0x7Euy; 0x57uy
           0x6Euy; 0xECuy; 0x5Duy; 0x2Duy; 0x29uy; 0x80uy; 0x6Fuy; 0xABuy
           0x93uy; 0xB8uy; 0xE6uy; 0x36uy; 0xCFuy; 0xEBuy; 0x31uy; 0xAEuy |]

/// The S1 digest uses only the textual part of the server key; S2 uses all of it.
let private mediaServerTextKey = mediaServerKey[.. 35]

/// Where the 4 bytes that locate the digest live. Clients use one of two layouts.
type DigestLayout =
    | OffsetAt8
    | OffsetAt772

let digestPosition (packet: ReadOnlySpan<byte>) (layout: DigestLayout) =
    let baseOffset =
        match layout with
        | OffsetAt8 -> 8
        | OffsetAt772 -> 772

    let sum =
        int packet[baseOffset] + int packet[baseOffset + 1] + int packet[baseOffset + 2] + int packet[baseOffset + 3]

    sum % 728 + baseOffset + 4

/// HMAC over the packet with the 32 digest bytes at position cut out.
let private digestExcluding (packet: ReadOnlySpan<byte>) (position: int) (key: byte[]) =
    let joined = Array.zeroCreate<byte> (PacketSize - DigestLength)
    packet.Slice(0, position).CopyTo(joined.AsSpan())
    packet.Slice(position + DigestLength).CopyTo(joined.AsSpan(position))
    HMACSHA256.HashData(key, joined)

let private hasValidClientDigest (c1: byte[]) (layout: DigestLayout) =
    let span = ReadOnlySpan c1
    let position = digestPosition span layout
    let expected = digestExcluding span position flashPlayerKey
    span.Slice(position, DigestLength).SequenceEqual(ReadOnlySpan expected)

/// Detects which handshake the client is using. None means a simple handshake.
let detectComplexLayout (c1: byte[]) =
    if c1.Length <> PacketSize then
        invalidArg (nameof c1) "C1 must be 1536 bytes."

    [ OffsetAt772; OffsetAt8 ] |> List.tryFind (hasValidClientDigest c1)

let private writeUptime (packet: Span<byte>) =
    Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(packet, uint32 Environment.TickCount)

/// Builds S0 + S1 + S2 for the given C1.
let createResponse (c1: byte[]) : byte[] =
    let response = Array.zeroCreate<byte> (1 + 2 * PacketSize)
    response[0] <- 3uy // RTMP version (plain, unencrypted)

    let s1 = response.AsSpan(1, PacketSize)
    let s2 = response.AsSpan(1 + PacketSize, PacketSize)
    RandomNumberGenerator.Fill(s1.Slice 8)

    match detectComplexLayout c1 with
    | Some layout ->
        writeUptime s1
        // A non-zero server version tells Flash Player 9+ style clients that the server speaks the complex handshake.
        s1[4] <- 4uy
        s1[5] <- 5uy
        s1[6] <- 0uy
        s1[7] <- 1uy

        let s1ReadOnly = ReadOnlySpan(response, 1, PacketSize)
        let s1Position = digestPosition s1ReadOnly layout
        let s1Digest = digestExcluding s1ReadOnly s1Position mediaServerTextKey
        s1Digest.CopyTo(s1.Slice s1Position)

        // S2 proves knowledge of the client's digest: key = HMAC(server key, C1 digest), signed over S2.
        RandomNumberGenerator.Fill s2
        let c1Position = digestPosition (ReadOnlySpan c1) layout
        let s2Key = HMACSHA256.HashData(mediaServerKey, ReadOnlySpan(c1, c1Position, DigestLength))
        let s2Digest = HMACSHA256.HashData(s2Key, ReadOnlySpan(response, 1 + PacketSize, PacketSize - DigestLength))
        s2Digest.CopyTo(s2.Slice(PacketSize - DigestLength))
    | None ->
        writeUptime s1
        // Bytes 4-7 of S1 stay zero for the simple handshake; S2 echoes C1.
        c1.CopyTo s2

    response
