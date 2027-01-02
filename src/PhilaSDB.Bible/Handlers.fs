module PhilaSDB.Bible.Handlers

open System
open System.Threading.Tasks
open Microsoft.AspNetCore.Http
open Microsoft.Data.Sqlite
open Microsoft.Extensions.Options
open Oxpecker
open Oxpecker.ViewEngine
open PhilaSDB.Bible.Domain
open PhilaSDB.Bible.BibleDb
open PhilaSDB.Bible.VectorSearch
open StarFederation.Datastar.FSharp

// ─── Helpers ───────────────────────────────────────────────────────────────

let getDbConfig (ctx: HttpContext) =
    ctx.GetService<IOptions<DatabaseConfig>>().Value

let private getSearchConfig (ctx: HttpContext) =
    ctx.GetService<IOptions<SearchConfig>>().Value

let private getVectorSearchConfig (ctx: HttpContext) =
    ctx.GetService<IOptions<VectorSearchConfig>>().Value

/// Fetch verses for a single PassageRef and return a Passage option
let fetchPassage (conn: Bible) (ref: PassageRef) : Result<Passage, string> =
    match ref with
    | SingleVerse vr ->
        match getVerse conn vr with
        | Some v ->
            Ok {
                Reference = $"{v.BookName} {v.Chapter}:{v.Verse}"
                Verses = [v]
            }
        | None ->
            Error $"{bookName vr.Book} {vr.Chapter}:{vr.Verse} — verse not found"

    | VerseRange (start, end') ->
        let verses = getVerseRange conn start end'
        let startName = bookName start.Book
        let endVersePart v = if v = 999 then "" else $":{v}"
        let refStr =
            if start.Book <> end'.Book then
                let endName = bookName end'.Book
                $"{startName} {start.Chapter}:{start.Verse} – {endName} {end'.Chapter}{endVersePart end'.Verse}"
            elif start.Chapter = end'.Chapter then
                $"{startName} {start.Chapter}:{start.Verse}–{end'.Verse}"
            else
                $"{startName} {start.Chapter}:{start.Verse}–{end'.Chapter}{endVersePart end'.Verse}"
        if verses.IsEmpty then
            Error $"{refStr} — not found"
        else
            Ok { Reference = refStr; Verses = verses }

    | WholeChapter (bookId, chapter) ->
        let verses = getChapter conn bookId chapter
        let name = bookName bookId
        if verses.IsEmpty then
            Error $"{name} {chapter} — chapter not found"
        else
            Ok { Reference = $"{name} {chapter}"; Verses = verses }

type PassageResult =
    | Passages of passages: Passage list * suggestions: Suggestion list * notFound: string list
    | Suggestions of suggestions: Suggestion list
    | Search of vectorResults: SearchResult list * ftsResults: SearchResult list * pageSize: int * hasMore: bool
    | Empty

let resolvePassage (ctx: HttpContext) (searchStr: string) : Task<PassageResult> =
    task {
        use conn = openBible (getDbConfig ctx)
        let result = ReferenceParser.parseSearch searchStr

        match result.Refs, result.Suggestions, String.IsNullOrWhiteSpace(searchStr) with
        | refs, suggestions, _ when not refs.IsEmpty ->
            let results = refs |> List.map (fetchPassage conn)
            let passages = results |> List.choose (function Ok p -> Some p | _ -> None)
            let notFound = results |> List.choose (function Error msg -> Some msg | _ -> None)
            return Passages(passages, suggestions, notFound)
        | [], suggestions, _ when not suggestions.IsEmpty ->
            return Suggestions(suggestions)
        | [], [], false ->
            let cfg = getSearchConfig ctx
            let results = searchFts conn searchStr cfg.FtsPageSize 0
            let! vectorResults = VectorSearch.search ctx.RequestServices searchStr (getVectorSearchConfig ctx).TopK
            let hasMore = results.Length = cfg.FtsPageSize
            return Search(vectorResults, results, cfg.FtsPageSize, hasMore)
        | _ ->
            return Empty
    }

// ─── Handlers ──────────────────────────────────────────────────────────────

let homeHandler: EndpointHandler =
    fun (ctx: HttpContext) ->
        ctx.WriteHtmlView(Views.homePage (ReadingPreferences.fromRequest ctx.Request))

let settingsHandler: EndpointHandler =
    fun (ctx: HttpContext) ->
        ctx.WriteHtmlView(Views.settingsPage (ReadingPreferences.fromRequest ctx.Request))

let preferencesHandler: EndpointHandler =
    fun (ctx: HttpContext) ->
        task {
            let! form = ctx.Request.ReadFormAsync()
            let options =
                CookieOptions(
                    HttpOnly = true,
                    Secure = ctx.Request.IsHttps,
                    SameSite = SameSiteMode.Strict,
                    MaxAge = Nullable(TimeSpan.FromDays 365),
                    Path = "/")
            ctx.Response.Cookies.Append("bible-theme", ReadingPreferences.validateTheme (string form.["theme"]), options)
            ctx.Response.Cookies.Append("bible-text-size", ReadingPreferences.validateTextSize (string form.["textSize"]), options)
            // Datastar posts each change as it's made; the page has already applied it, so there's nothing to redirect to
            if ctx.Request.Headers.["Datastar-Request"].ToString() = "true" then
                ctx.Response.StatusCode <- StatusCodes.Status204NoContent
            else
                let returnUrl = string form.["returnUrl"]
                let localUrl =
                    if returnUrl.StartsWith("/", StringComparison.Ordinal)
                       && not (returnUrl.StartsWith("//", StringComparison.Ordinal))
                       && not (returnUrl.Contains("\\"))
                       && not (returnUrl |> Seq.exists Char.IsControl) then
                        returnUrl
                    else
                        "/"
                ctx.Response.StatusCode <- StatusCodes.Status303SeeOther
                ctx.Response.Headers.Location <- localUrl
        }

let passageHandler: EndpointHandler =
    fun (ctx: HttpContext) ->
        task {
            let searchStr =
                ctx.TryGetQueryValue "search"
                |> Option.defaultValue ""
            let! result = resolvePassage ctx searchStr

            match result with
            | Passages(passages, suggestions, notFound) ->
                return! ctx.WriteHtmlView(Views.passagePage (ReadingPreferences.fromRequest ctx.Request) searchStr passages suggestions notFound)
            | Suggestions suggestions ->
                return! ctx.WriteHtmlView(Views.suggestionPage (ReadingPreferences.fromRequest ctx.Request) searchStr suggestions)
            | Search(vectorResults, results, pageSize, hasMore) ->
                return! ctx.WriteHtmlView(Views.searchPage (ReadingPreferences.fromRequest ctx.Request) searchStr vectorResults results pageSize hasMore)
            | Empty ->
                return! ctx.WriteHtmlView(Views.passagePage (ReadingPreferences.fromRequest ctx.Request) searchStr [] [] [])
        }

let passageSseHandler: EndpointHandler =
    fun (ctx: HttpContext) ->
        task {
            let response = ctx.Response
            do! ServerSentEventGenerator.StartServerEventStreamAsync(response)

            let! signals = Json.readSignals ctx.Request
            let searchStr = signals |> Option.bind (Json.tryString "search") |> Option.defaultValue ""

            let! result = resolvePassage ctx searchStr

            match result with
            | Passages(passages, suggestions, notFound) ->
                do! ServerSentEventGenerator.PatchElementsAsync(response, Views.passageContentHtml passages suggestions notFound)
            | Suggestions suggestions ->
                do! ServerSentEventGenerator.PatchElementsAsync(response, Views.suggestionContentHtml suggestions)
            | Search(vectorResults, results, pageSize, hasMore) ->
                do! ServerSentEventGenerator.PatchElementsAsync(response, Views.searchContentHtml searchStr vectorResults results pageSize hasMore)
            | Empty ->
                do! ServerSentEventGenerator.PatchElementsAsync(response, "<main id=\"results\"></main>")

        }

let searchHandler: EndpointHandler =
    fun (ctx: HttpContext) ->
        task {
            let query =
                ctx.TryGetQueryValue "q"
                |> Option.defaultValue ""
            let cfg = getSearchConfig ctx
            use conn = openBible (getDbConfig ctx)
            let results = searchFts conn query cfg.FtsPageSize 0
            let! vectorResults = VectorSearch.search ctx.RequestServices query (getVectorSearchConfig ctx).TopK
            let hasMore = results.Length = cfg.FtsPageSize
            return! ctx.WriteHtmlView(Views.searchPage (ReadingPreferences.fromRequest ctx.Request) query vectorResults results cfg.FtsPageSize hasMore)
        }

let bookHandler (bookSlug: string): EndpointHandler =
    fun (ctx: HttpContext) ->
        match bookBySlug |> Map.tryFind (bookSlug.ToLowerInvariant()) with
        | None ->
            ctx.SetStatusCode 404
            ctx.WriteHtmlView(Views.layout (ReadingPreferences.fromRequest ctx.Request) "Not Found" "" (p() { $"Book \"{bookSlug}\" not found." }))
        | Some (book, false) ->
            ctx.Response.Redirect($"/{book.OsisId}", permanent=false)
            Task.CompletedTask
        | Some (book, _) ->
            task {
                use conn = openBible (getDbConfig ctx)
                let chapterCount = getChapterCount conn book.OsisId
                return! ctx.WriteHtmlView(Views.bookPage (ReadingPreferences.fromRequest ctx.Request) book chapterCount)
            }

let chapterHandler (bookSlug: string) (chapter: int): EndpointHandler =
    fun (ctx: HttpContext) ->
        match bookBySlug |> Map.tryFind (bookSlug.ToLowerInvariant()) with
        | None ->
            ctx.SetStatusCode 404
            ctx.WriteHtmlView(Views.layout (ReadingPreferences.fromRequest ctx.Request) "Not Found" "" (p() { $"Book \"{bookSlug}\" not found." }))
        | Some (book, false) ->
            ctx.Response.Redirect($"/{book.OsisId}/{chapter}", permanent=false)
            Task.CompletedTask
        | Some (book, _) ->
            task {
                use conn = openBible (getDbConfig ctx)
                let verses = getChapter conn book.OsisId chapter
                let chapterCount = getChapterCount conn book.OsisId
                return! ctx.WriteHtmlView(Views.chapterPage (ReadingPreferences.fromRequest ctx.Request) book chapter verses chapterCount)
            }

let searchMoreSseHandler: EndpointHandler =
    fun (ctx: HttpContext) ->
        task {
            let response = ctx.Response
            do! ServerSentEventGenerator.StartServerEventStreamAsync(response)

            let! signalsOpt = Json.readSignals ctx.Request

            match signalsOpt with
            | None -> ()
            | Some signals ->
                let searchStr = Json.tryString "search" signals |> Option.defaultValue ""
                let offset = Json.tryInt "offset" signals |> Option.defaultValue 0

                if not (String.IsNullOrWhiteSpace(searchStr)) then
                    let cfg = getSearchConfig ctx

                    if offset < cfg.FtsMaxResults then
                        use conn = openBible (getDbConfig ctx)
                        let limit = min cfg.FtsPageSize (cfg.FtsMaxResults - offset)
                        let results = searchFts conn searchStr limit offset
                        let hasMore = results.Length = limit && (offset + limit) < cfg.FtsMaxResults

                        if not results.IsEmpty then
                            // Insert new rows before the sentinel
                            let rowsHtml = Views.searchResultRowsHtml searchStr results
                            let beforeOpts =
                                { PatchElementsOptions.Defaults with
                                    Selector = ValueSome "#search-sentinel"
                                    PatchMode = ElementPatchMode.Before }
                            do! ServerSentEventGenerator.PatchElementsAsync(response, rowsHtml, beforeOpts)

                            if hasMore then
                                // Replace sentinel with a fresh one (new offset, __once resets)
                                let newSentinelHtml = Views.searchSentinelHtml (offset + limit)
                                let replaceOpts =
                                    { PatchElementsOptions.Defaults with
                                        Selector = ValueSome "#search-sentinel"
                                        PatchMode = ElementPatchMode.Replace }
                                do! ServerSentEventGenerator.PatchElementsAsync(response, newSentinelHtml, replaceOpts)
                            else
                                do! ServerSentEventGenerator.RemoveElementAsync(response, "#search-sentinel")
                        else
                            do! ServerSentEventGenerator.RemoveElementAsync(response, "#search-sentinel")
        }
