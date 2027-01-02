/// Parsing of the FLV-style audio/video payloads carried in RTMP audio (8) and video (9) messages.
/// Supported: H.264 (AVC) video and AAC audio, which is what OBS and most encoders send by default and what
/// HLS players support in MPEG-TS.
module PSDB.LiveStream.Media.Flv

open System
open PSDB.LiveStream.Bytes

type AvcConfig =
    { NaluLengthSize: int
      Sps: byte[] list
      Pps: byte[] list }

type AacConfig =
    { /// MPEG-4 audio object type (2 = AAC-LC).
      ObjectType: int
      SampleRateIndex: int
      ChannelConfiguration: int }

type VideoPacket =
    | AvcSequenceHeader of AvcConfig
    | AvcFrame of keyframe: bool * compositionTimeMs: int * data: ArraySegment<byte>
    | AvcEndOfSequence
    | UnsupportedVideo of reason: string

type AudioPacket =
    | AacSequenceHeader of AacConfig
    | AacFrame of ArraySegment<byte>
    | UnsupportedAudio of reason: string

/// Parses an AVCDecoderConfigurationRecord (ISO/IEC 14496-15 5.2.4.1).
let parseAvcConfig (r: ByteReader) =
    if r.U8() <> 1uy then
        protocolError "Unsupported AVCDecoderConfigurationRecord version"

    r.Skip 3 // profile, compatibility, level
    let naluLengthSize = (int (r.U8()) &&& 0x03) + 1
    let spsCount = int (r.U8()) &&& 0x1F
    let sps = List.init spsCount (fun _ -> r.Copy(r.U16()))
    let ppsCount = int (r.U8())
    let pps = List.init ppsCount (fun _ -> r.Copy(r.U16()))

    { NaluLengthSize = naluLengthSize
      Sps = sps
      Pps = pps }

let parseVideo (payload: byte[]) : VideoPacket =
    let r = ByteReader payload
    let first = r.U8()

    if first &&& 0x80uy <> 0uy then
        // Enhanced RTMP (HEVC/AV1/VP9 signalled by FourCC) isn't supported.
        UnsupportedVideo "Enhanced RTMP video"
    else
        let frameType = int first >>> 4
        let codecId = int first &&& 0x0F

        match codecId, frameType with
        | 7, 5 -> UnsupportedVideo "Video info/command frame"
        | 7, _ ->
            let packetType = r.U8()
            let compositionTime = r.S24()

            match packetType with
            | 0uy -> AvcSequenceHeader(parseAvcConfig r)
            | 1uy -> AvcFrame((frameType = 1), compositionTime, r.Rest())
            | 2uy -> AvcEndOfSequence
            | other -> UnsupportedVideo $"AVC packet type {other}"
        | codec, _ -> UnsupportedVideo $"Video codec id {codec} (only H.264 is supported)"

/// Parses an AudioSpecificConfig (ISO/IEC 14496-3 1.6.2.1).
let parseAacConfig (data: ArraySegment<byte>) =
    if data.Count < 2 then
        protocolError "AudioSpecificConfig is too short"

    let b0 = int data[0]
    let b1 = int data[1]
    let objectType = b0 >>> 3
    let sampleRateIndex = ((b0 &&& 0x07) <<< 1) ||| (b1 >>> 7)
    let channels = (b1 >>> 3) &&& 0x0F

    if objectType = 31 || sampleRateIndex = 15 then
        protocolError "Escaped AAC object types and explicit sample rates are not supported"

    { ObjectType = objectType
      SampleRateIndex = sampleRateIndex
      ChannelConfiguration = channels }

let parseAudio (payload: byte[]) : AudioPacket =
    let r = ByteReader payload
    let soundFormat = int (r.U8()) >>> 4

    if soundFormat <> 10 then
        UnsupportedAudio $"Audio format {soundFormat} (only AAC is supported)"
    else
        match r.U8() with
        | 0uy -> AacSequenceHeader(parseAacConfig (r.Rest()))
        | 1uy -> AacFrame(r.Rest())
        | other -> UnsupportedAudio $"AAC packet type {other}"

/// Converts length-prefixed NAL units (as carried in FLV/MP4) to an Annex B byte stream for MPEG-TS,
/// prefixed with an access unit delimiter and, on keyframes, the SPS/PPS.
let writeAnnexB (w: ByteWriter) (config: AvcConfig) (keyframe: bool) (data: ArraySegment<byte>) =
    let startCode = ReadOnlySpan [| 0uy; 0uy; 0uy; 1uy |]
    w.Bytes startCode
    w.Bytes [| 0x09uy; 0xF0uy |] // access unit delimiter, any slice type

    if keyframe then
        for parameterSet in config.Sps @ config.Pps do
            w.Bytes startCode
            w.Bytes parameterSet

    let r = ByteReader data

    while r.Remaining > 0 do
        let length =
            match config.NaluLengthSize with
            | 1 -> int (r.U8())
            | 2 -> r.U16()
            | 3 -> r.U24()
            | _ -> int (r.U32())

        if length < 0 || length > r.Remaining then
            protocolError "NAL unit length exceeds the frame"

        let nalu = r.Segment length

        // Skip delimiters already present in the stream (one is written above).
        if nalu.Count > 0 && (int nalu[0] &&& 0x1F) <> 9 then
            w.Bytes startCode
            w.Bytes nalu

/// Writes a 7-byte ADTS header followed by the raw AAC frame.
let writeAdts (w: ByteWriter) (config: AacConfig) (frame: ArraySegment<byte>) =
    let frameLength = frame.Count + 7

    if frameLength > 0x1FFF then
        protocolError "AAC frame is too large for ADTS"

    // ADTS can only signal the four original AAC profiles; SBR/PS (HE-AAC) decode as AAC-LC with implicit signalling.
    let profile = if config.ObjectType >= 1 && config.ObjectType <= 4 then config.ObjectType - 1 else 1
    let channels = config.ChannelConfiguration
    w.U8 0xFFuy
    w.U8 0xF1uy // MPEG-4, layer 0, no CRC
    w.U8(byte ((profile <<< 6) ||| (config.SampleRateIndex <<< 2) ||| (channels >>> 2)))
    w.U8(byte (((channels &&& 0x03) <<< 6) ||| (frameLength >>> 11)))
    w.U8(byte (frameLength >>> 3))
    w.U8(byte (((frameLength &&& 0x07) <<< 5) ||| 0x1F))
    w.U8 0xFCuy // buffer fullness 0x7FF (VBR), 1 raw data block
    w.Bytes frame
