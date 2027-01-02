module PhilaSDB.Bible.Tests.TestData

open System
open System.IO
open PhilaSDB.Bible.Domain
open PhilaSDB.Bible.Remote

let verse book chapter number : ParsedVerse = {
    Book = book
    BookName = bookName book
    Chapter = chapter
    Verse = number
    Text = $"{book} {chapter}:{number} text"
}

let item id (verseCount: int) : QueueItem = {
    Id = id
    Reference = $"Item {id}"
    Verses = [ for v in 1 .. verseCount -> verse "John" 3 v ]
}

let live itemId index = Some { ItemId = itemId; VerseIndex = index }

/// A SQLite file in the temp directory, deleted (with its WAL files) on dispose
type TempDatabase() =
    let path = Path.Combine(Path.GetTempPath(), $"bible-tests-{Guid.NewGuid():N}.db")
    member _.Path = path
    member _.ConnectionString = $"Data Source={path};Pooling=False"
    interface IDisposable with
        member _.Dispose() =
            for suffix in [ ""; "-wal"; "-shm" ] do
                try File.Delete(path + suffix) with _ -> ()
