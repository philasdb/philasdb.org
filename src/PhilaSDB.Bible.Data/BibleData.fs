/// The bible.db format. The data builder writes it once, ahead of time; the web app only reads it.
module PhilaSDB.Bible.BibleData

open System
open System.IO
open System.Runtime.InteropServices
open System.Security.Cryptography
open System.Text
open System.Text.Json
open Microsoft.Data.Sqlite
open PhilaSDB.Bible.Domain

/// Bump when the schema or the way the data is built changes, so the app refuses a database it can't read
/// and the builder rebuilds instead of reusing an older one
let formatVersion = 4

/// The sqlite-vec table: one embedding per verse, keyed by verses.id and partitioned by translation
let vectorTable = "verse_vectors"

/// Keys in the build_info table
module Info =
    let formatVersion = "format_version"
    /// Hash of everything the database was built from (see the data builder)
    let dataKey = "data_key"
    /// Fingerprint of the model pin and all model files the verse embeddings came from
    let modelFingerprint = "model_fingerprint"
    let verseCount = "verse_count"

/// A verse's position in the canon as one integer, BBCCCVVV: book order × 1,000,000 + chapter × 1,000 + verse.
/// John 3:16 is 43003016. Ordering by ref is canonical order, so any range (even across books) is one
/// BETWEEN, and the book needs no table: its order maps to an OSIS id in Domain.
module Ref =
    let encode (bookOrder: int) (chapter: int) (verse: int) = int64 bookOrder * 1_000_000L + int64 chapter * 1_000L + int64 verse

    let ofVerse (book: BookId) (chapter: int) (verse: int) =
        if chapter < 1 || chapter > 999 || verse < 0 || verse > 999 then
            None
        else
            match bookByOsisId |> Map.tryFind book with
            | Some b -> Some(encode b.BookOrder chapter verse)
            | None -> None

    let bookOrder (ref: int64) = int (ref / 1_000_000L)
    let chapter (ref: int64) = int (ref / 1_000L % 1_000L)
    let verse (ref: int64) = int (ref % 1_000L)

    /// The OSIS id of the ref's book
    let book (ref: int64) : BookId = bookByOrder[bookOrder ref].OsisId

// ─── Inputs: translations and the embedding model ─────────────────────────────

/// data/translations.json: the translations to build, each from an OSIS file
module Translations =
    type Translation = {
        /// Short lowercase id, also the app's Bible:Translation setting ("kjv")
        Id: string
        Name: string
        /// BCP 47 language code ("en", "es")
        Language: string
        License: string
        /// Full path of the OSIS XML file
        Source: string
    }

    let read (manifestPath: string) : Translation list =
        let dir = Path.GetDirectoryName(Path.GetFullPath manifestPath)
        use doc = JsonDocument.Parse(File.ReadAllText manifestPath)
        [ for t in doc.RootElement.GetProperty("translations").EnumerateArray() ->
              { Id = t.GetProperty("id").GetString()
                Name = t.GetProperty("name").GetString()
                Language = t.GetProperty("language").GetString()
                License = t.GetProperty("license").GetString()
                Source = Path.Combine(dir, t.GetProperty("source").GetString()) } ]

