module PhilaSDB.Bible.Tests.JsonTests

open System.Text.Json
open Xunit
open PhilaSDB.Bible
open PhilaSDB.Bible.Remote
open PhilaSDB.Bible.Tests.TestData

// The app writes and reads JSON by hand (Utf8JsonWriter/JsonDocument) so it works under Native AOT.
// These tests compare against System.Text.Json's reflection serializer, which earlier releases used,
// so data already stored in remote.db keeps loading. Reflection is fine here: tests don't run as AOT.

/// The persisted shapes as earlier releases defined them
type LegacyVerse = { Book: string; Chapter: int; Verse: int; Text: string }
type LegacyItem = { Id: string; Reference: string; Verses: LegacyVerse array }
type LegacyState = { Items: LegacyItem array; LiveItemId: string; LiveVerse: int; Blank: bool }

let private legacyState (s: RemoteState) : LegacyState = {
    Items = [|
        for i in s.Items ->
            { Id = i.Id
              Reference = i.Reference
              Verses = [| for v in i.Verses -> { Book = v.Book; Chapter = v.Chapter; Verse = v.Verse; Text = v.Text } |] }
    |]
    LiveItemId = s.Live |> Option.map _.ItemId |> Option.toObj
    LiveVerse = s.Live |> Option.map _.VerseIndex |> Option.defaultValue 0
    Blank = s.Hidden
}

let private states = [
    RemoteState.empty
    { Items = [ item "a" 2; item "b" 1 ]; Live = live "a" 1; Hidden = true }
    { Items = [ item "only" 3 ]; Live = None; Hidden = false }
]

[<Fact>]
let ``State written by the old serializer reads back the same`` () =
    for state in states do
        let json = JsonSerializer.Serialize(legacyState state)
        Assert.Equal(state, Dto.readState json)

[<Fact>]
let ``State is written in the same shape as the old serializer`` () =
    for state in states do
        Assert.Equal(JsonSerializer.Serialize(legacyState state), Dto.writeState state)

[<Fact>]
let ``Display options written by the old serializer read back the same`` () =
    for options in [ DisplayOptions.defaults; DisplayOptions.create "top" "x-large" "clear" "left" false ] do
        Assert.Equal(options, Dto.readDisplay (JsonSerializer.Serialize options))
        Assert.Equal(JsonSerializer.Serialize options, Dto.writeDisplay options)

[<Fact>]
let ``Unreadable stored JSON falls back to defaults`` () =
    for json in [ ""; "not json"; "[]"; "{}" ] do
        Assert.Equal(RemoteState.empty, Dto.readState json)
        Assert.Equal(DisplayOptions.defaults, Dto.readDisplay json)

[<Fact>]
let ``Stored display values that are no longer allowed fall back to defaults`` () =
    let json = """{"Position":"sideways","Size":"large","Theme":"neon","Align":"left","ShowReference":false}"""
    Assert.Equal(DisplayOptions.create "bottom" "large" "dark" "left" false, Dto.readDisplay json)

[<Fact>]
let ``String literals are escaped like the old serializer`` () =
    for s in [ ""; "plain"; "quote \" and backslash \\"; "</script><script>alert(1)</script>"; "it's & <b>"; "line\nbreak"; "Psalm 23 — “shepherd”" ] do
        Assert.Equal(JsonSerializer.Serialize s, Json.str s)

[<Fact>]
let ``Book autocomplete data has the same content as before`` () =
    let expected = JsonDocument.Parse(JsonSerializer.Serialize Domain.allBookAutocompleteData).RootElement
    let actual = JsonDocument.Parse(Views.bookDataJson).RootElement
    Assert.Equal(expected.GetArrayLength(), actual.GetArrayLength())
    for e, a in Seq.zip (expected.EnumerateArray()) (actual.EnumerateArray()) do
        Assert.Equal(e.GetProperty("name").GetString(), a.GetProperty("name").GetString())
        Assert.Equal<string seq>(
            e.GetProperty("aliases").EnumerateArray() |> Seq.map _.GetString() |> Seq.toList,
            a.GetProperty("aliases").EnumerateArray() |> Seq.map _.GetString() |> Seq.toList)

[<Fact>]
let ``Signal values are read leniently`` () =
    let signals = (Json.tryParse """{"search":"love","offset":"20","count":5,"showref":"true","Query":"x","none":null}""").Value
    Assert.Equal(Some "love", Json.tryString "search" signals)
    Assert.Equal(Some 20, Json.tryInt "offset" signals)
    Assert.Equal(Some 5, Json.tryInt "count" signals)
    Assert.Equal(Some true, Json.tryBool "showref" signals)
    Assert.Equal(Some "x", Json.tryString "query" signals) // case-insensitive, like the Web defaults Datastar used
    Assert.Equal(None, Json.tryString "none" signals)
    Assert.Equal(None, Json.tryString "missing" signals)
    Assert.Equal(None, Json.tryParse "{ not json")
