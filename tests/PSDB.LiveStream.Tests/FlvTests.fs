module PSDB.LiveStream.Tests.FlvTests

open System
open Xunit
open PSDB.LiveStream.Bytes
open PSDB.LiveStream.Media.Flv

let private sps = [| 0x67uy; 0x42uy; 0xC0uy; 0x1Euy; 0xAAuy |]
let private pps = [| 0x68uy; 0xCEuy; 0x3Cuy; 0x80uy |]

let private avcSequenceHeader =
    [| 0x17uy; 0x00uy; 0uy; 0uy; 0uy // keyframe, AVC, sequence header, cts 0
       0x01uy; 0x42uy; 0xC0uy; 0x1Euy; 0xFFuy // version, profile, compat, level, 4-byte NALU lengths
       0xE1uy; 0x00uy; byte sps.Length; yield! sps
       0x01uy; 0x00uy; byte pps.Length; yield! pps |]

[<Fact>]
let ``parses an AVC sequence header`` () =
    match parseVideo avcSequenceHeader with
    | AvcSequenceHeader config ->
        Assert.Equal(4, config.NaluLengthSize)
        Assert.Equal<byte[] list>([ sps ], config.Sps)
        Assert.Equal<byte[] list>([ pps ], config.Pps)
    | other -> failwith $"Unexpected {other}"

[<Fact>]
let ``parses AVC frames with negative and positive composition times`` () =
    let frame (first: byte) (cts: byte[]) = [| first; 0x01uy; yield! cts; 0uy; 0uy; 0uy; 1uy; 0x65uy |]

    match parseVideo (frame 0x17uy [| 0uy; 0uy; 66uy |]) with
    | AvcFrame(keyframe, cts, data) ->
        Assert.True keyframe
        Assert.Equal(66, cts)
        Assert.Equal(5, data.Count)
    | other -> failwith $"Unexpected {other}"

    match parseVideo (frame 0x27uy [| 0xFFuy; 0xFFuy; 0xDEuy |]) with
    | AvcFrame(keyframe, cts, _) ->
        Assert.False keyframe
        Assert.Equal(-34, cts)
    | other -> failwith $"Unexpected {other}"

[<Fact>]
let ``reports unsupported video instead of failing`` () =
    Assert.True(
        match parseVideo [| 0x12uy; 0uy |] with
        | UnsupportedVideo _ -> true
        | _ -> false
    ) // Sorenson H.263

    Assert.True(
        match parseVideo [| 0x90uy; yield! "hvc1"B |] with
        | UnsupportedVideo _ -> true
        | _ -> false
    ) // Enhanced RTMP HEVC

[<Fact>]
let ``converts length-prefixed NAL units to Annex B with AUD and parameter sets on keyframes`` () =
    let config =
        { NaluLengthSize = 4
          Sps = [ sps ]
          Pps = [ pps ] }

    let idr = [| 0x65uy; 1uy; 2uy; 3uy |]
    let sei = [| 0x06uy; 9uy |]
    let aud = [| 0x09uy; 0xF0uy |] // already-present delimiter should be dropped
    let lengthPrefixed (nalu: byte[]) = [| 0uy; 0uy; 0uy; byte nalu.Length; yield! nalu |]
    let input = Array.concat [ lengthPrefixed aud; lengthPrefixed sei; lengthPrefixed idr ]
    let w = ByteWriter()
    writeAnnexB w config true (ArraySegment input)
    let start = [| 0uy; 0uy; 0uy; 1uy |]
    let expected = Array.concat [ start; aud; start; sps; start; pps; start; sei; start; idr ]
    Assert.Equal<byte[]>(expected, w.ToArray())

    let nonKey = ByteWriter()
    writeAnnexB nonKey { config with NaluLengthSize = 2 } false (ArraySegment [| 0uy; 2uy; 0x41uy; 7uy |])
    Assert.Equal<byte[]>(Array.concat [ start; aud; start; [| 0x41uy; 7uy |] ], nonKey.ToArray())

[<Fact>]
let ``rejects NAL lengths that run past the frame`` () =
    let config =
        { NaluLengthSize = 4
          Sps = []
          Pps = [] }

    match Record.Exception(fun () -> writeAnnexB (ByteWriter()) config false (ArraySegment [| 0uy; 0uy; 1uy; 0uy; 0x41uy |])) with
    | ProtocolError _ -> ()
    | ex -> failwith $"Expected ProtocolError, got {ex}"

[<Fact>]
let ``parses AAC config and writes valid ADTS headers`` () =
    // AAC-LC, 48 kHz (index 3), stereo: 00010 0011 0010 000
    match parseAudio [| 0xAFuy; 0x00uy; 0x11uy; 0x90uy |] with
    | AacSequenceHeader config ->
        Assert.Equal(2, config.ObjectType)
        Assert.Equal(3, config.SampleRateIndex)
        Assert.Equal(2, config.ChannelConfiguration)

        let frame = Array.create 300 0xAAuy
        let w = ByteWriter()
        writeAdts w config (ArraySegment frame)
        let h = w.ToArray()
        Assert.Equal(307, h.Length)
        Assert.Equal(0xFFuy, h[0])
        Assert.Equal(0xF1uy, h[1]) // MPEG-4, no CRC
        Assert.Equal(1, int h[2] >>> 6) // profile = object type - 1
        Assert.Equal(3, (int h[2] >>> 2) &&& 0x0F) // sample rate index
        Assert.Equal(2, ((int h[2] &&& 1) <<< 2) ||| (int h[3] >>> 6)) // channels
        let length = ((int h[3] &&& 0x03) <<< 11) ||| (int h[4] <<< 3) ||| (int h[5] >>> 5)
        Assert.Equal(307, length)
    | other -> failwith $"Unexpected {other}"

    match parseAudio [| 0xAFuy; 0x01uy; 1uy; 2uy |] with
    | AacFrame data -> Assert.Equal(2, data.Count)
    | other -> failwith $"Unexpected {other}"

    Assert.True(
        match parseAudio [| 0x2Fuy; 0uy |] with
        | UnsupportedAudio _ -> true
        | _ -> false
    ) // MP3
