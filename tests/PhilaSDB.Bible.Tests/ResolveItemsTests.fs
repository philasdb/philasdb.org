module PhilaSDB.Bible.Tests.ResolveItemsTests

open System
open System.IO
open Xunit
open PhilaSDB.Bible
open PhilaSDB.Bible.BibleDb
open PhilaSDB.Bible.Remote
open PhilaSDB.Bible.RemoteHandlers
open PhilaSDB.Bible.Tests.TestData

/// The translations in data/translations.json, built once from the files copied next to the tests (without embeddings)
type BibleFixture() =
    let db = new TempDatabase()
    let config = { DatabaseConfig.ConnectionString = db.ConnectionString; Translation = "kjv" }
    do
        let translations = BibleData.Translations.read (Path.Combine(AppContext.BaseDirectory, "data", "translations.json"))
        use conn = BibleData.create db.Path translations 384
        BibleData.finish conn []
    member _.Config = config
    interface IDisposable with
        member _.Dispose() = (db :> IDisposable).Dispose()

type ResolveItemsTests(bible: BibleFixture) =
    let resolve text =
        use conn = openBible bible.Config
        resolveItems conn text

    interface IClassFixture<BibleFixture>

    [<Fact>]
    member _.``A verse range becomes one item with its verses``() =
        match resolve "John 3:16-18" with
        | Ok [ item ] ->
            Assert.Equal("John 3:16–18", item.Reference)
            Assert.Equal<int list>([ 16; 17; 18 ], item.Verses |> List.map _.Verse)
        | other -> failwith $"unexpected {other}"

    [<Fact>]
    member _.``Several passages become several items with distinct ids``() =
        match resolve "Ps 23; Rom 8:28" with
        | Ok [ psalm; romans ] ->
            Assert.Equal(6, psalm.Verses.Length)
            Assert.Equal(1, romans.Verses.Length)
            Assert.NotEqual<string>(psalm.Id, romans.Id)
        | other -> failwith $"unexpected {other}"

    [<Theory>]
    [<InlineData("")>]
    [<InlineData("love one another")>]
    [<InlineData("John 99:1")>]
    member _.``Text that isn't a findable reference is an error``(text: string) =
        Assert.True(Result.isError (resolve text))

    [<Fact>]
    member _.``Misspelled books suggest a correction``() =
        match resolve "Hezekiah 4:2" with
        | Error message -> Assert.Contains("Ezekiel 4:2", message)
        | Ok _ -> failwith "expected an error"

    [<Fact>]
    member _.``Passages longer than the limit are rejected``() =
        // Genesis 1–10 is 267 verses; the longest chapter (Psalm 119, 176 verses) fits
        Assert.True(Result.isError (resolve "Gen 1:1-10:32"))
        Assert.True(Result.isOk (resolve "Ps 119"))

    [<Fact>]
    member _.``Chapter and verse values cannot overflow their reference fields``() =
        Assert.True(Result.isError (resolve "John 3:1016"))
        Assert.True(Result.isError (resolve "John 1003"))
        use conn = openBible bible.Config
        Assert.Empty(getChapter conn "John" 1003)
