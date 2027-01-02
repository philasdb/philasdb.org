/// Builds bible.db ahead of time, so the app does no data work when it starts:
///   1. fetches the embedding model pinned in data/model.json (skipped when the files are already there)
///   2. skips the rest if <out>/bible.db was built from the same inputs (the data key)
///   3. parses each translation in data/translations.json, embeds every verse and writes <out>/bible.db
///
/// Usage: PhilaSDB.Bible.DataBuilder [--translations data/translations.json] [--model-pin data/model.json] [--out .data] [--force]
/// Output: <out>/bible.db and <out>/model/ (all pinned model files and a copy of the pin), what the app needs.
module PhilaSDB.Bible.DataBuilder.Program

open System
open System.Diagnostics
open System.IO
open System.Security.Cryptography
open System.Text
open Microsoft.Data.Sqlite
open PhilaSDB.Bible
open PhilaSDB.Bible.Embedding

type private Options = { Translations: string; ModelPin: string; Out: string; Force: bool }

let private usage =
    "Usage: PhilaSDB.Bible.DataBuilder [--translations data/translations.json] [--model-pin data/model.json] [--out .data] [--force]"

let rec private parseArgs (options: Options) (args: string list) =
    match args with
    | [] -> options
    | "--translations" :: path :: rest -> parseArgs { options with Translations = path } rest
    | "--model-pin" :: path :: rest -> parseArgs { options with ModelPin = path } rest
    | "--out" :: path :: rest -> parseArgs { options with Out = path } rest
    | "--force" :: rest -> parseArgs { options with Force = true } rest
    | arg :: _ -> failwith $"Unknown argument '{arg}'\n{usage}"

let private log (message: string) = Console.WriteLine message

let private hex (bytes: byte[]) = Convert.ToHexStringLower bytes

let private sha256File = ModelFiles.sha256File

// ─── Data key ─────────────────────────────────────────────────────────────────

/// Everything bible.db is built from: the format, the builder and data library source, the translations
/// (manifest and sources) and the model
let private dataKey (translationsPath: string) (translations: BibleData.Translations.Translation list) (pinPath: string) =
    let lines = [
        $"format={BibleData.formatVersion}"
        yield! Sources.hashes |> Array.sort |> Array.map (fun line -> "source:" + line)
        $"translations={sha256File translationsPath}"
        for t in translations do
            $"translation:{t.Id}={sha256File t.Source}"
        $"model-pin={sha256File pinPath}"
    ]
    hex (SHA256.HashData(Encoding.UTF8.GetBytes(String.Join("\n", lines))))

let private existingKey (dbPath: string) =
    if File.Exists dbPath then
        try
            use conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False")
            conn.Open()
            BibleData.readInfo conn |> Map.tryFind BibleData.Info.dataKey
        with _ -> None
    else
        None

// ─── Build ────────────────────────────────────────────────────────────────────

/// Embed every verse. Batches are padded to their longest verse, so verses are sorted by length first and
/// each batch is nearly all text, no padding.
let private embedVerses (conn: SqliteConnection) (embedder: OnnxEmbedder) =
    let maxTokens = embedder.Model.MaxTokens
    let verses =
        BibleData.verses conn
        |> Array.map (fun (id, translation, text) ->
            let count = embedder.DocumentTokenCount text
            if count > maxTokens then
                failwith $"A {translation} verse has {count} tokens, more than maxTokens ({maxTokens}) in the model pin: {text}"
            count, (id, translation, text))
        |> Array.sortBy fst
        |> Array.map snd

    let started = Stopwatch.GetTimestamp()
    let mutable done' = 0
    for batch in Array.chunkBySize 64 verses do
        let vectors = (embedder :> ITextEmbedder).EmbedDocuments(batch |> Array.map (fun (_, _, text) -> text))
        BibleData.insertVectors conn (Array.map2 (fun (id, translation, _) v -> id, translation, v) batch vectors)
        done' <- done' + batch.Length
        if done' % 4096 < 64 || done' = verses.Length then
            log $"  {done'}/{verses.Length} ({int (Stopwatch.GetElapsedTime(started).TotalSeconds)}s)"
    verses.Length

let private build (dbPath: string) (translations: BibleData.Translations.Translation list) (modelDir: string) (model: BibleData.ModelPin.Model) (key: string) =
    let partial = dbPath + ".partial"
    log $"""Parsing {translations |> List.map _.Id |> String.concat ", "}"""
    let conn = BibleData.create partial translations model.Dimensions
    try
        log $"  {BibleData.verseCount conn} verses"
        log "Embedding verses"
        use embedder = new OnnxEmbedder(modelDir)
        let count = embedVerses conn embedder
        let vectorCount = BibleData.vectorCount conn
        if vectorCount <> int64 count then
            failwith $"{vectorCount} embeddings for {count} verses"
        let fingerprint = BibleData.ModelPin.fingerprint (Path.Combine(modelDir, BibleData.ModelPin.fileName)) modelDir model
        BibleData.finish conn [ BibleData.Info.dataKey, key; BibleData.Info.modelFingerprint, fingerprint ]
    finally
        conn.Dispose()
    File.Move(partial, dbPath, overwrite = true)
    log $"Wrote {dbPath} ({FileInfo(dbPath).Length / 1024L / 1024L} MB)"

let private run (options: Options) =
    task {
        let modelDir = Path.Combine(options.Out, "model")
        log $"Model ({options.ModelPin} -> {modelDir})"
        // Every file must be pinned: the data is built only from known model files
        let! model = ModelFiles.fetch options.ModelPin modelDir true log

        let translations = BibleData.Translations.read options.Translations
        for t in translations do
            if not (File.Exists t.Source) then failwith $"{t.Id}: {t.Source} not found"

        let key = dataKey options.Translations translations options.ModelPin
        let dbPath = Path.Combine(options.Out, "bible.db")
        if not options.Force && existingKey dbPath = Some key then
            log $"{dbPath} is up to date (data key {key})"
        else
            log $"Building {dbPath} (data key {key})"
            build dbPath translations modelDir model key
    }

[<EntryPoint>]
let main args =
    // Microsoft.Data.Sqlite looks for extensions (vec0) in the host's native search directories.
    // A Native AOT executable has no host to set them, so point it at the app directory.
    if String.IsNullOrEmpty(AppContext.GetData "NATIVE_DLL_SEARCH_DIRECTORIES" :?> string) then
        AppContext.SetData("NATIVE_DLL_SEARCH_DIRECTORIES", AppContext.BaseDirectory)

    try
        let defaults = { Translations = "data/translations.json"; ModelPin = "data/model.json"; Out = ".data"; Force = false }
        let options = parseArgs defaults (List.ofArray args)
        for path in [ options.Translations; options.ModelPin ] do
            if not (File.Exists path) then
                failwith $"{path} not found (run from the repository root, or pass its path)\n{usage}"
        (run options).GetAwaiter().GetResult()
        0
    with ex ->
        eprintfn "Error: %s" ex.Message
        1
