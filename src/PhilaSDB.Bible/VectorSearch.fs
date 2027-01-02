module PhilaSDB.Bible.VectorSearch

open System
open System.Diagnostics
open System.IO
open System.Threading
open System.Threading.Tasks
open Microsoft.Data.Sqlite
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging
open Microsoft.Extensions.Options
open PhilaSDB.Bible.Domain
open PhilaSDB.Bible.BibleDb
open PhilaSDB.Bible.Embedding

// Semantic search uses the sqlite-vec extension directly: one vec0 virtual table in bible.db holding an
// embedding per verse, keyed by verses.id and partitioned by translation, joined back to verses for the text.
// The data builder (PhilaSDB.Bible.DataBuilder) embeds every verse ahead of time with a pinned model;
// at run time only search queries are embedded, with that same model loaded from a local directory.

[<CLIMutable>]
type ModelConfig = { ModelPath: string }

/// Loads the embedding model once the server is up, so the first search doesn't wait for it, after checking
/// it is the model the stored verse embeddings came from (otherwise query and verse vectors don't compare).
/// A failure stops the app, like any BackgroundService failure.
type EmbeddingWarmupService
    (
        logger: ILogger<EmbeddingWarmupService>,
        services: IServiceProvider,
        dbConfig: IOptions<DatabaseConfig>,
        modelConfig: IOptions<ModelConfig>
    ) =
    inherit BackgroundService()

    override _.ExecuteAsync(_ct: CancellationToken) =
        task {
            // Let startup finish before doing anything
            do! Task.Yield()

            let pinPath = Path.Combine(modelConfig.Value.ModelPath, BibleData.ModelPin.fileName)
            let model = BibleData.ModelPin.read pinPath
            let fingerprint = BibleData.ModelPin.fingerprint pinPath modelConfig.Value.ModelPath model
            let indexSha =
                use conn = createReadOnlyConnection dbConfig.Value
                BibleData.readInfo conn |> Map.tryFind BibleData.Info.modelFingerprint |> Option.defaultValue "(none)"
            if fingerprint <> indexSha then
                failwith $"The model in {modelConfig.Value.ModelPath} (fingerprint {fingerprint}) isn't the one bible.db was built with (fingerprint {indexSha}). Rebuild the data with scripts/build-data.sh."

            let started = Stopwatch.GetTimestamp()
            let embedder = services.GetRequiredService<ITextEmbedder>()
            embedder.EmbedQueries [| "warm up" |] |> ignore
            logger.LogInformation("Embedding model loaded in {Elapsed} ms", int (Stopwatch.GetElapsedTime(started).TotalMilliseconds))
        }

/// The topK verses of the translation nearest to an embedding, closest first
let searchByVector (bible: Bible) (vector: float32[]) (topK: int) : SearchResult list =
    // sqlite-vec resolves the KNN query (MATCH + k, within the translation's partition) on the virtual
    // table alone, then the CTE joins the text
    use cmd =
        bible.Command
            $"""WITH matches AS (
    SELECT verse_id, distance FROM "{BibleData.vectorTable}"
    WHERE embedding MATCH @vector AND k = @k AND translation = @translation
)
SELECT v.ref, v.text
FROM matches m JOIN verses v ON v.id = m.verse_id
ORDER BY m.distance"""
    cmd.Parameters.Add("@vector", SqliteType.Blob).Value <- BibleData.toBlob (ReadOnlySpan vector)
    cmd.Parameters.AddWithValue("@k", topK) |> ignore
    use reader = cmd.ExecuteReader()
    [ while reader.Read() do
          let ref = reader.GetInt64 0
          let name = bookName (BibleData.Ref.book ref)
          let chapter = BibleData.Ref.chapter ref
          let verse = BibleData.Ref.verse ref
          { BookName = name
            Chapter = chapter
            Verse = verse
            Text = reader.GetString 1
            Reference = $"{name} {chapter}:{verse}" } ]

/// Search for semantically similar verses.
let search (services: IServiceProvider) (query: string) (topK: int) : Task<SearchResult list> =
    if String.IsNullOrWhiteSpace(query) then
        Task.FromResult []
    else
        let vector = services.GetRequiredService<ITextEmbedder>().EmbedQueries([| query |])[0]
        use bible = openBible (services.GetRequiredService<IOptions<DatabaseConfig>>().Value)
        BibleData.loadVec bible.Connection
        Task.FromResult(searchByVector bible vector topK)
