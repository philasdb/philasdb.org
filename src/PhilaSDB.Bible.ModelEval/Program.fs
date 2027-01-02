/// Scores an embedding model on Bible search: embeds every KJV verse and each question in
/// eval/questions.json, and checks whether the expected verses come back near the top. Also times the model.
///
/// Usage: PhilaSDB.Bible.ModelEval --model <pin.json> [--questions eval/questions.json]
///          [--translations data/translations.json] [--models-dir .eval-models] [--out eval-results]
/// Writes <out>/<name>.result.json (scores, timings, each question's top results) and <out>/<name>.tokens.json
/// (token ids for sample texts, which eval/check_tokens.py compares with the model's reference tokenizer).
module PhilaSDB.Bible.ModelEval.Program

open System
open System.Diagnostics
open System.IO
open System.Text.Json
open PhilaSDB.Bible
open PhilaSDB.Bible.Embedding

type private Options = { Model: string; Questions: string; Translations: string; ModelsDir: string; Out: string }

let private usage =
    "Usage: PhilaSDB.Bible.ModelEval --model <pin.json> [--questions eval/questions.json] [--translations data/translations.json] [--models-dir .eval-models] [--out eval-results]"

let rec private parseArgs (options: Options) (args: string list) =
    match args with
    | [] -> options
    | "--model" :: path :: rest -> parseArgs { options with Model = path } rest
    | "--questions" :: path :: rest -> parseArgs { options with Questions = path } rest
    | "--translations" :: path :: rest -> parseArgs { options with Translations = path } rest
    | "--models-dir" :: path :: rest -> parseArgs { options with ModelsDir = path } rest
    | "--out" :: path :: rest -> parseArgs { options with Out = path } rest
    | arg :: _ -> failwith $"Unknown argument '{arg}'\n{usage}"

let private log (message: string) = Console.WriteLine message

type private Question = { Query: string; Expected: Set<string> }

let private readQuestions (path: string) =
    use doc = JsonDocument.Parse(File.ReadAllText path)
    [| for q in doc.RootElement.GetProperty("questions").EnumerateArray() ->
           { Query = q.GetProperty("query").GetString()
             Expected = set [ for e in q.GetProperty("expected").EnumerateArray() -> e.GetString() ] } |]

/// Extra dimensions to score at (Matryoshka models), from the pin's alsoEvaluateAt
let private alsoEvaluateAt (pinPath: string) =
    use doc = JsonDocument.Parse(File.ReadAllText pinPath)
    match doc.RootElement.TryGetProperty "alsoEvaluateAt" with
    | true, dims -> [ for d in dims.EnumerateArray() -> d.GetInt32() ]
    | false, _ -> []

/// The first `dims` components, renormalized, so the dot product is cosine similarity
let private truncate (dims: int) (vector: float32[]) =
    let v = vector[.. dims - 1]
    let norm = sqrt (Array.sumBy (fun x -> x * x) v)
    if norm > 0.0f then Array.map (fun x -> x / norm) v else v

let private dot (a: float32[]) (b: float32[]) =
    let mutable sum = 0.0f
    for i in 0 .. a.Length - 1 do
        sum <- sum + a[i] * b[i]
    sum

/// Indexes of the k highest scores, best first
let private topK (k: int) (scores: float32[]) =
    scores |> Array.mapi (fun i s -> struct (s, i)) |> Array.sortByDescending (fun struct (s, _) -> s) |> Array.truncate k
    |> Array.map (fun struct (_, i) -> i)

let private percentile (p: float) (values: float[]) =
    let sorted = Array.sort values
    sorted[min (sorted.Length - 1) (int (p * float sorted.Length))]