/// data/model.json: the embedding model's files (download URL and sha256) and how to run it. The data
/// builder copies it next to the downloaded files, so the model directory describes itself; the app checks it
/// against the database with `fingerprint`.
module ModelPin =
    type ModelFile = {
        /// Local file name in the model directory
        Name: string
        Url: string
        /// Lowercase hex; None for an unpinned candidate (model evaluation only, the data builder refuses it)
        Sha256: string option
        /// Skipped if the URL doesn't exist (a candidate's external weights file that may or may not be separate)
        Optional: bool
    }

    type Tokenizer =
        /// WordPiece from vocab.txt, [CLS] text [SEP] (BERT-family models such as MiniLM, BGE, Arctic, Nomic)
        | Bert
        /// SentencePiece from tokenizer.model, optionally with <bos> and <eos> (Gemma-family models)
        | SentencePiece of addBos: bool * addEos: bool * padId: int

    type Pooling =
        /// Average of the token vectors (sentence-transformers models such as MiniLM)
        | Mean
        /// The first ([CLS]) token's vector (BGE, Arctic)
        | Cls
        /// A pooled output the model computes itself, by output name (EmbeddingGemma: sentence_embedding)
        | ModelOutput of string

    type Model = {
        Name: string
        Files: ModelFile list
        Tokenizer: Tokenizer
        Dimensions: int
        /// Longer inputs are truncated; no verse is longer than this
        MaxTokens: int
        Pooling: Pooling
        Normalize: bool
        /// Prepended to search queries and to verses respectively; models trained with prompts need them
        QueryPrefix: string
        DocumentPrefix: string
    }

    /// The pin's name in the model directory
    let fileName = "model.json"

    /// The model graph; other files (vocabulary, external weights) are named in the pin
    let modelFileName = "model.onnx"

    let read (path: string) : Model =
        use doc = JsonDocument.Parse(File.ReadAllText path)
        let root = doc.RootElement
        let text (name: string) = root.GetProperty(name).GetString()
        let optional (name: string) (fallback: JsonElement -> 'T) (value: JsonElement -> 'T) =
            match root.TryGetProperty name with
            | true, element -> value element
            | false, _ -> fallback root
        { Name = optional "name" (fun _ -> Path.GetFileNameWithoutExtension path) (fun e -> e.GetString())
          Files =
            [ for file in root.GetProperty("files").EnumerateArray() ->
                  { Name = file.GetProperty("name").GetString()
                    Url = file.GetProperty("url").GetString()
                    Sha256 =
                      match file.TryGetProperty "sha256" with
                      | true, sha when not (String.IsNullOrEmpty(sha.GetString())) -> Some(sha.GetString().ToLowerInvariant())
                      | _ -> None
                    Optional =
                      match file.TryGetProperty "optional" with
                      | true, value -> value.GetBoolean()
                      | false, _ -> false } ]
          Tokenizer =
            match text "tokenizer" with
            | "bert" -> Bert
            | "sentencepiece" ->
                SentencePiece(
                    optional "addBos" (fun _ -> true) (fun e -> e.GetBoolean()),
                    optional "addEos" (fun _ -> false) (fun e -> e.GetBoolean()),
                    optional "padTokenId" (fun _ -> 0) (fun e -> e.GetInt32()))
            | other -> failwith $"Unknown tokenizer '{other}' in {path} (bert or sentencepiece)"
          Dimensions = root.GetProperty("dimensions").GetInt32()
          MaxTokens = root.GetProperty("maxTokens").GetInt32()
          Pooling =
            match text "pooling" with
            | "mean" -> Mean
            | "cls" -> Cls
            | "model" -> ModelOutput(optional "outputName" (fun _ -> "sentence_embedding") (fun e -> e.GetString()))
            | other -> failwith $"Unknown pooling '{other}' in {path} (mean, cls or model)"
          Normalize = root.GetProperty("normalize").GetBoolean()
          QueryPrefix = text "queryPrefix"
          DocumentPrefix = text "documentPrefix" }

    let fingerprint (pinPath: string) (modelDir: string) (model: Model) =
        let pinHash =
            use stream = File.OpenRead pinPath
            Convert.ToHexStringLower(SHA256.HashData stream)
        let files =
            model.Files
            |> List.sortBy _.Name
            |> List.map (fun file ->
                let path = Path.Combine(modelDir, file.Name)
                if File.Exists path then
                    use stream = File.OpenRead path
                    $"{file.Name}={Convert.ToHexStringLower(SHA256.HashData stream)}"
                elif file.Optional then
                    $"{file.Name}=missing"
                else
                    failwith $"Required model file {path} not found")
        let inputs = String.concat "\n" (seq { yield $"pin={pinHash}"; yield! files })
        SHA256.HashData(Encoding.UTF8.GetBytes inputs) |> Convert.ToHexStringLower

// ─── Writing ──────────────────────────────────────────────────────────────────

/// Load sqlite-vec into a connection. The vec0 library ships next to the app (from the sqlite-vec package).
let loadVec (conn: SqliteConnection) = conn.LoadExtension "vec0"

