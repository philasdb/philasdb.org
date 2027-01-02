open System
open System.IO
open System.IO.Compression
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.ResponseCompression
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging
open Oxpecker
open PhilaSDB.Web
open PhilaSDB.Web.BulletinService
open PhilaSDB.Web.Domain
open PhilaSDB.Web.LivestreamState
open PhilaSDB.Web.OsisBible
open PhilaSDB.Web.SermonService

[<EntryPoint>]
let main args =
    let builder = WebApplication.CreateBuilder(args)

    builder.AddServiceDefaults() |> ignore

    let getEnvOrConfig (envKey: string) (configKey: string) (fallback: string) =
        let envVal = Environment.GetEnvironmentVariable(envKey)
        if not (String.IsNullOrWhiteSpace(envVal)) then
            envVal
        else
            let cfgVal = builder.Configuration[configKey]
            if not (String.IsNullOrWhiteSpace(cfgVal)) then cfgVal else fallback

    let websiteConfig: WebsiteConfig =
        { YouTubeApiKey = getEnvOrConfig "YOUTUBE_API_KEY" "Website:YouTubeApiKey" ""
          YouTubeChannelId = getEnvOrConfig "YOUTUBE_CHANNEL_ID" "Website:YouTubeChannelId" "UCtQ_XJELDHnjEolMjmIVpHw"
          InternalWebhookSecret = getEnvOrConfig "INTERNAL_WEBHOOK_SECRET" "Website:InternalWebhookSecret" ""
          DefaultHlsUrl =
            getEnvOrConfig
                "DEFAULT_HLS_URL"
                "Website:DefaultHlsUrl"
                "https://psdb-livestream.fly.dev/hls/live/demo/output.m3u8"
          LivestreamInternalUrl = getEnvOrConfig "LIVESTREAM_INTERNAL_URL" "Website:LivestreamInternalUrl" ""
          BibleBaseUrl = getEnvOrConfig "BIBLE_BASE_URL" "Website:BibleBaseUrl" "https://bible.philasdb.org" }

    let dataDir = Path.Combine(AppContext.BaseDirectory, "Data")
    let osisPath = Path.Combine(dataDir, "eng-kjv.osis.xml")

    builder.Services.AddResponseCompression(fun options ->
        options.EnableForHttps <- true
        options.Providers.Add<BrotliCompressionProvider>()
        options.Providers.Add<GzipCompressionProvider>()
        options.MimeTypes <-
            ResponseCompressionDefaults.MimeTypes
            |> Seq.filter (fun m -> not (m.Equals("text/event-stream", StringComparison.OrdinalIgnoreCase))))
    |> ignore

    builder.Services.Configure<BrotliCompressionProviderOptions>(fun (options: BrotliCompressionProviderOptions) ->
        options.Level <- CompressionLevel.Optimal)
    |> ignore

    builder.Services.Configure<GzipCompressionProviderOptions>(fun (options: GzipCompressionProviderOptions) ->
        options.Level <- CompressionLevel.Optimal)
    |> ignore

    builder.Services.AddRouting() |> ignore
    builder.Services.AddOxpecker() |> ignore
    builder.Services.AddHttpClient("YouTube") |> ignore
    builder.Services.AddHttpClient("LivestreamSync") |> ignore
    builder.Services.AddSingleton<WebsiteConfig>(websiteConfig) |> ignore
    builder.Services.AddSingleton<OsisBibleStore>(fun _ -> OsisBibleStore(osisPath)) |> ignore

    builder.Services.AddSingleton<BulletinStore>(fun sp ->
        BulletinStore(dataDir, sp.GetRequiredService<ILogger<BulletinStore>>()))
    |> ignore

    builder.Services.AddSingleton<SermonService>(fun sp ->
        SermonService(
            sp.GetRequiredService<System.Net.Http.IHttpClientFactory>(),
            sp.GetRequiredService<WebsiteConfig>(),
            sp.GetRequiredService<ILogger<SermonService>>()
        ))
    |> ignore
    builder.Services.AddSingleton<LivestreamStateService>() |> ignore
    builder.Services.AddHostedService<LivestreamStartupSyncService>() |> ignore

    let app = builder.Build()

    let endpoints =
        [ GET
              [ route "/" Handlers.homeHandler
                route "/about" Handlers.aboutHandler
                route "/giving" Handlers.givingHandler
                route "/sermons" Handlers.sermonsHandler
                route "/livestream" Handlers.livestreamHandler
                route "/livestream/events" Handlers.livestreamEventsHandler
                route "/bulletin" Handlers.latestBulletinHandler
                route "/bulletin/archive" Handlers.bulletinArchiveHandler
                route "/bulletin/{date}" Handlers.bulletinByDateHandler
                route "/concert/2025" Handlers.concert2025Handler
                route "/concert/2025/menu" Handlers.concert2025MenuHandler
                route "/concert/2026" Handlers.concert2026Handler
                route "/tyler-gahagan" Handlers.tylerGahaganHandler
                route "/healthz" Handlers.healthzHandler ]
          POST [ route "/internal/livestream" Handlers.internalLivestreamWebhookHandler ] ]

    let staticFileOptions = StaticFileOptions()

    staticFileOptions.OnPrepareResponse <-
        fun ctx ->
            let headers = ctx.Context.Response.Headers
            let path = ctx.Context.Request.Path.Value

            let isImmutableAsset =
                ctx.Context.Request.Query.ContainsKey("v")
                || (not (isNull path)
                    && (path.StartsWith("/css/", StringComparison.OrdinalIgnoreCase)
                        || path.StartsWith("/js/", StringComparison.OrdinalIgnoreCase)
                        || path.StartsWith("/images/", StringComparison.OrdinalIgnoreCase)))

            if isImmutableAsset then
                headers.CacheControl <- "public, max-age=31536000, immutable"
            else
                headers.CacheControl <- "public, max-age=604800"

    app.UseResponseCompression() |> ignore
    app.UseStaticFiles(staticFileOptions) |> ignore
    app.UseRouting() |> ignore
    app.UseOxpecker(endpoints) |> ignore

    app.Run()
    0
