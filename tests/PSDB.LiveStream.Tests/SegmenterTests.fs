module PSDB.LiveStream.Tests.SegmenterTests

open System
open System.IO
open Xunit
open PSDB.LiveStream.Media.Flv
open PSDB.LiveStream.Hls.Segmenter

let private avc =
    { NaluLengthSize = 4
      Sps = [ [| 0x67uy; 0x42uy |] ]
      Pps = [ [| 0x68uy; 0xCEuy |] ] }

let private aac =
    { ObjectType = 2
      SampleRateIndex = 3
      ChannelConfiguration = 2 }

let private nalu (keyframe: bool) =
    ArraySegment [| 0uy; 0uy; 0uy; 2uy; (if keyframe then 0x65uy else 0x41uy); 0uy |]

type private TempDirectory() =
    let path = Path.Combine(Path.GetTempPath(), $"hls-test-{Guid.NewGuid():N}")
    do Directory.CreateDirectory path |> ignore
    member _.Path = path

    interface IDisposable with
        member _.Dispose() = Directory.Delete(path, true)

let private options =
    { defaultOptions with
        PlaylistLength = 3
        RetainedSegments = 1 }

/// Feeds 30 fps video with a keyframe every `gopFrames` frames, plus ~43 audio frames per second.
let private feed (writer: HlsWriter) (seconds: int) (gopFrames: int) =
    writer.OnVideo(0u, AvcSequenceHeader avc)
    writer.OnAudio(0u, AacSequenceHeader aac)

    for frame in 0 .. seconds * 30 - 1 do
        let ts = uint32 (frame * 1000 / 30)
        writer.OnVideo(ts, AvcFrame((frame % gopFrames = 0), 0, nalu (frame % gopFrames = 0)))

        if frame % 3 = 0 then
            writer.OnAudio(ts, AacFrame(ArraySegment(Array.zeroCreate 200)))

let private playlistLines (dir: string) =
    File.ReadAllLines(Path.Combine(dir, PlaylistFileName)) |> List.ofArray

[<Fact>]
let ``cuts segments on keyframes after the minimum length and keeps a sliding window`` () =
    use temp = new TempDirectory()
    let mutable firstSegments = 0
    let writer = HlsWriter(temp.Path, options, fun () -> firstSegments <- firstSegments + 1)
    feed writer 12 60 // keyframe every 2 s -> 6 segments over 12 s (the last is flushed on Finish)

    let lines = playlistLines temp.Path
    let durations = lines |> List.filter _.StartsWith("#EXTINF") |> List.map (fun l -> l.Substring(8).TrimEnd(','))
    Assert.Equal<string list>([ "2.000"; "2.000"; "2.000" ], durations)
    Assert.Contains("#EXT-X-MEDIA-SEQUENCE:2", lines)
    Assert.DoesNotContain("#EXT-X-ENDLIST", lines)
    Assert.Equal(1, firstSegments)

    writer.Finish()
    let finished = playlistLines temp.Path
    Assert.Equal("#EXT-X-ENDLIST", List.last finished)
    Assert.Contains("#EXT-X-MEDIA-SEQUENCE:3", finished)

    // 3 in the playlist + 1 retained; older segments are deleted.
    let files = Directory.GetFiles(temp.Path, "*.ts")
    Assert.Equal(4, files.Length)
    Assert.Empty(Directory.GetFiles(temp.Path, "*.tmp"))

    // Every listed segment exists.
    for name in finished |> List.filter (fun l -> l.EndsWith ".ts") do
        Assert.True(File.Exists(Path.Combine(temp.Path, name)), name)

[<Fact>]
let ``waits for longer GOPs instead of cutting mid-GOP`` () =
    use temp = new TempDirectory()
    let writer = HlsWriter(temp.Path, defaultOptions, ignore)
    feed writer 10 150 // keyframe every 5 s
    writer.Finish()

    let durations =
        playlistLines temp.Path |> List.filter _.StartsWith("#EXTINF") |> List.map (fun l -> l.Substring(8).TrimEnd(','))

    Assert.Equal("5.000", durations.Head)
    Assert.Contains("#EXT-X-TARGETDURATION:5", playlistLines temp.Path)

[<Fact>]
let ``drops frames before the first keyframe and reports live only once media is written`` () =
    use temp = new TempDirectory()
    let mutable live = false
    let writer = HlsWriter(temp.Path, defaultOptions, fun () -> live <- true)
    writer.OnVideo(0u, AvcSequenceHeader avc)

    for i in 0..100 do
        writer.OnVideo(uint32 (i * 33), AvcFrame(false, 0, nalu false))

    writer.Finish()
    Assert.False live
    Assert.Empty(Directory.GetFiles(temp.Path))

[<Fact>]
let ``audio-only streams are segmented by time`` () =
    use temp = new TempDirectory()
    let writer = HlsWriter(temp.Path, defaultOptions, ignore)
    writer.OnAudio(0u, AacSequenceHeader aac)

    for i in 0..300 do
        writer.OnAudio(uint32 (i * 21), AacFrame(ArraySegment(Array.zeroCreate 100)))

    writer.Finish()
    let segments = Directory.GetFiles(temp.Path, "*.ts")
    Assert.Equal(4, segments.Length) // 6.3 s of audio at 2 s minimum

[<Fact>]
let ``renders a playlist`` () =
    let text = renderPlaylist [ 7, "a-7.ts", 2002L; 8, "a-8.ts", 1999L ] true
    let expected =
        String.concat
            "\n"
            [ "#EXTM3U"
              "#EXT-X-VERSION:3"
              "#EXT-X-TARGETDURATION:3"
              "#EXT-X-MEDIA-SEQUENCE:7"
              "#EXT-X-INDEPENDENT-SEGMENTS"
              "#EXTINF:2.002,"
              "a-7.ts"
              "#EXTINF:1.999,"
              "a-8.ts"
              "#EXT-X-ENDLIST"
              "" ]

    Assert.Equal(expected, text)
