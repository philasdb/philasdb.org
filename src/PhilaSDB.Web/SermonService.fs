module PhilaSDB.Web.SermonService

open System
open System.Collections.Generic
open System.Net
open System.Net.Http
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.Logging
open PhilaSDB.Web.Domain

type SermonResult =
    { Sermons: SermonItem list
      ErrorMessage: string option }

type SermonService
    (
        httpClientFactory: IHttpClientFactory,
        config: WebsiteConfig,
        logger: ILogger<SermonService>,
        cacheTtl: TimeSpan,
        failureBackoff: TimeSpan
    ) =
    let cacheLock = new SemaphoreSlim(1, 1)
    let mutable cachedSermons: SermonItem list option = None
    let mutable cachedAt: DateTimeOffset = DateTimeOffset.MinValue
    let mutable retryAfter: DateTimeOffset = DateTimeOffset.MinValue

    let parseSearchItems (json: string) : SermonItem list =
        use doc = JsonDocument.Parse(json)
        let mutable itemsEl = Unchecked.defaultof<JsonElement>

        if not (doc.RootElement.TryGetProperty("items", &itemsEl)) || itemsEl.ValueKind <> JsonValueKind.Array then
            []
        else
            itemsEl.EnumerateArray()
            |> Seq.choose (fun item ->
                let mutable idEl = Unchecked.defaultof<JsonElement>
                let mutable snippetEl = Unchecked.defaultof<JsonElement>

                if item.TryGetProperty("id", &idEl) && item.TryGetProperty("snippet", &snippetEl) then
                    let mutable videoIdEl = Unchecked.defaultof<JsonElement>
                    let mutable titleEl = Unchecked.defaultof<JsonElement>
                    let mutable publishedEl = Unchecked.defaultof<JsonElement>
                    let mutable thumbsEl = Unchecked.defaultof<JsonElement>

                    if
                        idEl.TryGetProperty("videoId", &videoIdEl)
                        && snippetEl.TryGetProperty("title", &titleEl)
                        && snippetEl.TryGetProperty("publishedAt", &publishedEl)
                    then
                        let videoId = videoIdEl.GetString()
                        let title = WebUtility.HtmlDecode(titleEl.GetString() |> Option.ofObj |> Option.defaultValue "")
                        let publishedStr = publishedEl.GetString() |> Option.ofObj |> Option.defaultValue ""

                        let thumbnailUrl =
                            if snippetEl.TryGetProperty("thumbnails", &thumbsEl) then
                                let mutable highEl = Unchecked.defaultof<JsonElement>
                                let mutable urlEl = Unchecked.defaultof<JsonElement>

                                if thumbsEl.TryGetProperty("high", &highEl) && highEl.TryGetProperty("url", &urlEl) then
                                    urlEl.GetString() |> Option.ofObj |> Option.defaultValue ""
                                else
                                    ""
                            else
                                ""

                        match DateTimeOffset.TryParse(publishedStr) with
                        | true, publishedAt when not (String.IsNullOrWhiteSpace(videoId)) ->
                            Some
                                { VideoId = videoId
                                  Title = title
                                  PublishedAt = publishedAt
                                  ThumbnailUrl = thumbnailUrl }
                        | _ -> None
                    else
                        None
                else
                    None)
            |> Seq.toList

    let fetchFromYouTubeAsync (ct: CancellationToken) : Task<SermonItem list> =
        task {
            let client = httpClientFactory.CreateClient("YouTube")
            let encodedKey = Uri.EscapeDataString(config.YouTubeApiKey)
            let encodedChannel = Uri.EscapeDataString(config.YouTubeChannelId)

            let baseUrl =
                $"https://content-youtube.googleapis.com/youtube/v3/search?type=video&order=date&channelId={encodedChannel}&maxResults=50&part=snippet&key={encodedKey}"

            let livestreamsUrl = baseUrl + "&eventType=completed"
            let uploadsUrl = baseUrl

            let t1 = client.GetStringAsync(livestreamsUrl, ct)
            let t2 = client.GetStringAsync(uploadsUrl, ct)
            let! responses = Task.WhenAll(t1, t2)

            let seen = HashSet<string>(StringComparer.Ordinal)
            let combined = ResizeArray<SermonItem>()

            for json in responses do
                for item in parseSearchItems json do
                    if seen.Add(item.VideoId) then
                        combined.Add(item)

            return
                combined
                |> Seq.sortByDescending (fun s -> s.PublishedAt)
                |> Seq.toList
        }

    new(httpClientFactory: IHttpClientFactory, config: WebsiteConfig, logger: ILogger<SermonService>) =
        SermonService(httpClientFactory, config, logger, TimeSpan.FromMinutes(20.0), TimeSpan.FromMinutes(2.0))

    member _.GetSermonsAsync(ct: CancellationToken) : Task<SermonResult> =
        let fallbackResult () =
            match cachedSermons with
            | Some (_ :: _ as stale) -> { Sermons = stale; ErrorMessage = None }
            | Some []
            | None ->
                { Sermons = []
                  ErrorMessage = Some "Unable to load sermons right now. Please visit our YouTube channel." }

        task {
            let now = DateTimeOffset.UtcNow

            match cachedSermons with
            | Some sermons when (now - cachedAt) < cacheTtl ->
                return { Sermons = sermons; ErrorMessage = None }
            | _ when now < retryAfter ->
                return fallbackResult ()
            | _ ->
                if String.IsNullOrWhiteSpace(config.YouTubeApiKey) then
                    logger.LogWarning("YOUTUBE_API_KEY is not configured; returning empty sermons list.")
                    return
                        { Sermons = cachedSermons |> Option.defaultValue []
                          ErrorMessage = Some "Sermons are temporarily unavailable. Please visit our YouTube channel." }
                else
                    do! cacheLock.WaitAsync(ct)
                    try
                        let now2 = DateTimeOffset.UtcNow

                        match cachedSermons with
                        | Some sermons when (now2 - cachedAt) < cacheTtl ->
                            return { Sermons = sermons; ErrorMessage = None }
                        | _ when now2 < retryAfter ->
                            return fallbackResult ()
                        | _ ->
                            try
                                let! fresh = fetchFromYouTubeAsync ct
                                cachedSermons <- Some fresh
                                cachedAt <- DateTimeOffset.UtcNow
                                retryAfter <- DateTimeOffset.MinValue
                                return { Sermons = fresh; ErrorMessage = None }
                            with ex when not (ex :? OperationCanceledException && ct.IsCancellationRequested) ->
                                retryAfter <- DateTimeOffset.UtcNow + failureBackoff
                                logger.LogError(
                                    ex,
                                    "Failed to fetch sermons from YouTube API; backing off for {Minutes} minutes",
                                    failureBackoff.TotalMinutes
                                )

                                return fallbackResult ()
                    finally
                        cacheLock.Release() |> ignore
        }
