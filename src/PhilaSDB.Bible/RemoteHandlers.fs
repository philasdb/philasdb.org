module PhilaSDB.Bible.RemoteHandlers

open System
open System.IO
open System.Threading
open System.Threading.RateLimiting
open System.Threading.Tasks
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.Hosting
open Oxpecker
open Oxpecker.ViewEngine
open QRCoder
open StarFederation.Datastar.FSharp
open PhilaSDB.Bible.Domain
open PhilaSDB.Bible.BibleDb
open PhilaSDB.Bible.Remote

// ─── Helpers ───────────────────────────────────────────────────────────────

let private hostCookie = "bible-remote-host"
/// "hidden" when the host chose to see only the controls on the host page
let private setupCookie = "bible-remote-setup"
let private heartbeatInterval = TimeSpan.FromSeconds 15.0
let private touchInterval = TimeSpan.FromHours 1.0

let private getHub (ctx: HttpContext) = ctx.GetService<RemoteHub>()

let private preferences (ctx: HttpContext) = ReadingPreferences.fromRequest ctx.Request

/// Fly.io terminates TLS, so the scheme Kestrel sees is http; trust the proxy's header for links we hand out
let private isHttps (ctx: HttpContext) =
    ctx.Request.IsHttps || ctx.Request.Headers.["X-Forwarded-Proto"].ToString() = "https"

let private origin (ctx: HttpContext) =
    let scheme = if isHttps ctx then "https" else "http"
    $"{scheme}://{ctx.Request.Host}{ctx.Request.PathBase}"

let private clientIp (ctx: HttpContext) =
    match ctx.Request.Headers.["Fly-Client-IP"].ToString() with
    | ip when not (String.IsNullOrEmpty ip) -> ip
    | _ ->
        ctx.Connection.RemoteIpAddress
        |> Option.ofObj
        |> Option.map string
        |> Option.defaultValue "unknown"

let private fixedWindowLimiter (permits: int) (window: TimeSpan) =
    PartitionedRateLimiter.Create<string, string>(fun key ->
        RateLimitPartition.GetFixedWindowLimiter(
            key,
            fun _ -> FixedWindowRateLimiterOptions(PermitLimit = permits, Window = window, QueueLimit = 0)))

/// Pairing codes are short, so guessing is throttled per client
let private joinLimiter = fixedWindowLimiter 10 (TimeSpan.FromMinutes 1.0)
let private createLimiter = fixedWindowLimiter 10 (TimeSpan.FromHours 1.0)

let private isAllowed (limiter: PartitionedRateLimiter<string>) (ctx: HttpContext) =
    use lease = limiter.AttemptAcquire(clientIp ctx)
    lease.IsAcquired

let private seeOther (ctx: HttpContext) (location: string) =
    ctx.Response.StatusCode <- StatusCodes.Status303SeeOther
    ctx.Response.Headers.Location <- location
    Task.CompletedTask

let private rememberHost (ctx: HttpContext) (hostToken: string) =
    ctx.Response.Cookies.Append(
        hostCookie,
        hostToken,
        CookieOptions(
            HttpOnly = true,
            Secure = isHttps ctx,
            SameSite = SameSiteMode.Lax,
            MaxAge = Nullable(TimeSpan.FromDays 365.0),
            Path = "/remote"))

let private showsSetup (ctx: HttpContext) = ctx.Request.Cookies.[setupCookie] <> "hidden"

let private notFound (ctx: HttpContext) (message: string) =
    ctx.SetStatusCode 404
    ctx.WriteHtmlView(Views.layout (preferences ctx) "Not Found" "" (p () { message }))

let private qrSvg (text: string) =
    use generator = new QRCodeGenerator()
    use data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M)
    use svg = new SvgQRCode(data)
    svg.GetGraphic(8, "#000000", "#ffffff", true, SvgQRCode.SizingMode.ViewBoxAttribute, null)

let private readDisplaySignals (ctx: HttpContext) =
    task {
        let! signals = Json.readSignals ctx.Request
        return
            match signals with
            | Some s ->
                let get key = Json.tryString key s |> Option.defaultValue ""
                // A missing checkbox signal reads as unchecked, as it did with typed deserialization
                DisplayOptions.create (get "position") (get "size") (get "theme") (get "align")
                    (Json.tryBool "showref" s |> Option.defaultValue false)
                |> DisplayOptions.withBackgroundText (get "bg") (get "alpha")
            | None -> DisplayOptions.defaults
    }

