open System
open System.Text.RegularExpressions
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.ResponseCompression
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging
open Microsoft.Extensions.Options
open Oxpecker
open PhilaSDB.Bible
open PhilaSDB.Bible.BibleDb

/// Integer setting: missing falls back to the default, anything else must parse.
/// Configuration is read explicitly because reflection-based binding (Bind, GetValue) isn't trim/AOT safe.
let private configInt (config: IConfiguration) (key: string) (fallback: int) =
    match config[key] with
    | null
    | "" -> fallback
    | text ->
        match Int32.TryParse text with
        | true, value -> value
        | false, _ -> failwith $"Configuration value '{key}' must be an integer, got '{text}'"

// Routes with parameters. Oxpecker's routef finds the handler by reflecting over the closure type, which
// breaks under Native AOT, so these take an ASP.NET route template ("/{book}/{chapter:int}") and pass the
// parameter values to the handler in the order they appear in the template. Named like routef
// (p for placeholders), with FSharp.Core's arity suffix (map/map2) for the two-parameter version.

/// Placeholder names in template order; fails at startup if there aren't as many as the handler takes
let private placeholders (count: int) (template: string) =
    let names = [| for m in Regex.Matches(template, @"\{([^}:=?*]+)") -> m.Groups[1].Value |]
    if names.Length <> count then
        failwith $"Route '{template}' has {names.Length} parameters, but its handler takes {count}"
    names

let private routeValue (ctx: HttpContext) (name: string) = string ctx.Request.RouteValues[name]

let private routep (template: string) (handler: string -> EndpointHandler) =
    let names = placeholders 1 template
    route template (fun ctx -> handler (routeValue ctx names[0]) ctx)

let private routep2 (template: string) (handler: string -> string -> EndpointHandler) =
    let names = placeholders 2 template
    route template (fun ctx -> handler (routeValue ctx names[0]) (routeValue ctx names[1]) ctx)

