module PSDB.LiveStream.Tests.Amf0Tests

open Xunit
open PSDB.LiveStream.Amf0
open PSDB.LiveStream.Bytes

let private roundTrip values =
    let bytes = encode values
    decode bytes 0 bytes.Length

[<Fact>]
let ``round-trips every supported value type`` () =
    let values =
        [ Number 42.5
          Boolean true
          Boolean false
          String "connect"
          String(System.String('x', 70_000)) // long string
          Null
          Undefined
          Date 1_700_000_000_000.0
          Object [ "app", String "live"; "nested", Object [ "n", Number 1.0 ] ]
          EcmaArray [ "width", Number 1280.0; "height", Number 720.0 ]
          StrictArray [ Number 1.0; String "two"; Null ] ]

    Assert.Equal<AmfValue list>(values, roundTrip values)

[<Fact>]
let ``decodes a connect command the way clients encode it`` () =
    // Hand-assembled AMF0 for: "connect", 1, { app: "live" }
    let bytes =
        [| 0x02uy; 0x00uy; 0x07uy; yield! "connect"B
           0x00uy; 0x3Fuy; 0xF0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy
           0x03uy; 0x00uy; 0x03uy; yield! "app"B; 0x02uy; 0x00uy; 0x04uy; yield! "live"B; 0x00uy; 0x00uy; 0x09uy |]

    match decode bytes 0 bytes.Length with
    | [ String "connect"; Number 1.0; command ] -> Assert.Equal(Some "live", tryString "app" command)
    | other -> failwith $"Unexpected decode: {other.Length} values"

let private assertProtocolError (bytes: byte[]) =
    match Record.Exception(fun () -> decode bytes 0 bytes.Length |> ignore) with
    | ProtocolError _ -> ()
    | null -> failwith "Expected ProtocolError, but the input was accepted"
    | ex -> failwith $"Expected ProtocolError, got {ex.GetType().Name}"

[<Fact>]
let ``rejects truncated values`` () =
    assertProtocolError [| 0x00uy; 0x01uy |] // number missing 6 bytes
    assertProtocolError [| 0x02uy; 0x00uy; 0x05uy; 0x61uy |] // string shorter than its length
    assertProtocolError [| 0x03uy; 0x00uy; 0x01uy; 0x61uy |] // object cut off

[<Fact>]
let ``rejects unsupported and hostile input`` () =
    assertProtocolError [| 0x10uy; 0x00uy |] // typed object
    assertProtocolError [| 0x07uy; 0x00uy; 0x01uy |] // reference
    // Strict array claiming 4 billion entries.
    assertProtocolError [| 0x0Auy; 0xFFuy; 0xFFuy; 0xFFuy; 0xFFuy |]
    // Long string claiming 4 GB.
    assertProtocolError [| 0x0Cuy; 0xFFuy; 0xFFuy; 0xFFuy; 0xFFuy |]
    // Objects nested past the depth limit.
    let nested = Array.concat [ for _ in 1..50 -> [| 0x03uy; 0x00uy; 0x01uy; 0x61uy |] ]
    assertProtocolError nested

[<Fact>]
let ``object property lookup`` () =
    let value = Object [ "a", Number 1.0; "b", String "x" ]
    Assert.Equal(Some 1.0, tryNumber "a" value)
    Assert.Equal(Some "x", tryString "b" value)
    Assert.Equal(None, tryString "a" value)
    Assert.Equal(None, tryProperty "missing" value)
