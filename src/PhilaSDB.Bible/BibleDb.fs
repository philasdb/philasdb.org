module PhilaSDB.Bible.BibleDb

open System
open Microsoft.Data.Sqlite
open Domain
open FsToolkit.ErrorHandling

[<CLIMutable>]
type DatabaseConfig = {
    ConnectionString: string
    /// Which translation in bible.db to read (Bible:Translation, "kjv")
    Translation: string
}

[<CLIMutable>]
type SearchConfig = { FtsPageSize: int; FtsMaxResults: int }

[<CLIMutable>]
type VectorSearchConfig = { TopK: int }

module ConfigValidation =
    let private requireNotEmpty field value =
        if String.IsNullOrWhiteSpace value then
            Error $"{field} must not be empty"
        else
            Ok ()

    let private requireRange field min max value =
        if value < min || value > max then
            Error $"{field} must be between {min} and {max}, got {value}"
        else
            Ok ()

    let validateDatabaseConfig (config: DatabaseConfig) =
        validation {
            do! requireNotEmpty "ConnectionString" config.ConnectionString
            do! requireNotEmpty "Translation" config.Translation
            return config
        }

    let validateSearchConfig (config: SearchConfig) =
        validation {
            do! requireRange "FtsPageSize" 1 1000 config.FtsPageSize
            do! requireRange "FtsMaxResults" 1 10000 config.FtsMaxResults
            return config
        }

    let validateVectorSearchConfig (config: VectorSearchConfig) =
        validation {
            do! requireRange "TopK" 1 100 config.TopK
            return config
        }

let createReadOnlyConnection (config: DatabaseConfig) =
    let connStr =
        let cs = config.ConnectionString
        if cs.Contains("Mode=", StringComparison.OrdinalIgnoreCase) then cs
        else cs.TrimEnd(';') + ";Mode=ReadOnly"
    let conn = new SqliteConnection(connStr)
    conn.Open()
    conn

/// An open, read-only bible.db and the translation to read from it
type Bible(conn: SqliteConnection, translation: string) =
    member _.Connection = conn
    member _.Translation = translation

    member _.Command(sql: string) =
        let cmd = conn.CreateCommand()
        cmd.CommandText <- sql
        cmd.Parameters.AddWithValue("@translation", translation) |> ignore
        cmd

    interface IDisposable with
        member _.Dispose() = conn.Dispose()

let openBible (config: DatabaseConfig) = new Bible(createReadOnlyConnection config, config.Translation)

/// Check that the database is one this version of the app can read and has the configured translation, and
/// return its build_info. The database is built ahead of time (PhilaSDB.Bible.DataBuilder) and never written here.
let checkDatabase (config: DatabaseConfig) : Map<string, string> =
    use conn = createReadOnlyConnection config
    let info = BibleData.readInfo conn
    match info.TryFind BibleData.Info.formatVersion with
    | Some v when v = string BibleData.formatVersion ->
        let translations = BibleData.translationIds conn
        if not (List.contains config.Translation translations) then
            failwith $"""Bible:Translation is '{config.Translation}', but bible.db has {String.Join(", ", translations)}"""
        info
    | found ->
        let what = found |> Option.map (sprintf "format version %s") |> Option.defaultValue "no build info"
        failwith
            $"Bible database ({config.ConnectionString}) has {what}, but this app needs format version {BibleData.formatVersion}. Rebuild it with scripts/build-data.sh."

// ─── Query helpers ────────────────────────────────────────────────────────────
// Verses are keyed by ref (BBCCCVVV, see BibleData.Ref), so every lookup is one index range in canonical order.

let private readVerse (reader: SqliteDataReader) : ParsedVerse =
    let ref = reader.GetInt64 0
    let book = BibleData.Ref.book ref
    { Book = book
      BookName = bookName book
      Chapter = BibleData.Ref.chapter ref
      Verse = BibleData.Ref.verse ref
      Text = reader.GetString 1 }