let private run (options: Options) =
    task {
        let pin = BibleData.ModelPin.read options.Model
        let modelDir = Path.Combine(options.ModelsDir, pin.Name)
        log $"Model {pin.Name} ({options.Model} -> {modelDir})"
        let! _ = ModelFiles.fetch options.Model modelDir false log
        let fileMb =
            pin.Files
            |> List.map (fun f -> FileInfo(Path.Combine(modelDir, f.Name)))
            |> List.filter _.Exists
            |> List.sumBy _.Length
            |> fun b -> float b / 1048576.0

        let loadStarted = Stopwatch.GetTimestamp()
        use embedder = new OnnxEmbedder(modelDir)
        let iembedder = embedder :> ITextEmbedder
        iembedder.EmbedQueries [| "warm up" |] |> ignore
        let loadMs = Stopwatch.GetElapsedTime(loadStarted).TotalMilliseconds

        // The KJV, as "Book.Chapter.Verse" ids and text
        let kjv =
            BibleData.Translations.read options.Translations
            |> List.find (fun t -> t.Id = "kjv")
        let verses =
            [| for v in OsisParser.parseOsis kjv.Source -> $"{v.BookOsisId}.{v.Chapter}.{v.Verse}", v.Text |]
        log $"Embedding {verses.Length} verses"

        // Sorted by length so each batch is padded as little as possible
        let order = verses |> Array.mapi (fun i (_, text) -> i, embedder.DocumentTokenCount text) |> Array.sortBy snd |> Array.map fst
        let vectors = Array.zeroCreate<float32[]> verses.Length
        let corpusStarted = Stopwatch.GetTimestamp()
        let mutable done' = 0
        for batch in Array.chunkBySize 32 order do
            let embedded = iembedder.EmbedDocuments(batch |> Array.map (fun i -> snd verses[i]))
            Array.iteri (fun j i -> vectors[i] <- embedded[j]) batch
            done' <- done' + batch.Length
            if done' % 2048 < 32 || done' = verses.Length then
                log $"  {done'}/{verses.Length} ({int (Stopwatch.GetElapsedTime(corpusStarted).TotalSeconds)}s)"
        let corpusSeconds = Stopwatch.GetElapsedTime(corpusStarted).TotalSeconds

        // Each question on its own, as the app embeds a search
        let questions = readQuestions options.Questions
        for q in questions do
            for e in q.Expected do
                if not (verses |> Array.exists (fun (id, _) -> id = e)) then failwith $"Unknown verse {e} for '{q.Query}'"
        let queryMs = Array.zeroCreate<float> questions.Length
        let queryVectors =
            questions
            |> Array.mapi (fun i q ->
                let started = Stopwatch.GetTimestamp()
                let v = (iembedder.EmbedQueries [| q.Query |])[0]
                queryMs[i] <- Stopwatch.GetElapsedTime(started).TotalMilliseconds
                v)

        let score (dims: int) =
            let docs = vectors |> Array.map (truncate dims)
            let results =
                questions
                |> Array.mapi (fun i q ->
                    let query = truncate dims queryVectors[i]
                    let top = docs |> Array.map (dot query) |> topK 10 |> Array.map (fun j -> fst verses[j])
                    let rank = top |> Array.tryFindIndex q.Expected.Contains |> Option.map ((+) 1)
                    q, top, rank)
            let n = float questions.Length
            let hitAt k = results |> Array.filter (fun (_, _, r) -> r |> Option.exists (fun r -> r <= k)) |> Array.length |> fun c -> float c / n
            let mrr = results |> Array.sumBy (fun (_, _, r) -> r |> Option.map (fun r -> 1.0 / float r) |> Option.defaultValue 0.0) |> fun s -> s / n
            dims, hitAt 1, hitAt 3, hitAt 10, mrr, results

        let scored = [ pin.Dimensions; yield! alsoEvaluateAt options.Model |> List.filter (fun d -> d < pin.Dimensions) ] |> List.map score

        Directory.CreateDirectory options.Out |> ignore
        let resultPath = Path.Combine(options.Out, $"{pin.Name}.result.json")
        do
            use stream = File.Create resultPath
            use w = new Utf8JsonWriter(stream, JsonWriterOptions(Indented = true))
            w.WriteStartObject()
            w.WriteString("name", pin.Name)
            w.WriteNumber("dimensions", pin.Dimensions)
            w.WriteNumber("fileMb", Math.Round(fileMb, 1))
            w.WriteNumber("loadMs", Math.Round(loadMs))
            w.WriteNumber("versesPerSecond", Math.Round(float verses.Length / corpusSeconds, 1))
            w.WriteNumber("corpusSeconds", Math.Round(corpusSeconds))
            w.WriteNumber("queryMsMedian", Math.Round(percentile 0.5 queryMs, 1))
            w.WriteNumber("queryMsP90", Math.Round(percentile 0.9 queryMs, 1))
            w.WriteNumber("questions", questions.Length)
            w.WriteStartArray("scores")
            for dims, h1, h3, h10, mrr, results in scored do
                w.WriteStartObject()
                w.WriteNumber("dimensions", dims)
                w.WriteNumber("hitAt1", Math.Round(h1, 3))
                w.WriteNumber("hitAt3", Math.Round(h3, 3))
                w.WriteNumber("hitAt10", Math.Round(h10, 3))
                w.WriteNumber("mrrAt10", Math.Round(mrr, 3))
                w.WriteStartArray("questions")
                for q, top, rank in results do
                    w.WriteStartObject()
                    w.WriteString("query", q.Query)
                    match rank with
                    | Some r -> w.WriteNumber("rank", r)
                    | None -> w.WriteNull("rank")
                    w.WriteStartArray("top3")
                    for id in top |> Array.truncate 3 do
                        w.WriteStringValue id
                    w.WriteEndArray()
                    w.WriteEndObject()
                w.WriteEndArray()
                w.WriteEndObject()
            w.WriteEndArray()
            w.WriteEndObject()

        // Token ids for the questions and a sample of verses, as the embedder sees them (with prefixes)
        do
            use stream = File.Create(Path.Combine(options.Out, $"{pin.Name}.tokens.json"))
            use w = new Utf8JsonWriter(stream)
            w.WriteStartArray()
            let write (text: string) (ids: int[]) =
                w.WriteStartObject()
                w.WriteString("text", text)
                w.WriteStartArray("ids")
                for id in ids do
                    w.WriteNumberValue id
                w.WriteEndArray()
                w.WriteEndObject()
            for q in questions do
                write (pin.QueryPrefix + q.Query) (embedder.QueryTokens q.Query)
            for i in 0 .. 151 .. verses.Length - 1 do
                let text = snd verses[i]
                write (pin.DocumentPrefix + text) (embedder.DocumentTokens text)
            w.WriteEndArray()

        log ""
        log $"{pin.Name}: load {loadMs:F0} ms, {float verses.Length / corpusSeconds:F0} verses/s, query median {percentile 0.5 queryMs:F1} ms"
        for dims, h1, h3, h10, mrr, _ in scored do
            log $"  {dims} dims: hit@1 {h1:P0}  hit@3 {h3:P0}  hit@10 {h10:P0}  MRR@10 {mrr:F3}"
        log $"Wrote {resultPath}"
    }

[<EntryPoint>]
let main args =
    try
        let defaults =
            { Model = ""; Questions = "eval/questions.json"; Translations = "data/translations.json"; ModelsDir = ".eval-models"; Out = "eval-results" }
        let options = parseArgs defaults (List.ofArray args)
        if options.Model = "" then failwith usage
        (run options).GetAwaiter().GetResult()
        0
    with ex ->
        eprintfn "Error: %s" ex.Message
        1
