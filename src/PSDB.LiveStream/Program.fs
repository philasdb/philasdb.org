module PSDB.LiveStream.Program

open System
open System.Collections.Generic
open System.IO
open System.Net
open System.Net.Http
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Channels
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.StaticFiles
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.FileProviders
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging
open Config
open PSDB.LiveStream.Rtmp.Server
open PSDB.LiveStream.Rtmp.Session
open PSDB.LiveStream.Streams

[<Literal>]
let private CorsPolicy = "AllowedOrigins"

[<Literal>]
let private OutputDirectory = "hls-output"

let resolveHlsUrl (config: Config) (streamPath: string option) =
    if not (String.IsNullOrWhiteSpace config.PublicHlsUrl) then
        Some config.PublicHlsUrl
    else
        match streamPath with
        | Some path when not (String.IsNullOrWhiteSpace path) ->
            let trimmed = path.Trim('/')
            let baseUrl = config.PublicBaseUrl.TrimEnd('/')
            Some $"{baseUrl}/hls/{trimmed}/output.m3u8"
        | _ -> None

let serializeStatus (config: Config) (snapshot: StreamSnapshot) =
    let isLiveStr = if snapshot.IsLive then "true" else "false"
    let hlsUrl = if snapshot.IsLive then resolveHlsUrl config snapshot.StreamPath else None

    let hlsJson =
        match hlsUrl with
        | Some url when not (String.IsNullOrWhiteSpace url) ->
            "\"" + JsonEncodedText.Encode(url).ToString() + "\""
        | _ -> "null"

    let instJson = "\"" + JsonEncodedText.Encode(snapshot.InstanceId).ToString() + "\""
    $"{{\"isLive\":{isLiveStr},\"hlsUrl\":{hlsJson},\"instanceId\":{instJson},\"sequence\":{snapshot.Sequence}}}"

/// Delivers livestream status webhooks sequentially from a channel so updates never arrive out of order.
type WebhookDispatcherService
    (
        config: Config,
        reader: ChannelReader<StreamSnapshot>,
        httpClientFactory: IHttpClientFactory,
        logger: ILogger
    ) =
    inherit BackgroundService()

    override _.ExecuteAsync(stoppingToken: CancellationToken) =
        task {
            if String.IsNullOrWhiteSpace config.WebsiteInternalUrl then
                return ()
            else
                try
                    while! reader.WaitToReadAsync(stoppingToken) do
                        // Coalesce any already-queued superseded events to the latest authoritative state.
                        let mutable latest = ValueNone
                        let mutable next = Unchecked.defaultof<StreamSnapshot>

                        while reader.TryRead(&next) do
                            latest <- ValueSome next

                        match latest with
                        | ValueSome snapshot ->
                            let payload = serializeStatus config snapshot

                            try
                                let client = httpClientFactory.CreateClient("WebsiteWebhook")
                                use req = new HttpRequestMessage(HttpMethod.Post, config.WebsiteInternalUrl)
                                req.Content <- new StringContent(payload, Encoding.UTF8, "application/json")

                                if not (String.IsNullOrWhiteSpace config.InternalWebhookSecret) then
                                    req.Headers.Add("X-Internal-Secret", config.InternalWebhookSecret)

                                use! res = client.SendAsync(req, stoppingToken)

                                if not res.IsSuccessStatusCode then
                                    logger.LogWarning(
                                        "Website livestream webhook returned {StatusCode} for {Url}",
                                        int res.StatusCode,
                                        config.WebsiteInternalUrl
                                    )
                            with
                            | :? OperationCanceledException when stoppingToken.IsCancellationRequested -> ()
                            | ex ->
                                logger.LogWarning(
                                    ex,
                                    "Failed to push livestream status to {Url}",
                                    config.WebsiteInternalUrl
                                )
                        | ValueNone -> ()
                with :? OperationCanceledException when stoppingToken.IsCancellationRequested -> ()
        }