/// sqlite-vec takes vectors as little-endian float32 blobs
let toBlob (vector: ReadOnlySpan<float32>) : byte[] =
    MemoryMarshal.AsBytes(vector).ToArray()

let private execute (conn: SqliteConnection) (sql: string) =
    use cmd = conn.CreateCommand()
    cmd.CommandText <- sql
    cmd.ExecuteNonQuery() |> ignore

let private createSchema (conn: SqliteConnection) (dimensions: int) =
    execute conn $"""
CREATE TABLE build_info (
    key TEXT PRIMARY KEY,
    value TEXT NOT NULL
);

CREATE TABLE translations (
    id TEXT PRIMARY KEY,
    name TEXT NOT NULL,
    language TEXT NOT NULL,
    license TEXT NOT NULL
);

CREATE TABLE verses (
    id INTEGER PRIMARY KEY,
    translation TEXT NOT NULL REFERENCES translations(id),
    ref INTEGER NOT NULL,  -- BBCCCVVV, see Ref
    text TEXT NOT NULL,
    UNIQUE (translation, ref)  -- also the index for every lookup
);

-- External content: the index refers to verses rows rather than storing the text again.
-- remove_diacritics 2 so accented letters (Spanish, or "Ægypt") match their plain forms.
CREATE VIRTUAL TABLE verses_fts USING fts5(
    text,
    content='verses',
    content_rowid='id',
    tokenize='unicode61 remove_diacritics 2'
);

CREATE VIRTUAL TABLE "{vectorTable}" USING vec0(
    verse_id INTEGER PRIMARY KEY,
    translation TEXT PARTITION KEY,
    embedding FLOAT[{dimensions}] distance_metric=cosine
);
"""

let private insertText (conn: SqliteConnection) (translations: Translations.Translation list) =
    use tx = conn.BeginTransaction()

    use translationCmd = conn.CreateCommand()
    translationCmd.Transaction <- tx
    translationCmd.CommandText <- "INSERT INTO translations(id, name, language, license) VALUES(@id, @name, @language, @license)"
    let tId = translationCmd.Parameters.Add("@id", SqliteType.Text)
    let tName = translationCmd.Parameters.Add("@name", SqliteType.Text)
    let tLanguage = translationCmd.Parameters.Add("@language", SqliteType.Text)
    let tLicense = translationCmd.Parameters.Add("@license", SqliteType.Text)

    use verseCmd = conn.CreateCommand()
    verseCmd.Transaction <- tx
    verseCmd.CommandText <- "INSERT OR IGNORE INTO verses(translation, ref, text) VALUES(@t, @ref, @text)"
    let pTranslation = verseCmd.Parameters.Add("@t", SqliteType.Text)
    let pRef = verseCmd.Parameters.Add("@ref", SqliteType.Integer)
    let pText = verseCmd.Parameters.Add("@text", SqliteType.Text)

    for t in translations do
        tId.Value <- t.Id
        tName.Value <- t.Name
        tLanguage.Value <- t.Language
        tLicense.Value <- t.License
        translationCmd.ExecuteNonQuery() |> ignore

        pTranslation.Value <- t.Id
        for rv in OsisParser.parseOsis t.Source do
            match Ref.ofVerse rv.BookOsisId rv.Chapter rv.Verse with
            | Some ref ->
                pRef.Value <- ref
                pText.Value <- rv.Text
                verseCmd.ExecuteNonQuery() |> ignore
            | None -> failwith $"{t.Source}: unknown book {rv.BookOsisId}"

    // Index the text in one pass
    execute conn "INSERT INTO verses_fts(verses_fts) VALUES('rebuild')"
    tx.Commit()

/// Start a new database at path (replacing any file there) holding the translations' text, an empty
/// vector table with the given dimensions, and a build_info table. The returned connection has sqlite-vec loaded.
let create (path: string) (translations: Translations.Translation list) (dimensions: int) : SqliteConnection =
    for suffix in [ ""; "-journal"; "-wal"; "-shm" ] do
        File.Delete(path + suffix)
    Path.GetDirectoryName(Path.GetFullPath path) |> Directory.CreateDirectory |> ignore

    // Pooling off so the file is really closed (and can be moved) when the connection is disposed
    let conn = new SqliteConnection($"Data Source={path};Pooling=False")
    conn.Open()
    loadVec conn
    execute conn "PRAGMA journal_mode=OFF; PRAGMA synchronous=OFF;"
    createSchema conn dimensions
    insertText conn translations
    conn