let private readQuerySignal (ctx: HttpContext) =
    task {
        let! signals = Json.readSignals ctx.Request
        return signals |> Option.bind (Json.tryString "query") |> Option.defaultValue ""
    }

/// Keep a Datastar SSE stream open, re-rendering on every change to the session.
/// `render` returns false to end the stream (e.g. the session was deleted or the link revoked).
let private runStream (ctx: HttpContext) (sessionId: int64) (render: RemoteSession option -> Task<bool>) =
    task {
        let hub = getHub ctx
        let lifetime = ctx.GetService<IHostApplicationLifetime>()
        use cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, lifetime.ApplicationStopping)
        let ct = cts.Token
        // Wait until the hub has registered us before the first read, so no change can slip in between
        use! subscription = hub.Subscribe sessionId

        try
            do! ServerSentEventGenerator.StartServerEventStreamAsync(ctx.Response, ct)
            hub.Store.Touch(sessionId, hub.Now)
            let mutable lastTouch = hub.Now
            let! connected = render (hub.Store.TryFindById sessionId)
            let mutable keepGoing = connected

            while keepGoing && not ct.IsCancellationRequested do
                use timeout = CancellationTokenSource.CreateLinkedTokenSource ct
                timeout.CancelAfter heartbeatInterval

                let! changed =
                    task {
                        try
                            do! subscription.Reader.ReadAsync(timeout.Token)
                            return true
                        with :? OperationCanceledException when not ct.IsCancellationRequested ->
                            return false
                    }

                if changed then
                    let! stillValid = render (hub.Store.TryFindById sessionId)
                    keepGoing <- stillValid
                else
                    // Comment line: keeps proxies from closing an idle connection
                    do! ctx.Response.WriteAsync(": keepalive\n\n", ct)
                    do! ctx.Response.Body.FlushAsync(ct)

                // A display left running in OBS counts as use, so it never expires
                if hub.Now - lastTouch > touchInterval then
                    hub.Store.Touch(sessionId, hub.Now)
                    lastTouch <- hub.Now
        with
        | :? OperationCanceledException -> ()
        | :? IOException -> () // client went away mid-write
    }

let private sampleVerse (ctx: HttpContext) =
    use conn = openBible (Handlers.getDbConfig ctx)
    getVerse conn { Book = "Ps"; Chapter = 46; Verse = 1 }

// ─── Landing, create and join ──────────────────────────────────────────────

let landingHandler: EndpointHandler =
    fun ctx ->
        let existing =
            match ctx.Request.Cookies.[hostCookie] with
            | null -> None
            | token -> (getHub ctx).Store.TryFind(HostToken, token)
        ctx.WriteHtmlView(RemoteViews.landingPage (preferences ctx) existing)

let createHandler: EndpointHandler =
    fun ctx ->
        task {
            if not (isAllowed createLimiter ctx) then
                ctx.SetStatusCode 429
                return! ctx.WriteText "Too many remote displays created from this address. Try again later."
            else
                let! form = ctx.Request.ReadFormAsync()
                let options =
                    DisplayOptions.create
                        (string form.["position"])
                        (string form.["size"])
                        (string form.["theme"])
                        (string form.["align"])
                        (string form.["ref"] = "1")
                    |> DisplayOptions.withBackgroundText (string form.["bg"]) (string form.["alpha"])
                let hub = getHub ctx
                let session = hub.Store.Create(options, hub.Now)
                rememberHost ctx session.HostToken
                return! seeOther ctx (RemoteViews.hostBase session.HostToken)
        }

/// Static overlay with a sample verse, used for the style preview before a display exists
let previewHandler: EndpointHandler =
    fun ctx ->
        let options = DisplayOptions.fromQuery ctx.TryGetQueryValue
        ctx.WriteHtmlView(RemoteViews.displayPage options None (sampleVerse ctx))

let previewPanelHandler: EndpointHandler =
    fun ctx ->
        task {
            let! options = readDisplaySignals ctx
            do! ServerSentEventGenerator.StartServerEventStreamAsync(ctx.Response)
            do! ServerSentEventGenerator.PatchElementsAsync(ctx.Response, RemoteViews.previewPanelHtml options)
        }

