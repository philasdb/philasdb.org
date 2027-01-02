module PSDB.LiveStream.Tests.MpegTsTests

open System
open System.Collections.Generic
open Xunit
open PSDB.LiveStream.Bytes
open PSDB.LiveStream.Hls.MpegTs

type private Packet =
    { Pid: int
      PayloadStart: bool
      Continuity: int
      AdaptationField: byte[]
      Payload: byte[] }

/// Independent TS packet parser for the assertions below.
let private parsePackets (data: byte[]) =
    Assert.Equal(0, data.Length % PacketSize)

    [ for offset in 0..PacketSize .. data.Length - 1 do
          let p = data[offset .. offset + PacketSize - 1]
          Assert.Equal(0x47uy, p[0])
          let pid = ((int p[1] &&& 0x1F) <<< 8) ||| int p[2]
          let control = (int p[3] >>> 4) &&& 0x3
          let mutable payloadOffset = 4
          let mutable adaptation = [||]

          if control &&& 0x2 <> 0 then
              let length = int p[4]
              adaptation <- p[5 .. 4 + length]
              payloadOffset <- 5 + length

          Assert.True(payloadOffset <= PacketSize, "adaptation field overruns the packet")

          { Pid = pid
            PayloadStart = p[1] &&& 0x40uy <> 0uy
            Continuity = int p[3] &&& 0x0F
            AdaptationField = adaptation
            Payload = if control &&& 0x1 <> 0 then p[payloadOffset..] else [||] } ]

/// Reassembles PES packets per PID.
let private reassemble (packets: Packet list) pid =
    let result = List<byte[]>()
    let current = List<byte>()

    for p in packets |> List.filter (fun p -> p.Pid = pid) do
        if p.PayloadStart && current.Count > 0 then
            result.Add(current.ToArray())
            current.Clear()

        current.AddRange p.Payload

    if current.Count > 0 then
        result.Add(current.ToArray())

    List.ofSeq result

let private decodeTimestamp (b: byte[]) (offset: int) =
    (int64 ((int b[offset] >>> 1) &&& 0x07) <<< 30)
    ||| (int64 b[offset + 1] <<< 22)
    ||| (int64 (int b[offset + 2] >>> 1) <<< 15)
    ||| (int64 b[offset + 3] <<< 7)
    ||| int64 (int b[offset + 4] >>> 1)

[<Fact>]
let ``crc32 matches the MPEG-2 check value`` () =
    Assert.Equal(0x0376E6E7u, crc32 (ReadOnlySpan "123456789"B))

[<Fact>]
let ``program tables are single packets with valid CRCs`` () =
    let w = ByteWriter()
    TsMuxer().WriteProgramTables(w, { HasVideo = true; HasAudio = true })
    let packets = parsePackets (w.ToArray())
    Assert.Equal<int list>([ 0x0000; PmtPid ], packets |> List.map _.Pid)

    for p in packets do
        Assert.True p.PayloadStart
        let sectionLength = ((int p.Payload[2] &&& 0x0F) <<< 8) ||| int p.Payload[3]
        let section = p.Payload[1 .. 3 + sectionLength] // after the pointer field, including the CRC
        Assert.Equal(0u, crc32 (ReadOnlySpan section)) // a section with its CRC appended checks to zero

    // PMT lists H.264 on the video PID and AAC on the audio PID.
    let pmt = packets[1].Payload
    Assert.Equal(0x1Buy, pmt[13])
    Assert.Equal(VideoPid, ((int pmt[14] &&& 0x1F) <<< 8) ||| int pmt[15])
    Assert.Equal(0x0Fuy, pmt[18])
    Assert.Equal(AudioPid, ((int pmt[19] &&& 0x1F) <<< 8) ||| int pmt[20])

[<Fact>]
let ``PES payloads survive packetization for every size around packet boundaries`` () =
    let muxer = TsMuxer()

    // Covers payloads that end exactly on, one short of, and one past packet boundaries, with and without PCR.
    for size in [ 1..400 ] @ [ 1000; 65_000; 70_000 ] do
        for keyframe in [ true; false ] do
            let w = ByteWriter()
            let accessUnit = ByteWriter()
            accessUnit.Bytes(Array.init size (fun i -> byte (i + size)))
            muxer.WriteVideo(w, 90_000L, 93_000L, keyframe, accessUnit)
            let packets = parsePackets (w.ToArray())
            let pes = reassemble packets VideoPid |> List.exactlyOne
            Assert.Equal<byte[]>([| 0uy; 0uy; 1uy; 0xE0uy |], pes[..3])
            let headerLength = int pes[8]
            Assert.Equal<byte[]>(accessUnit.ToArray(), pes[9 + headerLength ..])
            // PCR (and random access on keyframes) only in the first packet.
            Assert.True(packets.Head.AdaptationField.Length >= 7)
            Assert.Equal(keyframe, packets.Head.AdaptationField[0] &&& 0x40uy <> 0uy)
            Assert.True(packets.Head.AdaptationField[0] &&& 0x10uy <> 0uy)

[<Fact>]
let ``writes PTS and DTS when they differ`` () =
    let w = ByteWriter()
    let au = ByteWriter()
    au.Bytes [| 1uy; 2uy; 3uy |]
    TsMuxer().WriteVideo(w, 123_456_789L, 123_459_789L, false, au)
    let pes = reassemble (parsePackets (w.ToArray())) VideoPid |> List.exactlyOne
    Assert.Equal(0xC0uy, pes[7]) // PTS and DTS present
    Assert.Equal(123_459_789L, decodeTimestamp pes 9)
    Assert.Equal(123_456_789L, decodeTimestamp pes 14)

[<Fact>]
let ``audio PES has a length and only carries PCR when asked`` () =
    let w = ByteWriter()
    let adts = ByteWriter()
    adts.Bytes(Array.create 400 7uy)
    let muxer = TsMuxer()
    muxer.WriteAudio(w, 180_000L, false, adts)
    let packets = parsePackets (w.ToArray())
    let pes = reassemble packets AudioPid |> List.exactlyOne
    Assert.Equal(0xC0uy, pes[3])
    Assert.Equal(pes.Length - 6, (int pes[4] <<< 8) ||| int pes[5])
    Assert.Equal(0x80uy, pes[7]) // PTS only
    Assert.Equal(180_000L, decodeTimestamp pes 9)
    Assert.True(packets |> List.forall (fun p -> p.AdaptationField.Length = 0 || p.AdaptationField[0] &&& 0x10uy = 0uy))

[<Fact>]
let ``continuity counters increase per PID and wrap`` () =
    let w = ByteWriter()
    let muxer = TsMuxer()
    let au = ByteWriter()
    au.Bytes(Array.zeroCreate 1000)

    for i in 0..9 do
        muxer.WriteProgramTables(w, { HasVideo = true; HasAudio = false })
        muxer.WriteVideo(w, int64 i * 3000L, int64 i * 3000L, false, au)

    for _, packets in parsePackets (w.ToArray()) |> List.groupBy _.Pid do
        packets
        |> List.pairwise
        |> List.iter (fun (a, b) -> Assert.Equal((a.Continuity + 1) &&& 0x0F, b.Continuity))
