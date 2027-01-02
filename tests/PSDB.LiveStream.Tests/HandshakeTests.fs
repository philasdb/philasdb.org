module PSDB.LiveStream.Tests.HandshakeTests

open System
open System.Security.Cryptography
open System.Text
open Xunit
open PSDB.LiveStream.Rtmp.Handshake

// Client-side verification, written independently from the server code, following librtmp/ffmpeg.
let private flashPlayerKey = Encoding.ASCII.GetBytes "Genuine Adobe Flash Player 001"
let private mediaServerText = Encoding.ASCII.GetBytes "Genuine Adobe Flash Media Server 001"

let private mediaServerFull =
    Array.append
        mediaServerText
        (Convert.FromHexString "F0EEC24A8068BEE82E00D0D1029E7E576EEC5D2D29806FAB93B8E636CFEB31AE")

let private position (packet: byte[]) (baseOffset: int) =
    (int packet[baseOffset] + int packet[baseOffset + 1] + int packet[baseOffset + 2] + int packet[baseOffset + 3]) % 728
    + baseOffset
    + 4

let private hmacExcluding (packet: byte[]) (pos: int) (key: byte[]) =
    HMACSHA256.HashData(key, Array.append packet[.. pos - 1] packet[pos + 32 ..])

/// Builds a C1 the way a Flash Player 9 style client does.
let private complexC1 (baseOffset: int) =
    let c1 = RandomNumberGenerator.GetBytes PacketSize
    c1[4] <- 9uy // client version, non-zero
    let pos = position c1 baseOffset
    let digest = hmacExcluding c1 pos flashPlayerKey
    digest.CopyTo(c1, pos)
    c1, digest

[<Theory>]
[<InlineData(8)>]
[<InlineData(772)>]
let ``complex handshake answers with digests a client accepts`` (baseOffset: int) =
    let c1, clientDigest = complexC1 baseOffset
    let response = createResponse c1
    Assert.Equal(1 + 2 * PacketSize, response.Length)
    Assert.Equal(3uy, response[0])

    let s1 = response[1..PacketSize]
    let s2 = response[1 + PacketSize ..]
    Assert.NotEqual(0uy, s1[4]) // non-zero server version

    // S1 digest, keyed with the textual Flash Media Server key, at the same layout the client used.
    let s1Pos = position s1 baseOffset
    Assert.Equal<byte[]>(hmacExcluding s1 s1Pos mediaServerText, s1[s1Pos .. s1Pos + 31])

    // S2 signature: HMAC(HMAC(full server key, client digest), S2 without its last 32 bytes).
    let key = HMACSHA256.HashData(mediaServerFull, clientDigest)
    Assert.Equal<byte[]>(HMACSHA256.HashData(key, s2[.. PacketSize - 33]), s2[PacketSize - 32 ..])

[<Fact>]
let ``simple handshake echoes C1 in S2`` () =
    let c1 = Array.zeroCreate<byte> PacketSize
    RandomNumberGenerator.Fill(c1.AsSpan 8)
    Assert.Equal(None, detectComplexLayout c1)

    let response = createResponse c1
    Assert.Equal<byte[]>(c1, response[1 + PacketSize ..])
    Assert.Equal<byte[]>([| 0uy; 0uy; 0uy; 0uy |], response[5..8]) // S1 version bytes are zero

[<Fact>]
let ``detects both complex layouts`` () =
    Assert.Equal(Some OffsetAt8, detectComplexLayout (fst (complexC1 8)))
    Assert.Equal(Some OffsetAt772, detectComplexLayout (fst (complexC1 772)))
