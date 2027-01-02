/// Bounds-checked big-endian reading and writing over byte arrays.
/// Everything the RTMP/FLV/MPEG-TS code parses goes through ByteReader, so malformed or hostile input
/// surfaces as a ProtocolError instead of an IndexOutOfRangeException deep in a parser.
module PSDB.LiveStream.Bytes

open System
open System.Buffers.Binary
open System.Text

/// Raised for malformed or unsupported protocol data. The RTMP session closes the connection on it.
exception ProtocolError of string with
    override e.Message = e.Data0

let protocolError message = raise (ProtocolError message)

type ByteReader(data: byte[], offset: int, count: int) =
    do
        if offset < 0 || count < 0 || offset + count > data.Length then
            invalidArg (nameof count) "Range is outside the buffer."

    let limit = offset + count
    let mutable pos = offset

    new(data: byte[]) = ByteReader(data, 0, data.Length)

    new(segment: ArraySegment<byte>) =
        let array = match segment.Array with | null -> Array.Empty<byte>() | a -> a
        ByteReader(array, segment.Offset, segment.Count)

    member _.Position = pos
    member _.Remaining = limit - pos

    member _.Ensure(n: int) =
        if n < 0 || limit - pos < n then
            protocolError "Unexpected end of data"

    member r.U8() =
        r.Ensure 1
        let v = data[pos]
        pos <- pos + 1
        v

    member r.U16() =
        r.Ensure 2
        let v = BinaryPrimitives.ReadUInt16BigEndian(ReadOnlySpan(data, pos, 2))
        pos <- pos + 2
        int v

    member r.U24() =
        r.Ensure 3
        let v = (int data[pos] <<< 16) ||| (int data[pos + 1] <<< 8) ||| int data[pos + 2]
        pos <- pos + 3
        v

    /// Signed 24-bit (FLV composition time offset).
    member r.S24() =
        let v = r.U24()
        if v &&& 0x800000 <> 0 then v - 0x1000000 else v

    member r.U32() =
        r.Ensure 4
        let v = BinaryPrimitives.ReadUInt32BigEndian(ReadOnlySpan(data, pos, 4))
        pos <- pos + 4
        v

    member r.F64() =
        r.Ensure 8
        let v = BinaryPrimitives.ReadDoubleBigEndian(ReadOnlySpan(data, pos, 8))
        pos <- pos + 8
        v

    member r.Skip(n: int) =
        r.Ensure n
        pos <- pos + n

    member r.Segment(n: int) =
        r.Ensure n
        let s = ArraySegment(data, pos, n)
        pos <- pos + n
        s

    member r.Copy(n: int) = r.Segment(n).ToArray()

    member r.Utf8(n: int) =
        r.Ensure n
        let s = Encoding.UTF8.GetString(data, pos, n)
        pos <- pos + n
        s

    member r.Rest() = r.Segment(limit - pos)

/// Growable byte buffer with big-endian writers. Reused across messages and segments to limit allocations.
type ByteWriter(initialCapacity: int) =
    let mutable buffer: byte[] = Array.zeroCreate (max 16 initialCapacity)
    let mutable length = 0

    new() = ByteWriter(256)

    member _.Length = length
    member _.Buffer = buffer
    member _.Reset() = length <- 0
    member _.ToArray() = buffer.AsSpan(0, length).ToArray()
    member _.AsSpan() = ReadOnlySpan(buffer, 0, length)
    member _.AsMemory() = ReadOnlyMemory(buffer, 0, length)

    member _.Reserve(n: int) =
        if length + n > buffer.Length then
            let mutable size = buffer.Length * 2
            while size < length + n do
                size <- size * 2
            Array.Resize(&buffer, size)

    /// Returns a writable span of n bytes at the end of the buffer and advances past it.
    member w.Advance(n: int) =
        w.Reserve n
        let span = Span(buffer, length, n)
        length <- length + n
        span

    member w.U8(v: byte) =
        w.Reserve 1
        buffer[length] <- v
        length <- length + 1

    member w.U16(v: int) =
        BinaryPrimitives.WriteUInt16BigEndian(w.Advance 2, uint16 v)

    member w.U24(v: int) =
        let s = w.Advance 3
        s[0] <- byte (v >>> 16)
        s[1] <- byte (v >>> 8)
        s[2] <- byte v

    member w.U32(v: uint32) =
        BinaryPrimitives.WriteUInt32BigEndian(w.Advance 4, v)

    member w.U32LE(v: uint32) =
        BinaryPrimitives.WriteUInt32LittleEndian(w.Advance 4, v)

    member w.F64(v: float) =
        BinaryPrimitives.WriteDoubleBigEndian(w.Advance 8, v)

    member w.Bytes(data: ReadOnlySpan<byte>) = data.CopyTo(w.Advance data.Length)

    member w.Bytes(data: byte[]) = w.Bytes(ReadOnlySpan data)

    member w.Bytes(data: ArraySegment<byte>) = w.Bytes(ReadOnlySpan(data.Array, data.Offset, data.Count))

    /// Overwrites a big-endian u16 at an earlier position (used to back-patch lengths).
    member _.PatchU16(position: int, v: int) =
        BinaryPrimitives.WriteUInt16BigEndian(Span(buffer, position, 2), uint16 v)
