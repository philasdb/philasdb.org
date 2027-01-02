module PhilaSDB.Web.Handlers

open System
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Microsoft.AspNetCore.Http
open Oxpecker
open Oxpecker.ViewEngine
open PhilaSDB.Web.BulletinService
open PhilaSDB.Web.Domain
open PhilaSDB.Web.LivestreamState
open PhilaSDB.Web.OsisBible
open PhilaSDB.Web.SermonService
open PhilaSDB.Web.Views
open StarFederation.Datastar.FSharp

let private getState (ctx: HttpContext) = ctx.GetService<LivestreamStateService>()
let private getConfig (ctx: HttpContext) = ctx.GetService<WebsiteConfig>()
let private getBulletins (ctx: HttpContext) = ctx.GetService<BulletinStore>()
let private getBible (ctx: HttpContext) = ctx.GetService<OsisBibleStore>()
let private getSermons (ctx: HttpContext) = ctx.GetService<SermonService>()

let homeHandler: EndpointHandler =
    fun ctx ->
        let status = (getState ctx).GetStatus()
        ctx.WriteHtmlView(Pages.homePage status)

let aboutHandler: EndpointHandler =
    fun ctx ->
        let status = (getState ctx).GetStatus()
        ctx.WriteHtmlView(Pages.aboutPage status)

let givingHandler: EndpointHandler =
    fun ctx ->
        let status = (getState ctx).GetStatus()
        ctx.WriteHtmlView(Pages.givingPage status)

let sermonsHandler: EndpointHandler =
    fun ctx ->
        task {
            let status = (getState ctx).GetStatus()
            let! result = (getSermons ctx).GetSermonsAsync(ctx.RequestAborted)
            return! ctx.WriteHtmlView(Pages.sermonsPage status result)
        }

let livestreamHandler: EndpointHandler =
    fun ctx ->
        let status = (getState ctx).GetStatus()
        ctx.WriteHtmlView(Pages.livestreamPage status)

let latestBulletinHandler: EndpointHandler =
    fun ctx ->
        let status = (getState ctx).GetStatus()
        let config = getConfig ctx
        let store = getBulletins ctx
        let bible = getBible ctx
        ctx.WriteHtmlView(BulletinViews.latestBulletinPage status config.BibleBaseUrl bible store (store.GetLatest()))

let bulletinArchiveHandler: EndpointHandler =
    fun ctx ->
        let status = (getState ctx).GetStatus()
        let store = getBulletins ctx
        ctx.WriteHtmlView(BulletinViews.bulletinArchivePage status (store.GetAll()))

let bulletinByDateHandler: EndpointHandler =
    fun ctx ->
        let date =
            match ctx.Request.RouteValues.TryGetValue("date") with
            | true, v when not (isNull v) -> string v
            | _ -> ""

        let config = getConfig ctx
        let store = getBulletins ctx
        let bible = getBible ctx

        match store.TryGetByDate(date) with
        | Some bulletin -> ctx.WriteHtmlView(BulletinViews.standaloneBulletinPage config.BibleBaseUrl bible store bulletin)
        | None ->
            ctx.SetStatusCode(StatusCodes.Status404NotFound)
            ctx.WriteText("Bulletin not found")

let concert2025Handler: EndpointHandler =
    fun ctx ->
        let status = (getState ctx).GetStatus()
        ctx.WriteHtmlView(Pages.concert2025Page status)

let concert2025MenuHandler: EndpointHandler =
    fun ctx -> ctx.WriteHtmlView(Pages.concert2025MenuPage ())

let concert2026Handler: EndpointHandler =
    fun ctx ->
        let status = (getState ctx).GetStatus()
        ctx.WriteHtmlView(Pages.concert2026Page status)

let tylerGahaganHandler: EndpointHandler =
    fun ctx ->
        let status = (getState ctx).GetStatus()
        ctx.WriteHtmlView(Pages.tylerGahaganPage status)

let private jsonString (value: string) =
    "\"" + JsonEncodedText.Encode(value).ToString() + "\""

let private constantTimeEquals (a: string) (b: string) =
    let bytesA = Encoding.UTF8.GetBytes(a)
    let bytesB = Encoding.UTF8.GetBytes(b)
    CryptographicOperations.FixedTimeEquals(bytesA, bytesB)