/// Only playlists and segments are served; anything else in the output folder (e.g. *.tmp) is a 404.
let private hlsContentTypes =
    FileExtensionContentTypeProvider(
        Dictionary(
            dict
                [ ".m3u8", "application/vnd.apple.mpegurl"
                  ".ts", "video/mp2t" ],
            StringComparer.OrdinalIgnoreCase
        )
    )

let private setCacheHeaders (context: StaticFileResponseContext) =
    // Playlists change every segment; segment names are unique per stream session, so they can be cached.
    context.Context.Response.Headers.CacheControl <-
        if context.File.Name.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) then
            "no-cache"
        else
            "public, max-age=600"

[<EntryPoint>]
let main args =
    let builder = WebApplication.CreateSlimBuilder(args)
    builder.AddServiceDefaults() |> ignore

    let config = Config.load builder.Configuration
    let outputRoot = Path.Combine(Directory.GetCurrentDirectory(), OutputDirectory)
    Directory.CreateDirectory outputRoot |> ignore

    builder.Services.AddHttpClient("WebsiteWebhook", fun client -> client.Timeout <- TimeSpan.FromSeconds 10.0)
    |> ignore

    let webhookChannel =
        Channel.CreateUnbounded<StreamSnapshot>(UnboundedChannelOptions(SingleReader = true))

    let registry = StreamRegistry(fun snapshot -> webhookChannel.Writer.TryWrite(snapshot) |> ignore)

    builder.Services.AddCors(fun options ->
        options.AddPolicy(
            CorsPolicy,
            fun policy -> policy.WithOrigins(List.toArray config.AllowedOrigins).AllowAnyMethod() |> ignore
        ))
    |> ignore

    builder.Services.AddSingleton<IHostedService>(fun services ->
        let loggers = services.GetRequiredService<ILoggerFactory>()
        let httpFactory = services.GetRequiredService<IHttpClientFactory>()

        new WebhookDispatcherService(
            config,
            webhookChannel.Reader,
            httpFactory,
            loggers.CreateLogger "PSDB.LiveStream.Webhook"
        )
        :> IHostedService)
    |> ignore

    builder.Services.AddSingleton<IHostedService>(fun services ->
        let loggers = services.GetRequiredService<ILoggerFactory>()
        let outputs = HlsOutputs(outputRoot, TimeSpan.FromMinutes 2.0, loggers.CreateLogger "PSDB.LiveStream.Hls")

        new RtmpServer(
            IPEndPoint(IPAddress.Any, config.RtmpPort),
            8,
            defaultSessionOptions config.Password,
            registry,
            outputs,
            loggers.CreateLogger "PSDB.LiveStream.Rtmp"
        )
        :> IHostedService)
    |> ignore

    let app = builder.Build()
    app.UseCors CorsPolicy |> ignore
    app.MapDefaultEndpoints() |> ignore

    app.UseStaticFiles(
        StaticFileOptions(
            FileProvider = new PhysicalFileProvider(outputRoot),
            RequestPath = PathString "/hls",
            ContentTypeProvider = hlsContentTypes,
            OnPrepareResponse = Action<StaticFileResponseContext> setCacheHeaders
        )
    )
    |> ignore

    // JSON written by hand: tiny, and keeps reflection-based serialization out of the NativeAOT build.
    app.MapGet(
        "/api/status",
        RequestDelegate(fun context ->
            context.Response.ContentType <- "application/json; charset=utf-8"
            context.Response.WriteAsync(serializeStatus config (registry.GetSnapshot())))
    )
    |> ignore

    app.MapGet("/healthz", RequestDelegate(fun context -> context.Response.WriteAsync "Healthy"))
    |> ignore

    if
        String.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable "ASPNETCORE_URLS")
        && String.IsNullOrWhiteSpace(builder.Configuration["urls"])
    then
        let port =
            match Environment.GetEnvironmentVariable "PORT" with
            | null -> config.HttpPort
            | raw ->
                match Int32.TryParse raw with
                | true, p when p > 0 -> p
                | _ -> config.HttpPort

        app.Urls.Add $"http://[::]:{port}"

    app.Run()
    0