/// Verses with refs from start to end inclusive, in order
let private versesBetween (bible: Bible) (first: int64) (last: int64) : ParsedVerse list =
    use cmd = bible.Command "SELECT ref, text FROM verses WHERE translation=@translation AND ref BETWEEN @first AND @last ORDER BY ref"
    cmd.Parameters.AddWithValue("@first", first) |> ignore
    cmd.Parameters.AddWithValue("@last", last) |> ignore
    use reader = cmd.ExecuteReader()
    [ while reader.Read() do
          readVerse reader ]

let getVerse (bible: Bible) (ref: VerseRef) : ParsedVerse option =
    match BibleData.Ref.ofVerse ref.Book ref.Chapter ref.Verse with
    | Some r -> versesBetween bible r r |> List.tryHead
    | None -> None

/// A range within a chapter, across chapters or across books. An end verse of 999 means the end of its chapter.
let getVerseRange (bible: Bible) (start: VerseRef) (end': VerseRef) : ParsedVerse list =
    match BibleData.Ref.ofVerse start.Book start.Chapter start.Verse, BibleData.Ref.ofVerse end'.Book end'.Chapter end'.Verse with
    | Some first, Some last -> versesBetween bible first last
    | _ -> []

let getChapter (bible: Bible) (bookId: BookId) (chapter: int) : ParsedVerse list =
    match BibleData.Ref.ofVerse bookId chapter 0 with
    | Some first -> versesBetween bible first (first + 999L)
    | None -> []

let getChapterCount (bible: Bible) (bookId: BookId) : int =
    match bookByOsisId |> Map.tryFind bookId with
    | Some book ->
        let first = BibleData.Ref.encode book.BookOrder 0 0
        use cmd = bible.Command "SELECT MAX(ref) FROM verses WHERE translation=@translation AND ref BETWEEN @first AND @last"
        cmd.Parameters.AddWithValue("@first", first) |> ignore
        cmd.Parameters.AddWithValue("@last", first + 999_999L) |> ignore
        match cmd.ExecuteScalar() with
        | :? int64 as last -> BibleData.Ref.chapter last
        | _ -> 0
    | None -> 0

/// FTS5 full-text search. Escapes the query to prevent injection.
let searchFts (bible: Bible) (query: string) (limit: int) (offset: int) : SearchResult list =
    if String.IsNullOrWhiteSpace(query) then []
    else
        // Build FTS5 query: quote each word for safety, prefix-match the last word with *
        let words =
            query.Split([|' '; '\t'|], StringSplitOptions.RemoveEmptyEntries)
            |> Array.map (fun w -> w.Replace("\"", ""))
            |> Array.filter (fun w -> w.Length > 0)
        let escaped =
            if words.Length = 0 then "\"\""
            else
                let quoted = words |> Array.mapi (fun i w ->
                    if i = words.Length - 1 then $"\"{w}\"*"
                    else $"\"{w}\"")
                String.Join(" ", quoted)
        use cmd = bible.Command """
SELECT v.ref, v.text,
       CASE WHEN LOWER(v.text) LIKE @exact THEN 0 ELSE 1 END AS exactFirst
FROM verses_fts f
JOIN verses v ON v.id = f.rowid
WHERE verses_fts MATCH @q AND v.translation = @translation
ORDER BY exactFirst, rank
LIMIT @limit OFFSET @offset"""
        cmd.Parameters.AddWithValue("@q", escaped) |> ignore
        cmd.Parameters.AddWithValue("@exact", $"%%{query.Trim().ToLowerInvariant()}%%") |> ignore
        cmd.Parameters.AddWithValue("@limit", limit) |> ignore
        cmd.Parameters.AddWithValue("@offset", offset) |> ignore
        use reader = cmd.ExecuteReader()
        [ while reader.Read() do
            let v = readVerse reader
            yield {
                BookName = v.BookName
                Chapter = v.Chapter
                Verse = v.Verse
                Text = v.Text
                Reference = $"{v.BookName} {v.Chapter}:{v.Verse}"
            } ]
