/// AMF0, the value encoding RTMP uses for commands (connect, createStream, publish, ...) and stream metadata.
/// Only the plain value types are supported. References, typed objects and XML are rejected, which also keeps
/// this free of the reflection-based object mapping some AMF libraries do.
module PSDB.LiveStream.Amf0

open System.Text
open PSDB.LiveStream.Bytes

type AmfValue =
    | Number of float
    | Boolean of bool
    | String of string
    | Object of (string * AmfValue) list
    | EcmaArray of (string * AmfValue) list
    | StrictArray of AmfValue list
    | Date of float
    | Null
    | Undefined

[<Literal>]
let private MaxDepth = 16

let private readShortString (r: ByteReader) = r.Utf8(r.U16())

let rec private readValue (r: ByteReader) (depth: int) : AmfValue =
    if depth > MaxDepth then
        protocolError "AMF0 value is nested too deeply"

    match r.U8() with
    | 0x00uy -> Number(r.F64())
    | 0x01uy -> Boolean(r.U8() <> 0uy)
    | 0x02uy -> String(readShortString r)
    | 0x03uy -> Object(readProperties r depth)
    | 0x05uy -> Null
    | 0x06uy -> Undefined
    | 0x08uy ->
        // The count is only a hint; ECMA arrays are terminated by an object-end marker like objects.
        r.U32() |> ignore
        EcmaArray(readProperties r depth)
    | 0x0Auy ->
        let count = r.U32()
        // Every value takes at least one byte, so a count beyond the remaining data is bogus.
        if count > uint32 r.Remaining then
            protocolError "AMF0 strict array length exceeds the data"

        StrictArray(List.init (int count) (fun _ -> readValue r (depth + 1)))
    | 0x0Buy ->
        let millis = r.F64()
        r.Skip 2 // time zone, unused by the format
        Date millis
    | 0x0Cuy ->
        let length = r.U32()

        if length > uint32 r.Remaining then
            protocolError "AMF0 long string length exceeds the data"

        String(r.Utf8(int length))
    | marker -> protocolError $"Unsupported AMF0 type marker 0x{marker:X2}"

and private readProperties (r: ByteReader) (depth: int) =
    let rec loop acc =
        match r.U16() with
        | 0 ->
            if r.U8() <> 0x09uy then
                protocolError "AMF0 object is missing its end marker"

            List.rev acc
        | keyLength ->
            let key = r.Utf8 keyLength
            let value = readValue r (depth + 1)
            loop ((key, value) :: acc)

    loop []

/// Decodes every AMF0 value in the range.
let decode (data: byte[]) (offset: int) (count: int) : AmfValue list =
    let r = ByteReader(data, offset, count)

    let rec loop acc =
        if r.Remaining = 0 then List.rev acc else loop (readValue r 0 :: acc)

    loop []

let private writeShortString (w: ByteWriter) (s: string) =
    let bytes = Encoding.UTF8.GetBytes s

    if bytes.Length > 0xFFFF then
        invalidArg (nameof s) "AMF0 property names are limited to 65535 bytes."

    w.U16 bytes.Length
    w.Bytes bytes

let rec write (w: ByteWriter) (value: AmfValue) =
    match value with
    | Number n ->
        w.U8 0x00uy
        w.F64 n
    | Boolean b ->
        w.U8 0x01uy
        w.U8(if b then 1uy else 0uy)
    | String s ->
        let bytes = Encoding.UTF8.GetBytes s

        if bytes.Length <= 0xFFFF then
            w.U8 0x02uy
            w.U16 bytes.Length
        else
            w.U8 0x0Cuy
            w.U32(uint32 bytes.Length)

        w.Bytes bytes
    | Object props ->
        w.U8 0x03uy
        writeProperties w props
    | EcmaArray props ->
        w.U8 0x08uy
        w.U32(uint32 (List.length props))
        writeProperties w props
    | StrictArray items ->
        w.U8 0x0Auy
        w.U32(uint32 (List.length items))
        items |> List.iter (write w)
    | Date millis ->
        w.U8 0x0Buy
        w.F64 millis
        w.U16 0
    | Null -> w.U8 0x05uy
    | Undefined -> w.U8 0x06uy

and private writeProperties (w: ByteWriter) props =
    for key, value in props do
        writeShortString w key
        write w value

    w.U16 0
    w.U8 0x09uy

let encode (values: AmfValue list) : byte[] =
    let w = ByteWriter()
    values |> List.iter (write w)
    w.ToArray()

/// Looks up a property of an object or ECMA array.
let tryProperty (key: string) (value: AmfValue) =
    match value with
    | Object props
    | EcmaArray props -> props |> List.tryPick (fun (k, v) -> if k = key then Some v else None)
    | _ -> None

let tryString (key: string) (value: AmfValue) =
    match tryProperty key value with
    | Some(String s) -> Some s
    | _ -> None

let tryNumber (key: string) (value: AmfValue) =
    match tryProperty key value with
    | Some(Number n) -> Some n
    | _ -> None
