/// Minimal MPEG-TS muxer (ISO/IEC 13818-1) for one H.264 and/or one AAC elementary stream, as used by HLS.
module PSDB.LiveStream.Hls.MpegTs

open System
open PSDB.LiveStream.Bytes

[<Literal>]
let PacketSize = 188

[<Literal>]
let private PatPid = 0x0000

[<Literal>]
let PmtPid = 0x1000

[<Literal>]
let VideoPid = 0x0100

[<Literal>]
let AudioPid = 0x0101

[<Literal>]
let private StreamTypeH264 = 0x1Buy

[<Literal>]
let private StreamTypeAdtsAac = 0x0Fuy

/// CRC-32/MPEG-2 used by PSI sections.
let private crcTable =
    Array.init 256 (fun i ->
        let mutable crc = uint32 i <<< 24

        for _ in 0..7 do
            crc <- if crc &&& 0x80000000u <> 0u then (crc <<< 1) ^^^ 0x04C11DB7u else crc <<< 1

        crc)

let crc32 (data: ReadOnlySpan<byte>) =
    let mutable crc = 0xFFFFFFFFu

    for b in data do
        crc <- (crc <<< 8) ^^^ crcTable[int ((crc >>> 24) ^^^ uint32 b)]

    crc

/// 90 kHz clock values are 33 bits.
let private wrap33 (value: int64) = value &&& 0x1FFFFFFFFL

let private writePts (w: ByteWriter) (prefix: int) (value: int64) =
    let v = wrap33 value
    w.U8(byte ((prefix <<< 4) ||| (int ((v >>> 30) &&& 0x07L) <<< 1) ||| 1))
    w.U8(byte (v >>> 22))
    w.U8(byte ((int ((v >>> 15) &&& 0x7FL) <<< 1) ||| 1))
    w.U8(byte (v >>> 7))
    w.U8(byte ((int (v &&& 0x7FL) <<< 1) ||| 1))

type Tracks = { HasVideo: bool; HasAudio: bool }

