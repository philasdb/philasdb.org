module PhilaSDB.Bible.EndToEnd.BibleApp

open System
open System.IO
open System.Threading.Tasks
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.Mvc.Testing
open Microsoft.AspNetCore.TestHost
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.DependencyInjection.Extensions
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Options
open Microsoft.Playwright
open Xunit
open PhilaSDB.Bible

/// Stands in for the ONNX model, which tests don't fetch: every text embeds to the same vector, and the
/// vector table is empty, so semantic search returns nothing and word search still works
type private FakeEmbedder() =
    interface Embedding.ITextEmbedder with
        member _.Dimensions = 384
        member _.EmbedQueries texts = texts |> Array.map (fun _ -> Array.zeroCreate 384)
        member _.EmbedDocuments texts = texts |> Array.map (fun _ -> Array.zeroCreate 384)
        member _.Dispose() = ()

/// The real app on Kestrel with throwaway databases. Any public type from the app's assembly
/// identifies it as the entry point; F# modules (like Program) aren't usable as type arguments.
type BibleAppFactory() =
    inherit WebApplicationFactory<Remote.RemoteStore>()

    let dataDir = Path.Combine(Path.GetTempPath(), $"bible-e2e-{Guid.NewGuid():N}")

    do
        Directory.CreateDirectory dataDir |> ignore
        // Program.fs reads these before Build(), so they must be environment variables, not test settings
        Environment.SetEnvironmentVariable("ConnectionStrings__BibleDb", $"""Data Source={Path.Combine(dataDir, "bible.db")}""")
        Environment.SetEnvironmentVariable("ConnectionStrings__RemoteDb", $"""Data Source={Path.Combine(dataDir, "remote.db")}""")
        // The real text with an empty vector table: building the embeddings needs the model, and the
        // stand-in embedder makes semantic search return nothing anyway
        let translations = BibleData.Translations.read (Path.Combine(AppContext.BaseDirectory, "data", "translations.json"))
        let conn = BibleData.create (Path.Combine(dataDir, "bible.db")) translations 384
        BibleData.finish conn []
        conn.Dispose()

    override _.ConfigureWebHost(builder: IWebHostBuilder) =
        builder.ConfigureTestServices(fun services ->
            services.RemoveAll<Embedding.ITextEmbedder>() |> ignore
            services.AddSingleton<Embedding.ITextEmbedder>(new FakeEmbedder()) |> ignore
            // No model to load or check
            let warmup = services |> Seq.find (fun d -> d.ImplementationType = typeof<VectorSearch.EmbeddingWarmupService>)
            services.Remove warmup |> ignore)
        |> ignore

    override _.Dispose(disposing) =
        base.Dispose disposing
        try Directory.Delete(dataDir, true) with _ -> ()

/// One app and one browser shared by every test in the collection
type BibleAppFixture() =
    let factory = new BibleAppFactory()
    let mutable playwright: IPlaywright = null
    let mutable browser: IBrowser = null

    member _.BaseUrl = factory.ClientOptions.BaseAddress.ToString().TrimEnd('/')
    member _.Browser = browser
    member _.Services = factory.Services

    interface IAsyncLifetime with
        member this.InitializeAsync() =
            task {
                factory.UseKestrel(0)
                factory.StartServer()

                let! pw = Playwright.CreateAsync()
                playwright <- pw
                // Optional: point at a preinstalled Chromium when Playwright's own download isn't available
                let executable = Environment.GetEnvironmentVariable "E2E_CHROMIUM_PATH"
                let options = BrowserTypeLaunchOptions()
                if not (String.IsNullOrEmpty executable) then options.ExecutablePath <- executable
                let! b = playwright.Chromium.LaunchAsync(options)
                browser <- b
            }
            |> ValueTask

        member _.DisposeAsync() =
            task {
                if not (isNull browser) then do! browser.DisposeAsync()
                if not (isNull playwright) then playwright.Dispose()
                do! factory.DisposeAsync()
            }
            |> ValueTask

[<CollectionDefinition("app")>]
type AppCollection() =
    interface ICollectionFixture<BibleAppFixture>