[<EntryPoint>]
let main args =
    // Microsoft.Data.Sqlite looks for extensions (vec0) in the host's native search directories.
    // A Native AOT executable has no host to set them, so point it at the app directory.
    if String.IsNullOrEmpty(AppContext.GetData "NATIVE_DLL_SEARCH_DIRECTORIES" :?> string) then
        AppContext.SetData("NATIVE_DLL_SEARCH_DIRECTORIES", AppContext.BaseDirectory)

    let builder = WebApplication.CreateBuilder(args)

    builder.AddServiceDefaults() |> ignore

    let connectionString = builder.Configuration.GetConnectionString "BibleDb"
    let bibleSection = builder.Configuration.GetSection "Bible"

    // DatabaseConfig — from ConnectionStrings:BibleDb and Bible:Translation
    builder.Services.AddSingleton(
        Options.Create {
            DatabaseConfig.ConnectionString = connectionString
            Translation = bibleSection["Translation"]
        }) |> ignore

    // VectorSearchConfig — from Bible:VectorTopK
    builder.Services.AddSingleton(
        Options.Create { VectorSearchConfig.TopK = configInt bibleSection "VectorTopK" 0 }) |> ignore


    // SearchConfig — from Bible:FtsPageSize and Bible:FtsMaxResults
    builder.Services.AddSingleton(
        Options.Create {
            SearchConfig.FtsPageSize = configInt bibleSection "FtsPageSize" 0
            FtsMaxResults = configInt bibleSection "FtsMaxResults" 0
        }) |> ignore

    // Search queries are embedded with the model the data builder fetched (pinned in data/model.json), the
    // same one that embedded the verses. Nothing is downloaded at run time; the model loads on first use.
    let modelConfig = { VectorSearch.ModelConfig.ModelPath = bibleSection["ModelPath"] }
    if String.IsNullOrWhiteSpace modelConfig.ModelPath then failwith "Bible:ModelPath must not be empty"
    builder.Services.AddSingleton(Options.Create modelConfig) |> ignore
    builder.Services.AddSingleton<Embedding.ITextEmbedder>(fun _ ->
        new Embedding.OnnxEmbedder(modelConfig.ModelPath) :> Embedding.ITextEmbedder)
    |> ignore

    builder.Services.AddHostedService<VectorSearch.EmbeddingWarmupService>() |> ignore

    // Remote display — sessions live in their own database because bible.db is replaced on every deploy
    let remoteConfig = {
        Remote.RemoteConfig.ConnectionString = builder.Configuration.GetConnectionString "RemoteDb"
        Remote.RemoteConfig.IdleDays = configInt builder.Configuration "Remote:IdleDays" 30
    }
    builder.Services.AddSingleton(Options.Create remoteConfig) |> ignore
    builder.Services.AddSingleton(TimeProvider.System) |> ignore
    builder.Services.AddSingleton<Remote.RemoteStore>(fun _ -> Remote.RemoteStore(remoteConfig.ConnectionString)) |> ignore
    builder.Services.AddSingleton<Remote.RemoteHub>() |> ignore
    builder.Services.AddHostedService<Remote.RemoteCleanupService>() |> ignore
    // Compress pages and Datastar SSE streams. Within one stream the compression window spans events,
    // so repeated whole-element patches shrink to a fraction of their size.
    builder.Services.AddResponseCompression(fun options ->
        // Fly.io terminates TLS so Kestrel sees plain HTTP in production; enable for HTTPS so local runs match
        options.EnableForHttps <- true
        options.Providers.Add<BrotliCompressionProvider>()
        options.Providers.Add<GzipCompressionProvider>()
        options.MimeTypes <- Seq.append ResponseCompressionDefaults.MimeTypes [ "text/event-stream" ])
    |> ignore
    builder.Services.AddRouting() |> ignore
    builder.Services.AddOxpecker() |> ignore

    let app = builder.Build()

    // Validate all configs at startup
    let validate (validator: 'T -> Result<'T, string list>) (opts: IOptions<'T>) =
        match validator opts.Value with
        | Ok _ -> ()
        | Error errs -> failwith (String.concat "; " errs)

    let dbConfig = app.Services.GetRequiredService<IOptions<DatabaseConfig>>()
    validate ConfigValidation.validateDatabaseConfig dbConfig
    validate ConfigValidation.validateSearchConfig (app.Services.GetRequiredService<IOptions<SearchConfig>>())
    validate ConfigValidation.validateVectorSearchConfig (app.Services.GetRequiredService<IOptions<VectorSearchConfig>>())
    validate Remote.validateConfig (app.Services.GetRequiredService<IOptions<Remote.RemoteConfig>>())

    // bible.db is built ahead of time and only read here; one query confirms it's a format this app reads
    let info = BibleDb.checkDatabase dbConfig.Value
    app.Services.GetRequiredService<ILogger<DatabaseConfig>>()
        .LogInformation("Bible database {DataKey} ({Verses} verses), reading {Translation}",
                        info.TryFind BibleData.Info.dataKey |> Option.defaultValue "?",
                        info.TryFind BibleData.Info.verseCount |> Option.defaultValue "?",
                        dbConfig.Value.Translation)
    app.Services.GetRequiredService<Remote.RemoteStore>().Initialize()

    let endpoints =
        [ GET
              [ route "/" Handlers.homeHandler
                route "/passage" Handlers.passageHandler
                route "/passage/sse" Handlers.passageSseHandler
                route "/search" Handlers.searchHandler
                route "/search/sse/more" Handlers.searchMoreSseHandler
                route "/settings" Handlers.settingsHandler
                route "/remote" RemoteHandlers.landingHandler
                route "/remote/preview" RemoteHandlers.previewHandler
                route "/remote/preview-panel" RemoteHandlers.previewPanelHandler
                route "/remote/join" RemoteHandlers.joinPageHandler
                routep "/remote/host/{token}" RemoteHandlers.hostHandler
                routep "/remote/display/{token}" RemoteHandlers.displayHandler
                routep "/remote/display/{token}/stream" RemoteHandlers.displayStreamHandler
                routep "/remote/control/{token}" RemoteHandlers.controlPageHandler
                routep "/remote/control/{token}/stream" RemoteHandlers.controlStreamHandler
                routep "/remote/control/{token}/lookup" RemoteHandlers.lookupHandler
                routep2 "/{book}/{chapter:int}" (fun book chapter -> Handlers.chapterHandler book (int chapter))
                routep "/{book}" Handlers.bookHandler ]
          POST
              [ route "/preferences" Handlers.preferencesHandler
                route "/remote" RemoteHandlers.createHandler
                route "/remote/join" RemoteHandlers.joinHandler
                routep "/remote/host/{token}/display" RemoteHandlers.hostDisplayHandler
                routep "/remote/host/{token}/setup" RemoteHandlers.hostSetupHandler
                routep "/remote/host/{token}/reset" RemoteHandlers.hostResetHandler
                routep "/remote/host/{token}/delete" RemoteHandlers.hostDeleteHandler
                routep2 "/remote/control/{token}/{action}" RemoteHandlers.commandHandler ] ]

    app.UseResponseCompression() |> ignore
    Views.Assets.init app.Environment.WebRootPath
    app.UseStaticFiles(
        StaticFileOptions(
            OnPrepareResponse =
                fun file ->
                    // Versioned links change whenever the file does; anything else is checked with the server each time
                    file.Context.Response.Headers.CacheControl <-
                        if file.Context.Request.Query.ContainsKey "v" then "public, max-age=31536000, immutable"
                        else "no-cache"))
    |> ignore
    app.UseRouting() |> ignore
    app.Use(Default.exceptionMiddleware) |> ignore
    app.UseOxpecker(endpoints) |> ignore
    app.Run(Default.notFoundHandler) |> ignore

    app.Run()

    0