let joinPageHandler: EndpointHandler =
    fun ctx ->
        let code = ctx.TryGetQueryValue "code" |> Option.defaultValue ""
        ctx.WriteHtmlView(RemoteViews.joinPage (preferences ctx) code None)

let joinHandler: EndpointHandler =
    fun ctx ->
        task {
            let! form = ctx.Request.ReadFormAsync()
            let code = string form.["code"]

            if not (isAllowed joinLimiter ctx) then
                ctx.SetStatusCode 429
                return! ctx.WriteHtmlView(RemoteViews.joinPage (preferences ctx) code (Some "Too many attempts. Wait a minute and try again."))
            else
                match (getHub ctx).Store.TryFind(PairCode, Tokens.normalizePairCode code) with
                | Some session -> return! seeOther ctx (RemoteViews.controlBase session.ControlToken)
                | None ->
                    ctx.SetStatusCode 400
                    return! ctx.WriteHtmlView(RemoteViews.joinPage (preferences ctx) code (Some "That code didn't match a remote display. Check it and try again."))
        }

// ─── Host ──────────────────────────────────────────────────────────────────

let hostHandler (hostToken: string) : EndpointHandler =
    fun ctx ->
        let hub = getHub ctx
        match hub.Store.TryFind(HostToken, hostToken) with
        | None -> notFound ctx "This remote display doesn't exist. It may have been deleted, or expired after a long time unused."
        | Some session ->
            hub.Store.Touch(session.Id, hub.Now)
            rememberHost ctx session.HostToken
            let controlUrl = origin ctx + RemoteViews.controlBase session.ControlToken
            ctx.WriteHtmlView(RemoteViews.hostPage (preferences ctx) (origin ctx) session (qrSvg controlUrl) (showsSetup ctx))

/// Shows or puts away the host page's setup sections, remembering the choice in this browser
let hostSetupHandler (hostToken: string) : EndpointHandler =
    fun ctx ->
        task {
            let hub = getHub ctx
            match hub.Store.TryFind(HostToken, hostToken) with
            | None -> ctx.SetStatusCode 404
            | Some session ->
                let showSetup = ctx.TryGetQueryValue "show" <> Some "0"
                ctx.Response.Cookies.Append(
                    setupCookie,
                    (if showSetup then "shown" else "hidden"),
                    CookieOptions(
                        HttpOnly = true,
                        Secure = isHttps ctx,
                        SameSite = SameSiteMode.Lax,
                        MaxAge = Nullable(TimeSpan.FromDays 365.0),
                        Path = "/remote"))

                let controlUrl = origin ctx + RemoteViews.controlBase session.ControlToken
                do! ServerSentEventGenerator.StartServerEventStreamAsync(ctx.Response)
                for html in RemoteViews.hostSetupPatches (origin ctx) session (qrSvg controlUrl) showSetup do
                    do! ServerSentEventGenerator.PatchElementsAsync(ctx.Response, html)
        }

let hostDisplayHandler (hostToken: string) : EndpointHandler =
    fun ctx ->
        task {
            let hub = getHub ctx
            match hub.Store.TryFind(HostToken, hostToken) with
            | None -> ctx.SetStatusCode 404
            | Some session ->
                let! options = readDisplaySignals ctx
                match! hub.Update(session.Id, fun s -> Ok { s with Display = options }) with
                | Ok updated ->
                    do! ServerSentEventGenerator.StartServerEventStreamAsync(ctx.Response)
                    do! ServerSentEventGenerator.PatchElementsAsync(ctx.Response, RemoteViews.displayLinkPanelHtml (origin ctx) updated)
                | Error _ -> ctx.SetStatusCode 404
        }

let hostResetHandler (hostToken: string) : EndpointHandler =
    fun ctx ->
        task {
            let hub = getHub ctx
            match hub.Store.TryFind(HostToken, hostToken) with
            | None -> return! notFound ctx "This remote display doesn't exist."
            | Some session ->
                let! _ = hub.RotateAccess session.Id
                return! seeOther ctx (RemoteViews.hostBase hostToken)
        }