let internalLivestreamWebhookHandler: EndpointHandler =
    fun ctx ->
        task {
            let config = getConfig ctx

            if String.IsNullOrWhiteSpace(config.InternalWebhookSecret) then
                ctx.SetStatusCode(StatusCodes.Status503ServiceUnavailable)
                return! ctx.WriteText("Webhook secret not configured")
            else
                let provided =
                    match ctx.Request.Headers.TryGetValue("X-Internal-Secret") with
                    | true, values -> values.ToString()
                    | false, _ -> ""

                if not (constantTimeEquals provided config.InternalWebhookSecret) then
                    ctx.SetStatusCode(StatusCodes.Status401Unauthorized)
                    return! ctx.WriteText("Unauthorized")
                else
                    try
                        use! doc = JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken = ctx.RequestAborted)
                        let mutable isLiveEl = Unchecked.defaultof<JsonElement>

                        if
                            not (doc.RootElement.TryGetProperty("isLive", &isLiveEl))
                            || (isLiveEl.ValueKind <> JsonValueKind.True && isLiveEl.ValueKind <> JsonValueKind.False)
                        then
                            ctx.SetStatusCode(StatusCodes.Status400BadRequest)
                            return! ctx.WriteText("Missing boolean 'isLive' field")
                        else
                            let isLive = isLiveEl.GetBoolean()
                            let mutable hlsEl = Unchecked.defaultof<JsonElement>

                            let hlsUrl =
                                if
                                    doc.RootElement.TryGetProperty("hlsUrl", &hlsEl)
                                    && hlsEl.ValueKind = JsonValueKind.String
                                then
                                    Some(hlsEl.GetString())
                                else
                                    None

                            let mutable instEl = Unchecked.defaultof<JsonElement>

                            let instanceId =
                                if
                                    doc.RootElement.TryGetProperty("instanceId", &instEl)
                                    && instEl.ValueKind = JsonValueKind.String
                                then
                                    Some(instEl.GetString())
                                else
                                    None

                            let mutable seqEl = Unchecked.defaultof<JsonElement>

                            let sequence =
                                if
                                    doc.RootElement.TryGetProperty("sequence", &seqEl)
                                    && seqEl.ValueKind = JsonValueKind.Number
                                then
                                    match seqEl.TryGetInt64() with
                                    | true, s -> Some s
                                    | false, _ -> None
                                else
                                    None

                            let updated =
                                match instanceId, sequence with
                                | Some inst, Some seq -> (getState ctx).Update(isLive, hlsUrl, inst, seq)
                                | _ -> (getState ctx).Update(isLive, hlsUrl)
                            ctx.Response.ContentType <- "application/json; charset=utf-8"

                            let responseJson =
                                let isLiveStr = if updated.IsLive then "true" else "false"
                                let urlJson =
                                    match updated.HlsUrl with
                                    | Some u -> jsonString u
                                    | None -> "null"

                                $"{{\"isLive\":{isLiveStr},\"hlsUrl\":{urlJson}}}"

                            return! ctx.Response.WriteAsync(responseJson, ctx.RequestAborted)
                    with :? JsonException ->
                        ctx.SetStatusCode(StatusCodes.Status400BadRequest)
                        return! ctx.WriteText("Invalid JSON payload")
        }

let private sendLivestreamPatches (response: HttpResponse) (includePlayer: bool) (status: LivestreamStatus) : Task =
    task {
        let badgeHtml = Render.toString (Components.livestreamBadge status)
        do! ServerSentEventGenerator.PatchElementsAsync(response, badgeHtml)

        if includePlayer then
            let overlayHtml = Render.toString (Components.livestreamOverlay status)
            do! ServerSentEventGenerator.PatchElementsAsync(response, overlayHtml)

            match status.IsLive, status.HlsUrl with
            | true, Some hlsUrl ->
                let serializedUrl = jsonString hlsUrl
                do!
                    ServerSentEventGenerator.ExecuteScriptAsync(
                        response,
                        $"window.startLivestreamPlayer && window.startLivestreamPlayer({serializedUrl});"
                    )
            | _ ->
                do!
                    ServerSentEventGenerator.ExecuteScriptAsync(
                        response,
                        "window.stopLivestreamPlayer && window.stopLivestreamPlayer();"
                    )
    }

let livestreamEventsHandler: EndpointHandler =
    fun ctx ->
        task {
            let includePlayer =
                ctx.TryGetQueryValue "view"
                |> Option.exists (fun v -> v.Equals("player", StringComparison.OrdinalIgnoreCase))

            let state = getState ctx
            let subId, reader = state.Subscribe()

            try
                try
                    do! ServerSentEventGenerator.StartServerEventStreamAsync(ctx.Response)
                    do! sendLivestreamPatches ctx.Response includePlayer (state.GetStatus())

                    let ct = ctx.RequestAborted
                    let keepaliveInterval = TimeSpan.FromSeconds(25.0)
                    let mutable waitTask = reader.WaitToReadAsync(ct).AsTask()

                    while not ct.IsCancellationRequested do
                        use delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct)
                        let delayTask = Task.Delay(keepaliveInterval, delayCts.Token)
                        let! completed = Task.WhenAny(waitTask, delayTask)

                        if Object.ReferenceEquals(completed, waitTask) then
                            delayCts.Cancel()
                            let! hasNext = waitTask

                            if hasNext then
                                let mutable nextStatus = Unchecked.defaultof<LivestreamStatus>

                                while reader.TryRead(&nextStatus) do
                                    do! sendLivestreamPatches ctx.Response includePlayer nextStatus

                                waitTask <- reader.WaitToReadAsync(ct).AsTask()
                            else
                                // Channel closed; exit loop.
                                waitTask <- Task.FromResult(false)
                                return ()
                        else
                            do! ctx.Response.WriteAsync(": keepalive\n\n", ct)
                            do! ctx.Response.Body.FlushAsync(ct)
                with
                | :? OperationCanceledException -> ()
                | _ when ctx.RequestAborted.IsCancellationRequested -> ()
            finally
                state.Unsubscribe(subId)
        }

let healthzHandler: EndpointHandler =
    fun ctx -> ctx.WriteText("ok")
