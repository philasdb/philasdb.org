/// Turns a live H.264/AAC stream into HLS: MPEG-TS segments cut on keyframes plus a sliding-window playlist.
module PSDB.LiveStream.Hls.Segmenter

open System
open System.Collections.Generic
open System.Globalization
open System.IO
open System.Text
open PSDB.LiveStream.Bytes
open PSDB.LiveStream.Media.Flv
open PSDB.LiveStream.Hls.MpegTs

type HlsOptions =
    { /// A segment is cut at the first keyframe after this much media.
      MinSegmentMs: int
      /// Segments listed in the playlist.
      PlaylistLength: int
      /// Segments kept on disk after leaving the playlist, for players still downloading them.
      RetainedSegments: int
      /// Cuts a segment regardless of keyframes past this size, bounding memory if keyframes stop.
      MaxSegmentBytes: int }

let defaultOptions =
    { MinSegmentMs = 2000
      PlaylistLength = 30
      RetainedSegments = 5
      MaxSegmentBytes = 64 * 1024 * 1024 }

[<Literal>]
let PlaylistFileName = "output.m3u8"

type private Segment =
    { Sequence: int
      FileName: string
      DurationMs: int64 }

/// Writes a file so that readers see either the old or the new version, never a partial one.
let private writeAtomically (path: string) (data: ReadOnlySpan<byte>) =
    let temporary = path + ".tmp"

    do
        use file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None)
        file.Write data

    File.Move(temporary, path, true)

let private formatSeconds (ms: int64) =
    (float ms / 1000.0).ToString("0.000", CultureInfo.InvariantCulture)

/// Builds the media playlist text.
let renderPlaylist (segments: (int * string * int64) list) (ended: bool) =
    let builder = StringBuilder()
    let line (s: string) = builder.Append(s).Append('\n') |> ignore
    let target = segments |> List.fold (fun acc (_, _, ms) -> max acc (int (Math.Ceiling(float ms / 1000.0)))) 1
    let firstSequence = segments |> List.tryHead |> Option.map (fun (seq, _, _) -> seq) |> Option.defaultValue 0
    line "#EXTM3U"
    line "#EXT-X-VERSION:3"
    line $"#EXT-X-TARGETDURATION:{target}"
    line $"#EXT-X-MEDIA-SEQUENCE:{firstSequence}"
    line "#EXT-X-INDEPENDENT-SEGMENTS"

    for _, name, ms in segments do
        line $"#EXTINF:{formatSeconds ms},"
        line name

    if ended then
        line "#EXT-X-ENDLIST"

    builder.ToString()

/// HLS output for one publishing session, written into its own directory.
type HlsWriter(directory: string, options: HlsOptions, onFirstSegment: unit -> unit) =
    // Unique per session so players and caches never mix segments from different streams.
    let sessionPrefix = Convert.ToHexStringLower(Security.Cryptography.RandomNumberGenerator.GetBytes 4)
    let muxer = TsMuxer()
    let segmentData = ByteWriter(1024 * 1024)
    let frame = ByteWriter(256 * 1024)
    let playlist = Queue<Segment>()
    let retired = Queue<Segment>()
    let mutable avc: AvcConfig option = None
    let mutable aac: AacConfig option = None
    let mutable nextSequence = 0
    let mutable segmentStart: int64 voption = ValueNone
    let mutable lastTimestamp = 0L
    let mutable firstSegmentWritten = false
    // Guards against a replaced session writing into the folder its successor now owns.
    let gate = obj ()
    let mutable abandoned = false

    let tracks () =
        { HasVideo = avc.IsSome
          HasAudio = aac.IsSome }

    let writePlaylist ended =
        let entries = [ for s in playlist -> s.Sequence, s.FileName, s.DurationMs ]
        writeAtomically (Path.Combine(directory, PlaylistFileName)) (ReadOnlySpan(Encoding.UTF8.GetBytes(renderPlaylist entries ended)))

    let finishSegment (endTimestamp: int64) =
        match segmentStart with
        | ValueSome start when segmentData.Length > 0 ->
            let segment =
                { Sequence = nextSequence
                  FileName = $"{sessionPrefix}-{nextSequence}.ts"
                  DurationMs = max 1L (endTimestamp - start) }

            writeAtomically (Path.Combine(directory, segment.FileName)) (segmentData.AsSpan())
            nextSequence <- nextSequence + 1
            segmentData.Reset()
            segmentStart <- ValueNone
            playlist.Enqueue segment

            while playlist.Count > options.PlaylistLength do
                retired.Enqueue(playlist.Dequeue())

            while retired.Count > options.RetainedSegments do
                let old = retired.Dequeue()

                try
                    File.Delete(Path.Combine(directory, old.FileName))
                with :? IOException ->
                    ()

            writePlaylist false

            if not firstSegmentWritten then
                firstSegmentWritten <- true
                onFirstSegment ()
        | _ -> segmentStart <- ValueNone

    let startSegment (timestamp: int64) =
        segmentStart <- ValueSome timestamp
        muxer.WriteProgramTables(segmentData, tracks ())

    /// Starts a new segment when the current one is long enough (cutting only where cut is allowed).
    let prepareSegment (timestamp: int64) (canCut: bool) =
        match segmentStart with
        | ValueNone -> if canCut then startSegment timestamp
        | ValueSome start ->
            let longEnough = timestamp - start >= int64 options.MinSegmentMs

            if (canCut && longEnough) || segmentData.Length > options.MaxSegmentBytes then
                finishSegment timestamp
                startSegment timestamp

    let onVideo (timestamp: uint32) (packet: VideoPacket) =
        match packet, avc with
        | AvcSequenceHeader config, _ -> avc <- Some config
        | AvcFrame(keyframe, compositionTime, data), Some config ->
            let ts = int64 timestamp
            lastTimestamp <- ts
            prepareSegment ts keyframe

            // Before the first keyframe there is nothing a player could decode.
            if segmentStart.IsSome then
                frame.Reset()
                writeAnnexB frame config keyframe data
                let dts = ts * 90L
                let pts = (ts + int64 compositionTime) * 90L
                muxer.WriteVideo(segmentData, dts, pts, keyframe, frame)
        | _ -> ()

    let onAudio (timestamp: uint32) (packet: AudioPacket) =
        match packet, aac with
        | AacSequenceHeader config, _ -> aac <- Some config
        | AacFrame data, Some config ->
            let ts = int64 timestamp
            lastTimestamp <- max lastTimestamp ts
            // With video, segments are cut on video keyframes; audio-only streams cut on any frame.
            if avc.IsNone then
                prepareSegment ts true

            if segmentStart.IsSome then
                frame.Reset()
                writeAdts frame config data
                muxer.WriteAudio(segmentData, ts * 90L, avc.IsNone, frame)
        | _ -> ()

    member _.Directory = directory

    member _.OnVideo(timestamp: uint32, packet: VideoPacket) =
        lock gate (fun () -> if not abandoned then onVideo timestamp packet)

    member _.OnAudio(timestamp: uint32, packet: AudioPacket) =
        lock gate (fun () -> if not abandoned then onAudio timestamp packet)

    /// Flushes the last segment and marks the playlist as ended.
    member _.Finish() =
        lock gate (fun () ->
            if not abandoned then
                abandoned <- true
                finishSegment lastTimestamp

                if firstSegmentWritten then
                    writePlaylist true)

    /// Stops all further writes without touching the output (another session is taking it over).
    /// Waits for a write in progress to complete.
    member _.Abandon() = lock gate (fun () -> abandoned <- true)
