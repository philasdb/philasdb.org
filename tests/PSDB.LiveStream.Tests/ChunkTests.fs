module PSDB.LiveStream.Tests.ChunkTests

open System
open System.IO
open System.Threading
open Xunit
open PSDB.LiveStream.Bytes
open PSDB.LiveStream.Rtmp.Chunks

let private limits =
    { MaxMessageSize = 1024 * 1024
      MaxChunkStreams = 8 }

let private readerOver (bytes: byte[]) = ChunkReader(new MemoryStream(bytes), limits)

let private read (reader: ChunkReader) =
    reader.ReadMessageAsync(CancellationToken.None).GetAwaiter().GetResult()

let private payload (length: int) = Array.init length (fun i -> byte (i * 7))

/// Raw chunk builders, independent of ChunkWriter.
let private fmt0 (csid: int) (timestamp: int) (length: int) (typeId: byte) (streamId: int) =
    let w = ByteWriter()
    w.U8(byte csid)
    w.U24(min timestamp 0xFFFFFF)
    w.U24 length
    w.U8 typeId
    w.U32LE(uint32 streamId)
    if timestamp >= 0xFFFFFF then w.U32(uint32 timestamp)
    w.ToArray()

let private fmt1 (csid: int) (delta: int) (length: int) (typeId: byte) =
    let w = ByteWriter()
    w.U8(0x40uy ||| byte csid)
    w.U24 delta
    w.U24 length
    w.U8 typeId
    w.ToArray()

let private fmt2 (csid: int) (delta: int) =
    let w = ByteWriter()
    w.U8(0x80uy ||| byte csid)
    w.U24 delta
    w.ToArray()

let private fmt3 (csid: int) = [| 0xC0uy ||| byte csid |]

[<Fact>]
let ``round-trips messages through ChunkWriter at several chunk sizes`` () =
    for chunkSize in [ 1; 128; 1000; 4096; 70_000 ] do
        let output = new MemoryStream()
        let writer = ChunkWriter(output)
        writer.ChunkSize <- chunkSize

        let messages =
            [ for length in [ 0; 1; 127; 128; 129; 5000; 65_536 ] ->
                  { TypeId = 9uy
                    StreamId = 1
                    Timestamp = uint32 (length * 3)
                    Payload = payload length } ]

        for m in messages do
            writer.Write(6, m)

        writer.FlushAsync(CancellationToken.None).GetAwaiter().GetResult()
        let reader = readerOver (output.ToArray())
        reader.ChunkSize <- chunkSize

        for expected in messages do
            Assert.Equal(expected, read reader)

[<Fact>]
let ``reassembles a message split across fmt 3 continuation chunks`` () =
    let data = payload 300
    let bytes = Array.concat [ fmt0 4 1000 300 9uy 1; data[..127]; fmt3 4; data[128..255]; fmt3 4; data[256..] ]
    let message = read (readerOver bytes)
    Assert.Equal<byte[]>(data, message.Payload)
    Assert.Equal(1000u, message.Timestamp)
    Assert.Equal(1, message.StreamId)

[<Fact>]
let ``applies timestamp deltas from fmt 1, 2 and 3 headers`` () =
    let bytes =
        Array.concat
            [ fmt0 4 1000 2 8uy 1; [| 1uy; 2uy |] // absolute 1000
              fmt1 4 20 3 8uy; [| 1uy; 2uy; 3uy |] // +20 -> 1020, new length
              fmt2 4 30; [| 4uy; 5uy; 6uy |] // +30 -> 1050, same length
              fmt3 4; [| 7uy; 8uy; 9uy |] ] // repeats the +30 delta -> 1080

    let reader = readerOver bytes
    let timestamps = [ for _ in 1..4 -> (read reader).Timestamp ]
    Assert.Equal<uint32 list>([ 1000u; 1020u; 1050u; 1080u ], timestamps)

[<Fact>]
let ``fmt 3 after fmt 0 reuses the absolute timestamp as the delta`` () =
    let bytes = Array.concat [ fmt0 4 40 1 8uy 1; [| 1uy |]; fmt3 4; [| 2uy |] ]
    let reader = readerOver bytes
    Assert.Equal(40u, (read reader).Timestamp)
    Assert.Equal(80u, (read reader).Timestamp)

[<Fact>]
let ``handles extended timestamps including on continuation chunks`` () =
    let timestamp = 0x01234567
    let data = payload 200
    let extended = [| 0x01uy; 0x23uy; 0x45uy; 0x67uy |]
    let bytes = Array.concat [ fmt0 4 timestamp 200 9uy 1; data[..127]; fmt3 4; extended; data[128..] ]
    let message = read (readerOver bytes)
    Assert.Equal(uint32 timestamp, message.Timestamp)
    Assert.Equal<byte[]>(data, message.Payload)

