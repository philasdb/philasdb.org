/// Builders for the messages the server sends.
module PSDB.LiveStream.Rtmp.Messages

open PSDB.LiveStream.Amf0
open PSDB.LiveStream.Bytes
open PSDB.LiveStream.Rtmp.Chunks

/// Chunk stream ids used for outgoing messages (any value 2-63 is valid; these match common servers).
module ChunkStreamId =
    [<Literal>]
    let ProtocolControl = 2

    [<Literal>]
    let Command = 3

    [<Literal>]
    let StreamStatus = 5

let private control (typeId: byte) (write: ByteWriter -> unit) =
    let w = ByteWriter(8)
    write w

    { TypeId = typeId
      StreamId = 0
      Timestamp = 0u
      Payload = w.ToArray() }

let setChunkSize (size: int) =
    control MessageType.SetChunkSize (fun w -> w.U32(uint32 size))

let windowAcknowledgementSize (size: int) =
    control MessageType.WindowAcknowledgementSize (fun w -> w.U32(uint32 size))

/// Limit type 2 = dynamic.
let setPeerBandwidth (size: int) =
    control MessageType.SetPeerBandwidth (fun w ->
        w.U32(uint32 size)
        w.U8 2uy)

let acknowledgement (sequenceNumber: int64) =
    control MessageType.Acknowledgement (fun w -> w.U32(uint32 (sequenceNumber &&& 0xFFFFFFFFL)))

let streamBegin (streamId: int) =
    control MessageType.UserControl (fun w ->
        w.U16 0
        w.U32(uint32 streamId))

let pingResponse (timestamp: uint32) =
    control MessageType.UserControl (fun w ->
        w.U16 7
        w.U32 timestamp)

let command (streamId: int) (values: AmfValue list) =
    { TypeId = MessageType.CommandAmf0
      StreamId = streamId
      Timestamp = 0u
      Payload = encode values }

let result (transactionId: float) (values: AmfValue list) =
    command 0 (String "_result" :: Number transactionId :: values)

/// NetConnection.Connect.Success.
let connectSuccess (transactionId: float) =
    result
        transactionId
        [ Object [ "fmsVer", String "FMS/3,5,7,7009"; "capabilities", Number 31.0; "mode", Number 1.0 ]
          Object
              [ "level", String "status"
                "code", String "NetConnection.Connect.Success"
                "description", String "Connection succeeded."
                "objectEncoding", Number 0.0 ] ]

let createStreamResult (transactionId: float) (streamId: int) =
    result transactionId [ Null; Number(float streamId) ]

/// onStatus for a NetStream event, e.g. NetStream.Publish.Start.
let onStatus (streamId: int) (level: string) (code: string) (description: string) =
    command
        streamId
        [ String "onStatus"
          Number 0.0
          Null
          Object [ "level", String level; "code", String code; "description", String description ] ]