let hostDeleteHandler (hostToken: string) : EndpointHandler =
    fun ctx ->
        task {
            let hub = getHub ctx
            match hub.Store.TryFind(HostToken, hostToken) with
            | None -> return! seeOther ctx "/remote"
            | Some session ->
                do! hub.Delete session.Id
                ctx.Response.Cookies.Delete(hostCookie, CookieOptions(Path = "/remote"))
                return! seeOther ctx "/remote"
        }

// ─── Display ───────────────────────────────────────────────────────────────

let displayHandler (displayToken: string) : EndpointHandler =
    fun ctx ->
        match (getHub ctx).Store.TryFind(DisplayToken, displayToken) with
        | None ->
            ctx.SetStatusCode 404
            ctx.WriteHtmlView(RemoteViews.displayNotFoundPage ())
        | Some session ->
            let options = DisplayOptions.fromQuery ctx.TryGetQueryValue
            let streamUrl = $"/remote/display/{displayToken}/stream"
            ctx.WriteHtmlView(RemoteViews.displayPage options (Some streamUrl) (RemoteState.onScreen session.State))

let displayStreamHandler (displayToken: string) : EndpointHandler =
    fun ctx ->
        match (getHub ctx).Store.TryFind(DisplayToken, displayToken) with
        | None ->
            ctx.SetStatusCode 404
            Task.CompletedTask
        | Some session ->
            runStream ctx session.Id (fun current ->
                task {
                    match current with
                    | Some s when s.DisplayToken = displayToken ->
                        do! ServerSentEventGenerator.PatchElementsAsync(ctx.Response, RemoteViews.displayContentHtml (RemoteState.onScreen s.State))
                        return true
                    | _ ->
                        do! ServerSentEventGenerator.PatchElementsAsync(ctx.Response, RemoteViews.displayContentHtml None)
                        return false
                })

// ─── Controller ────────────────────────────────────────────────────────────

let controlPageHandler (controlToken: string) : EndpointHandler =
    fun ctx ->
        match (getHub ctx).Store.TryFind(ControlToken, controlToken) with
        | None ->
            ctx.SetStatusCode 404
            ctx.WriteHtmlView(RemoteViews.joinPage (preferences ctx) "" (Some "That controller link is no longer active. Enter the current code from the host."))
        | Some session -> ctx.WriteHtmlView(RemoteViews.controlPage (preferences ctx) session)

let controlStreamHandler (controlToken: string) : EndpointHandler =
    fun ctx ->
        match (getHub ctx).Store.TryFind(ControlToken, controlToken) with
        | None ->
            ctx.SetStatusCode 404
            Task.CompletedTask
        | Some session ->
            let controlUrl = RemoteViews.controlBase controlToken
            runStream ctx session.Id (fun current ->
                task {
                    let response = ctx.Response
                    match current with
                    | Some s when s.ControlToken = controlToken ->
                        do! ServerSentEventGenerator.PatchElementsAsync(response, RemoteViews.liveSectionHtml controlUrl s.State)
                        do! ServerSentEventGenerator.PatchElementsAsync(response, RemoteViews.queueSectionHtml controlUrl s.State)
                        do! ServerSentEventGenerator.PatchSignalsAsync(response, """{"_online": true}""")
                        return true
                    | _ ->
                        // Access was reset or the display deleted; removing the connection element stops reconnects
                        do! ServerSentEventGenerator.PatchSignalsAsync(response, """{"_online": false}""")
                        do! ServerSentEventGenerator.PatchElementsAsync(response, RemoteViews.revokedHtml ())
                        do! ServerSentEventGenerator.RemoveElementAsync(response, "#remote-queue")
                        do! ServerSentEventGenerator.RemoveElementAsync(response, "#remote-connection")
                        return false
                })

let lookupHandler (controlToken: string) : EndpointHandler =
    fun ctx ->
        task {
            match (getHub ctx).Store.TryFind(ControlToken, controlToken) with
            | None -> ctx.SetStatusCode 404
            | Some _ ->
                let! query = readQuerySignal ctx
                do! ServerSentEventGenerator.StartServerEventStreamAsync(ctx.Response)

                if query.Trim().Length < 2 then
                    do! ServerSentEventGenerator.PatchElementsAsync(ctx.Response, RemoteViews.emptyResultsHtml ())
                else
                    let! result = Handlers.resolvePassage ctx query
                    let controlUrl = RemoteViews.controlBase controlToken
                    do! ServerSentEventGenerator.PatchElementsAsync(ctx.Response, RemoteViews.lookupResultsHtml controlUrl query result)
        }