/// Writes TS packets for one program. Continuity counters carry across segments.
type TsMuxer() =
    let continuity = Collections.Generic.Dictionary<int, int>()
    let pes = ByteWriter(64 * 1024)

    let nextContinuity pid =
        let value =
            match continuity.TryGetValue pid with
            | true, v -> v
            | _ -> 0

        continuity[pid] <- (value + 1) &&& 0x0F
        value

    let writePacketHeader (w: ByteWriter) (pid: int) (payloadStart: bool) (adaptationField: bool) =
        w.U8 0x47uy
        w.U8(byte ((if payloadStart then 0x40 else 0) ||| (pid >>> 8)))
        w.U8(byte pid)
        w.U8(byte ((if adaptationField then 0x30 else 0x10) ||| nextContinuity pid))

    /// A PSI section (PAT/PMT) in a single packet: pointer field, section, CRC, 0xFF stuffing.
    let writeSection (w: ByteWriter) (pid: int) (section: ByteWriter) =
        writePacketHeader w pid true false
        let start = w.Length
        w.U8 0uy // pointer field
        w.Bytes(section.AsSpan())
        w.U32(crc32 (section.AsSpan()))
        w.Advance(PacketSize - 4 - (w.Length - start)).Fill 0xFFuy

    member _.WriteProgramTables(w: ByteWriter, tracks: Tracks) =
        let pat = ByteWriter(32)
        pat.U8 0x00uy // table id: program association
        pat.U16(0xB000 ||| 13) // section syntax, length
        pat.U16 1 // transport stream id
        pat.U8 0xC1uy // version 0, current
        pat.U16 0 // section number, last section number
        pat.U16 1 // program number
        pat.U16(0xE000 ||| PmtPid)
        writeSection w PatPid pat

        let streams =
            [ if tracks.HasVideo then (StreamTypeH264, VideoPid)
              if tracks.HasAudio then (StreamTypeAdtsAac, AudioPid) ]

        let pcrPid = if tracks.HasVideo then VideoPid else AudioPid
        let pmt = ByteWriter(64)
        pmt.U8 0x02uy // table id: program map
        pmt.U16(0xB000 ||| (13 + 5 * streams.Length))
        pmt.U16 1 // program number
        pmt.U8 0xC1uy
        pmt.U16 0
        pmt.U16(0xE000 ||| pcrPid)
        pmt.U16 0xF000 // no program descriptors

        for streamType, pid in streams do
            pmt.U8 streamType
            pmt.U16(0xE000 ||| pid)
            pmt.U16 0xF000 // no stream descriptors

        writeSection w PmtPid pmt

    /// Packetizes one PES packet. pcr adds a program clock reference to the first packet.
    member private _.WritePes
        (w: ByteWriter, pid: int, streamId: byte, pts: int64, dts: int64 voption, pcr: int64 voption, randomAccess: bool, payload: ByteWriter)
        =
        pes.Reset()
        pes.Bytes [| 0uy; 0uy; 1uy; streamId |]
        let headerDataLength = if dts.IsSome then 10 else 5
        let pesLength = 3 + headerDataLength + payload.Length
        // 0 means "unbounded", which is only allowed for video.
        pes.U16(if pesLength > 0xFFFF then 0 else pesLength)
        pes.U8 0x80uy // marker bits, no scrambling

        match dts with
        | ValueSome d ->
            pes.U8 0xC0uy
            pes.U8(byte headerDataLength)
            writePts pes 3 pts
            writePts pes 1 d
        | ValueNone ->
            pes.U8 0x80uy
            pes.U8(byte headerDataLength)
            writePts pes 2 pts

        pes.Bytes(payload.AsSpan())

        let data = pes.AsSpan()
        let mutable offset = 0
        let mutable first = true

        while offset < data.Length do
            // Adaptation field contents (after its length byte) for this packet.
            let flagsAndPcr = if first && (pcr.IsSome || randomAccess) then (if pcr.IsSome then 7 else 1) else 0
            let remaining = data.Length - offset
            let capacityWithoutStuffing = 184 - (if flagsAndPcr > 0 then 1 + flagsAndPcr else 0)

            // Short final packets are padded with adaptation-field stuffing.
            let adaptationLength =
                if remaining >= capacityWithoutStuffing then
                    (if flagsAndPcr > 0 then 1 + flagsAndPcr else 0)
                else
                    184 - remaining

            let payloadCount = 184 - adaptationLength
            writePacketHeader w pid first (adaptationLength > 0)

            if adaptationLength > 0 then
                w.U8(byte (adaptationLength - 1))

                if adaptationLength > 1 then
                    let mutable flags = 0uy

                    if first && randomAccess then
                        flags <- flags ||| 0x40uy

                    if first && pcr.IsSome then
                        flags <- flags ||| 0x10uy

                    w.U8 flags
                    let mutable written = 1

                    match pcr with
                    | ValueSome value when first ->
                        let b = wrap33 value
                        w.U8(byte (b >>> 25))
                        w.U8(byte (b >>> 17))
                        w.U8(byte (b >>> 9))
                        w.U8(byte (b >>> 1))
                        w.U8(byte (((b &&& 1L) <<< 7) ||| 0x7EL))
                        w.U8 0uy
                        written <- written + 6
                    | _ -> ()

                    w.Advance(adaptationLength - 1 - written).Fill 0xFFuy

            w.Bytes(data.Slice(offset, payloadCount))
            offset <- offset + payloadCount
            first <- false

    /// Writes one H.264 access unit (Annex B). Timestamps are in the 90 kHz clock.
    member m.WriteVideo(w: ByteWriter, dts: int64, pts: int64, keyframe: bool, accessUnit: ByteWriter) =
        let dtsField = if pts <> dts then ValueSome dts else ValueNone
        m.WritePes(w, VideoPid, 0xE0uy, pts, dtsField, ValueSome dts, keyframe, accessUnit)

    /// Writes ADTS AAC frame(s). The PCR rides on audio only when there is no video track.
    member m.WriteAudio(w: ByteWriter, pts: int64, carriesPcr: bool, adts: ByteWriter) =
        m.WritePes(w, AudioPid, 0xC0uy, pts, ValueNone, (if carriesPcr then ValueSome pts else ValueNone), carriesPcr, adts)
