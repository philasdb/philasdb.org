/// RTMP chunk stream: splits messages into chunks on the way out and reassembles them on the way in.
/// https://rtmp.veriskope.com/docs/spec/#53-chunking
module PSDB.LiveStream.Rtmp.Chunks

open System
open System.Collections.Generic
open System.IO
open System.Threading
open System.Threading.Tasks
open PSDB.LiveStream.Bytes

/// A complete RTMP message.
type Message =
    { TypeId: byte
      StreamId: int
      Timestamp: uint32
      Payload: byte[] }

module MessageType =
    [<Literal>]
    let SetChunkSize = 1uy

    [<Literal>]
    let Abort = 2uy

    [<Literal>]
    let Acknowledgement = 3uy

    [<Literal>]
    let UserControl = 4uy

    [<Literal>]
    let WindowAcknowledgementSize = 5uy

    [<Literal>]
    let SetPeerBandwidth = 6uy

    [<Literal>]
    let Audio = 8uy

    [<Literal>]
    let Video = 9uy

    [<Literal>]
    let DataAmf3 = 15uy

    [<Literal>]
    let CommandAmf3 = 17uy

    [<Literal>]
    let DataAmf0 = 18uy

    [<Literal>]
    let CommandAmf0 = 20uy

[<Literal>]
let private ExtendedTimestampMarker = 0xFFFFFF

/// Per chunk-stream-id header state used to decompress fmt 1-3 headers.
[<AllowNullLiteral>]
type private ChunkStreamState() =
    member val Timestamp = 0u with get, set
    member val Delta = 0u with get, set
    member val Length = 0 with get, set
    member val TypeId = 0uy with get, set
    member val StreamId = 0 with get, set
    member val UsesExtendedTimestamp = false with get, set
    member val Payload: byte[] = Array.Empty() with get, set
    member val Received = 0 with get, set
    member val InMessage = false with get, set

type ChunkReaderLimits =
    { MaxMessageSize: int
      MaxChunkStreams: int }