/// Turn typed text into queue items; only references are accepted (search results carry their own reference)
let resolveItems (conn: BibleDb.Bible) (text: string) : Result<QueueItem list, string> =
    if String.IsNullOrWhiteSpace text then
        Error "Type a passage first, e.g. John 3:16-18."
    else
        let parsed = ReferenceParser.parseSearch text
        if parsed.Refs.IsEmpty then
            match parsed.Suggestions with
            | s :: _ -> Error $"Did you mean {s.SuggestedRef}?"
            | [] -> Error "That isn't a Bible reference. Pick a verse from the search results instead."
        else
            let results = parsed.Refs |> List.map (Handlers.fetchPassage conn)
            let missing = results |> List.choose (function Error e -> Some e | Ok _ -> None)
            let passages = results |> List.choose Result.toOption
            let tooLong = passages |> List.tryFind (fun p -> p.Verses.Length > RemoteState.maxVersesPerItem)

            match missing, tooLong with
            | m :: _, _ -> Error m
            | [], Some p ->
                Error $"{p.Reference} is {p.Verses.Length} verses; the most one passage can hold is {RemoteState.maxVersesPerItem}."
            | [], None ->
                Ok [ for p in passages -> { Id = Tokens.newItemId (); Reference = p.Reference; Verses = p.Verses } ]

let commandHandler (controlToken: string) (action: string) : EndpointHandler =
    fun ctx ->
        task {
            let hub = getHub ctx
            match hub.Store.TryFind(ControlToken, controlToken) with
            | None -> ctx.SetStatusCode 404
            | Some session ->
                let item = ctx.TryGetQueryValue "item" |> Option.defaultValue ""
                let reference = ctx.TryGetQueryValue "ref"

                let! command =
                    task {
                        match action with
                        | "next" -> return Some(Ok Next)
                        | "prev" -> return Some(Ok Previous)
                        // The blank names are kept for pages rendered before the rename
                        | "hide"
                        | "blank" -> return Some(Ok(SetHidden true))
                        | "unhide"
                        | "unblank" -> return Some(Ok(SetHidden false))
                        | "toggle-hidden"
                        | "toggle-blank" -> return Some(Ok ToggleHidden)
                        | "clear-queue" -> return Some(Ok ClearQueue)
                        | "up" -> return Some(Ok(Move(item, -1)))
                        | "down" -> return Some(Ok(Move(item, 1)))
                        | "remove" -> return Some(Ok(Remove item))
                        | "live" ->
                            let verse =
                                match ctx.TryGetQueryValue "verse" |> Option.map Int32.TryParse with
                                | Some(true, v) -> v
                                | _ -> 0
                            return Some(Ok(GoLive(item, verse)))
                        | "show"
                        | "queue" ->
                            let! typed = readQuerySignal ctx
                            let text = reference |> Option.defaultValue typed
                            use conn = openBible (Handlers.getDbConfig ctx)
                            let makeCommand = if action = "show" then Show else Enqueue
                            return Some(resolveItems conn text |> Result.map makeCommand)
                        | _ -> return None
                    }

                match command with
                | None -> ctx.SetStatusCode 404
                | Some command ->
                    let! result =
                        match command with
                        | Ok c -> hub.Apply(session.Id, c)
                        | Error e -> Task.FromResult(Error e)

                    do! ServerSentEventGenerator.StartServerEventStreamAsync(ctx.Response)

                    match result with
                    | Ok _ ->
                        do! ServerSentEventGenerator.PatchElementsAsync(ctx.Response, RemoteViews.controlMessageHtml None)
                        // A typed passage has been used: clear the box ready for the next one
                        if (action = "show" || action = "queue") && reference.IsNone then
                            do! ServerSentEventGenerator.PatchSignalsAsync(ctx.Response, """{"query": ""}""")
                            do! ServerSentEventGenerator.PatchElementsAsync(ctx.Response, RemoteViews.emptyResultsHtml ())
                    | Error message ->
                        do! ServerSentEventGenerator.PatchElementsAsync(ctx.Response, RemoteViews.controlMessageHtml (Some message))
        }