[<Fact>]
let ``interleaves chunk streams`` () =
    let audio = payload 200
    let video = Array.rev (payload 200)

    let bytes =
        Array.concat
            [ fmt0 4 0 200 9uy 1; video[..127]
              fmt0 5 0 200 8uy 1; audio[..127]
              fmt3 5; audio[128..]
              fmt3 4; video[128..] ]

    let reader = readerOver bytes
    let first = read reader
    let second = read reader
    Assert.Equal(8uy, first.TypeId)
    Assert.Equal<byte[]>(audio, first.Payload)
    Assert.Equal(9uy, second.TypeId)
    Assert.Equal<byte[]>(video, second.Payload)

[<Fact>]
let ``supports two- and three-byte chunk stream ids`` () =
    let w = ByteWriter()
    // csid 100 via the 1-byte extension (0 + (100 - 64)).
    w.U8 0x00uy
    w.U8 36uy
    w.Bytes((fmt0 4 5 1 8uy 1)[1..])
    w.U8 9uy
    // csid 400 via the 2-byte extension (1 + little-endian (400 - 64)).
    w.U8 0x01uy
    w.U8(byte ((400 - 64) &&& 0xFF))
    w.U8(byte ((400 - 64) >>> 8))
    w.Bytes((fmt0 4 6 1 8uy 1)[1..])
    w.U8 10uy
    let reader = readerOver (w.ToArray())
    Assert.Equal<byte[]>([| 9uy |], (read reader).Payload)
    Assert.Equal<byte[]>([| 10uy |], (read reader).Payload)

let private assertProtocolError (bytes: byte[]) =
    match Record.Exception(fun () -> read (readerOver bytes) |> ignore) with
    | ProtocolError _ -> ()
    | null -> failwith "Expected ProtocolError, but the message was accepted"
    | ex -> failwith $"Expected ProtocolError, got {ex.GetType().Name}: {ex.Message}"

[<Fact>]
let ``rejects messages over the size limit before allocating them`` () =
    assertProtocolError (fmt0 4 0 (limits.MaxMessageSize + 1) 9uy 1)

[<Fact>]
let ``rejects compressed headers on an unknown chunk stream`` () =
    assertProtocolError (Array.append (fmt2 4 10) [| 1uy |])
    assertProtocolError (Array.append (fmt3 4) [| 1uy |])

[<Fact>]
let ``rejects a new header in the middle of a message`` () =
    let data = payload 200
    assertProtocolError (Array.concat [ fmt0 4 0 200 9uy 1; data[..127]; fmt0 4 0 200 9uy 1 ])

[<Fact>]
let ``limits the number of chunk streams`` () =
    let bytes = Array.concat [ for csid in 2 .. 2 + limits.MaxChunkStreams -> Array.append (fmt0 csid 0 1 8uy 1) [| 0uy |] ]
    let reader = readerOver bytes

    match Record.Exception(fun () -> for _ in 0 .. limits.MaxChunkStreams do read reader |> ignore) with
    | ProtocolError _ -> ()
    | ex -> failwith $"Expected ProtocolError, got {ex}"

[<Fact>]
let ``abort discards the partial message`` () =
    let data = payload 200
    let abort = Array.append (fmt0 2 0 4 MessageType.Abort 0) [| 0uy; 0uy; 0uy; 4uy |]

    let bytes =
        Array.concat [ fmt0 4 0 200 9uy 1; data[..127]; abort; fmt0 4 7 1 9uy 1; [| 42uy |] ]

    let reader = readerOver bytes
    // The half-received message on chunk stream 4 is still pending when the Abort message completes.
    let abortMessage = read reader
    Assert.Equal(MessageType.Abort, abortMessage.TypeId)
    reader.Abort 4
    // Without the abort, a full header on chunk stream 4 here would be a protocol error.
    let next = read reader
    Assert.Equal<byte[]>([| 42uy |], next.Payload)
    Assert.Equal(7u, next.Timestamp)

[<Fact>]
let ``counts bytes read for acknowledgements`` () =
    let bytes = Array.concat [ fmt0 4 0 10 8uy 1; payload 10 ]
    let reader = readerOver bytes
    read reader |> ignore
    Assert.Equal(int64 bytes.Length, reader.BytesRead)

[<Fact>]
let ``end of stream mid-message surfaces as EndOfStreamException`` () =
    let bytes = Array.concat [ fmt0 4 0 200 9uy 1; payload 50 ]

    Assert.Throws<EndOfStreamException>(fun () -> read (readerOver bytes) |> ignore)
    |> ignore