/// Reassembles messages from the incoming chunk stream.
type ChunkReader(input: Stream, limits: ChunkReaderLimits) =
    let header = Array.zeroCreate<byte> 11
    let streams = Dictionary<int, ChunkStreamState>()
    let mutable chunkSize = 128
    let mutable bytesRead = 0L

    let readExactly (count: int) (ct: CancellationToken) =
        task {
            do! input.ReadExactlyAsync(header.AsMemory(0, count), ct)
            bytesRead <- bytesRead + int64 count
        }

    let readExtendedTimestamp ct =
        task {
            do! readExactly 4 ct
            return Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(ReadOnlySpan(header, 0, 4))
        }

    let u24 offset =
        (int header[offset] <<< 16) ||| (int header[offset + 1] <<< 8) ||| int header[offset + 2]

    /// Total bytes consumed from the connection, for acknowledgements.
    member _.BytesRead = bytesRead

    member _.ChunkSize
        with get () = chunkSize
        and set value =
            if value < 1 then
                protocolError $"Invalid chunk size {value}"

            chunkSize <- value

    /// Discards a partially received message (Abort message).
    member _.Abort(chunkStreamId: int) =
        match streams.TryGetValue chunkStreamId with
        | true, state ->
            state.InMessage <- false
            state.Received <- 0
            state.Payload <- Array.Empty()
        | _ -> ()

    member _.ReadMessageAsync(ct: CancellationToken) : Task<Message> =
        task {
            let mutable completed: Message voption = ValueNone

            while completed.IsNone do
                // Basic header: 2-bit format + 6-bit chunk stream id, with 1- or 2-byte extensions.
                do! readExactly 1 ct
                let format = int header[0] >>> 6
                let mutable chunkStreamId = int header[0] &&& 0x3F

                if chunkStreamId = 0 then
                    do! readExactly 1 ct
                    chunkStreamId <- 64 + int header[0]
                elif chunkStreamId = 1 then
                    do! readExactly 2 ct
                    chunkStreamId <- 64 + int header[0] + (int header[1] <<< 8)

                let state =
                    match streams.TryGetValue chunkStreamId with
                    | true, existing -> existing
                    | _ ->
                        // fmt 2/3 reuse the previous header of this chunk stream, so they can't start one.
                        if format >= 2 then
                            protocolError $"Chunk stream {chunkStreamId} started without a full header"

                        if streams.Count >= limits.MaxChunkStreams then
                            protocolError "Too many chunk streams"

                        let created = ChunkStreamState()
                        streams[chunkStreamId] <- created
                        created

                if format < 3 && state.InMessage then
                    protocolError $"New message header on chunk stream {chunkStreamId} before the previous message finished"

                match format with
                | 0 ->
                    do! readExactly 11 ct
                    let timestamp = u24 0
                    state.Length <- u24 3
                    state.TypeId <- header[6]
                    state.StreamId <- int (Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(ReadOnlySpan(header, 7, 4)))
                    state.UsesExtendedTimestamp <- (timestamp = ExtendedTimestampMarker)

                    let! absolute =
                        if state.UsesExtendedTimestamp then readExtendedTimestamp ct else Task.FromResult(uint32 timestamp)

                    state.Timestamp <- absolute
                    // A following fmt 3 message reuses this value as its delta (RTMP spec 5.3.1.2.4).
                    state.Delta <- absolute
                | 1
                | 2 ->
                    do! readExactly (if format = 1 then 7 else 3) ct
                    let delta = u24 0

                    if format = 1 then
                        state.Length <- u24 3
                        state.TypeId <- header[6]

                    state.UsesExtendedTimestamp <- (delta = ExtendedTimestampMarker)
                    let! delta = if state.UsesExtendedTimestamp then readExtendedTimestamp ct else Task.FromResult(uint32 delta)
                    state.Delta <- delta
                    state.Timestamp <- state.Timestamp + delta
                | _ ->
                    // fmt 3 repeats the extended timestamp when the header it continues used one.
                    if state.UsesExtendedTimestamp then
                        let! _ = readExtendedTimestamp ct
                        ()

                    if not state.InMessage then
                        state.Timestamp <- state.Timestamp + state.Delta

                if not state.InMessage then
                    if state.Length > limits.MaxMessageSize then
                        protocolError $"Message of {state.Length} bytes exceeds the {limits.MaxMessageSize} byte limit"

                    state.Payload <- (if state.Length = 0 then Array.Empty() else Array.zeroCreate state.Length)
                    state.Received <- 0
                    state.InMessage <- true

                let count = min chunkSize (state.Length - state.Received)

                if count > 0 then
                    do! input.ReadExactlyAsync(state.Payload.AsMemory(state.Received, count), ct)
                    bytesRead <- bytesRead + int64 count
                    state.Received <- state.Received + count

                if state.Received = state.Length then
                    state.InMessage <- false

                    completed <-
                        ValueSome
                            { TypeId = state.TypeId
                              StreamId = state.StreamId
                              Timestamp = state.Timestamp
                              Payload = state.Payload }

                    state.Payload <- Array.Empty()

            return completed.Value
        }

/// Chunks outgoing messages. Every message starts with a full (fmt 0) header, continuations use fmt 3.
type ChunkWriter(output: Stream) =
    let buffer = ByteWriter(4096)
    let mutable chunkSize = 128

    member _.ChunkSize
        with get () = chunkSize
        and set value = chunkSize <- value

    member _.Write(chunkStreamId: int, message: Message) =
        if chunkStreamId < 2 || chunkStreamId > 63 then
            invalidArg (nameof chunkStreamId) "Only single-byte chunk stream ids are used for outgoing messages."

        let extended = message.Timestamp >= uint32 ExtendedTimestampMarker
        let payload = message.Payload
        buffer.U8(byte chunkStreamId)
        buffer.U24(if extended then ExtendedTimestampMarker else int message.Timestamp)
        buffer.U24 payload.Length
        buffer.U8 message.TypeId
        buffer.U32LE(uint32 message.StreamId)

        if extended then
            buffer.U32 message.Timestamp

        let mutable offset = 0

        while offset < payload.Length || offset = 0 && payload.Length = 0 do
            if offset > 0 then
                buffer.U8(0xC0uy ||| byte chunkStreamId)

                if extended then
                    buffer.U32 message.Timestamp

            let count = min chunkSize (payload.Length - offset)
            buffer.Bytes(ReadOnlySpan(payload, offset, count))
            offset <- offset + max count 1

    /// Sends everything written since the last flush.
    member _.FlushAsync(ct: CancellationToken) =
        task {
            if buffer.Length > 0 then
                do! output.WriteAsync(buffer.AsMemory(), ct)
                buffer.Reset()
        }