/// Every verse (id, translation, text), in id order, for embedding
let verses (conn: SqliteConnection) : (int64 * string * string)[] =
    use cmd = conn.CreateCommand()
    cmd.CommandText <- "SELECT id, translation, text FROM verses ORDER BY id"
    use reader = cmd.ExecuteReader()
    [| while reader.Read() do
           reader.GetInt64 0, reader.GetString 1, reader.GetString 2 |]

/// Store embeddings: (verse id, translation, vector)
let insertVectors (conn: SqliteConnection) (rows: (int64 * string * float32[]) seq) =
    use tx = conn.BeginTransaction()
    use cmd = conn.CreateCommand()
    cmd.Transaction <- tx
    cmd.CommandText <- $"""INSERT INTO "{vectorTable}"(verse_id, translation, embedding) VALUES(@id, @t, @embedding)"""
    let id = cmd.Parameters.Add("@id", SqliteType.Integer)
    let translation = cmd.Parameters.Add("@t", SqliteType.Text)
    let embedding = cmd.Parameters.Add("@embedding", SqliteType.Blob)
    for verseId, t, vector in rows do
        id.Value <- verseId
        translation.Value <- t
        embedding.Value <- toBlob (ReadOnlySpan vector)
        cmd.ExecuteNonQuery() |> ignore
    tx.Commit()

let private scalar (conn: SqliteConnection) (sql: string) =
    use cmd = conn.CreateCommand()
    cmd.CommandText <- sql
    cmd.ExecuteScalar()

let verseCount (conn: SqliteConnection) = scalar conn "SELECT COUNT(*) FROM verses" :?> int64

let vectorCount (conn: SqliteConnection) =
    scalar conn $"""SELECT COUNT(*) FROM "{vectorTable}" """ :?> int64

/// Record what the database was built from, then compact it. The result uses a rollback journal rather
/// than WAL, so it can be opened read-only from a directory the app can't write to.
let finish (conn: SqliteConnection) (info: (string * string) list) =
    let all = (Info.formatVersion, string formatVersion) :: (Info.verseCount, string (verseCount conn)) :: info
    use tx = conn.BeginTransaction()
    use cmd = conn.CreateCommand()
    cmd.Transaction <- tx
    cmd.CommandText <- "INSERT OR REPLACE INTO build_info(key, value) VALUES(@k, @v)"
    let k = cmd.Parameters.Add("@k", SqliteType.Text)
    let v = cmd.Parameters.Add("@v", SqliteType.Text)
    for key, value in all do
        k.Value <- key
        v.Value <- value
        cmd.ExecuteNonQuery() |> ignore
    tx.Commit()
    execute conn "INSERT INTO verses_fts(verses_fts) VALUES('optimize')"
    execute conn "PRAGMA journal_mode=DELETE; ANALYZE; VACUUM;"

// ─── Reading ──────────────────────────────────────────────────────────────────

/// The build_info table; empty for a database without one (built before it existed)
let readInfo (conn: SqliteConnection) : Map<string, string> =
    use check = conn.CreateCommand()
    check.CommandText <- "SELECT 1 FROM sqlite_master WHERE type='table' AND name='build_info'"
    if isNull (check.ExecuteScalar()) then
        Map.empty
    else
        use cmd = conn.CreateCommand()
        cmd.CommandText <- "SELECT key, value FROM build_info"
        use reader = cmd.ExecuteReader()
        Map [ while reader.Read() do
                  reader.GetString 0, reader.GetString 1 ]

/// Ids of the translations in the database
let translationIds (conn: SqliteConnection) : string list =
    use cmd = conn.CreateCommand()
    cmd.CommandText <- "SELECT id FROM translations ORDER BY id"
    use reader = cmd.ExecuteReader()
    [ while reader.Read() do
          reader.GetString 0 ]
