/// Small JSON helpers that are safe for trimming and Native AOT.
///
/// System.Text.Json's reflection-based JsonSerializer is disabled under Native AOT, and its source generator
/// is C#-only, so F# code writes JSON with Utf8JsonWriter and reads it with JsonDocument instead.
module PhilaSDB.Bible.Json

open System
open System.IO
open System.Text
open System.Text.Json
open System.Threading.Tasks
open Microsoft.AspNetCore.Http
open StarFederation.Datastar.FSharp

/// Build a JSON string with a Utf8JsonWriter (default JavaScriptEncoder, same escaping as JsonSerializer)
let write (f: Utf8JsonWriter -> unit) : string =
    use stream = new MemoryStream()
    use writer = new Utf8JsonWriter(stream)
    f writer
    writer.Flush()
    Encoding.UTF8.GetString(stream.GetBuffer(), 0, int stream.Length)

/// Encode a string as a JSON (and JavaScript) string literal, including the quotes
let str (s: string) : string =
    write (fun w -> if isNull s then w.WriteNullValue() else w.WriteStringValue s)

/// Parse a JSON value, returning None when the text is empty or not valid JSON.
/// The element is cloned so it outlives the parsed document.
let tryParse (text: string) : JsonElement option =
    if String.IsNullOrWhiteSpace text then
        None
    else
        try
            use doc = JsonDocument.Parse text
            Some(doc.RootElement.Clone())
        with :? JsonException ->
            None

/// Look up an object property, falling back to a case-insensitive match
let tryProperty (name: string) (element: JsonElement) : JsonElement option =
    if element.ValueKind <> JsonValueKind.Object then
        None
    else
        match element.TryGetProperty name with
        | true, value -> Some value
        | false, _ ->
            element.EnumerateObject()
            |> Seq.tryFind (fun p -> String.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
            |> Option.map _.Value

/// String property; numbers and booleans are returned as their JSON text, null/missing as None
let tryString (name: string) (element: JsonElement) : string option =
    tryProperty name element
    |> Option.bind (fun v ->
        match v.ValueKind with
        | JsonValueKind.String -> Some(v.GetString())
        | JsonValueKind.Number
        | JsonValueKind.True
        | JsonValueKind.False -> Some(v.GetRawText())
        | _ -> None)

/// Integer property, accepting a JSON number or a numeric string
let tryInt (name: string) (element: JsonElement) : int option =
    tryProperty name element
    |> Option.bind (fun v ->
        match v.ValueKind with
        | JsonValueKind.Number ->
            match v.TryGetInt32() with
            | true, n -> Some n
            | _ -> None
        | JsonValueKind.String ->
            match Int32.TryParse(v.GetString()) with
            | true, n -> Some n
            | _ -> None
        | _ -> None)

/// Boolean property, accepting true/false or the strings "true"/"false"
let tryBool (name: string) (element: JsonElement) : bool option =
    tryProperty name element
    |> Option.bind (fun v ->
        match v.ValueKind with
        | JsonValueKind.True -> Some true
        | JsonValueKind.False -> Some false
        | JsonValueKind.String ->
            match Boolean.TryParse(v.GetString()) with
            | true, b -> Some b
            | _ -> None
        | _ -> None)

/// Array property as a list of elements; anything else is an empty list
let array (name: string) (element: JsonElement) : JsonElement list =
    match tryProperty name element with
    | Some v when v.ValueKind = JsonValueKind.Array -> v.EnumerateArray() |> Seq.toList
    | _ -> []

/// Read the Datastar signals sent with a request (query string for GET, body otherwise).
/// Returns None when there are no signals or they aren't valid JSON.
let readSignals (request: HttpRequest) : Task<JsonElement option> =
    task {
        let! signals = ServerSentEventGenerator.ReadSignalsAsync(request)
        return tryParse signals
    }
