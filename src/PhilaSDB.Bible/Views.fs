module PhilaSDB.Bible.Views

open System
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.RegularExpressions
open Oxpecker.ViewEngine
open Domain
open ReadingPreferences

/// Static files are linked with a hash of their content, so after a deploy browsers fetch the new CSS and
/// JS instead of pairing new pages with cached old files (and versioned files can be cached for good)
module Assets =
    let mutable private versions: Map<string, string> = Map.empty

    /// Hash every CSS and JS file under wwwroot; called once at startup
    let init (webRoot: string) =
        if not (String.IsNullOrEmpty webRoot) && Directory.Exists webRoot then
            versions <-
                Directory.EnumerateFiles(webRoot, "*", SearchOption.AllDirectories)
                |> Seq.filter (fun f -> f.EndsWith ".css" || f.EndsWith ".js")
                |> Seq.map (fun f ->
                    let path = "/" + Path.GetRelativePath(webRoot, f).Replace('\\', '/')
                    let hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes f)).Substring(0, 12).ToLowerInvariant()
                    path, hash)
                |> Map.ofSeq

    /// The URL to link a static file by, e.g. "/app.css?v=1a2b3c4d5e6f"
    let url (path: string) =
        match versions.TryFind path with
        | Some version -> $"{path}?v={version}"
        | None -> path

let datastarScript () = Assets.url "/datastar.js"

/// Browser tab title: the page first, since tabs truncate from the right
let documentTitle (pageTitle: string) =
    let site = "Bible · Philadelphia Seventh Day Baptist"
    if String.IsNullOrWhiteSpace pageTitle then site else $"{pageTitle} — {site}"

/// Book names + aliases for client-side autocomplete: [{"name": ..., "aliases": [...]}, ...]
let bookDataJson =
    Json.write (fun w ->
        w.WriteStartArray()
        for book in Domain.allBookAutocompleteData do
            w.WriteStartObject()
            w.WriteString("name", book.name)
            w.WriteStartArray("aliases")
            for alias in book.aliases do
                w.WriteStringValue alias
            w.WriteEndArray()
            w.WriteEndObject()
        w.WriteEndArray())

/// Highlight occurrences of query words/phrase in text.
/// Prioritizes full phrase match; also highlights individual words.
let highlightText (query: string) (text: string) =
    if String.IsNullOrWhiteSpace(query) then
        Fragment() { text }
    else
        let words =
            query.Split([| ' '; '\t' |], StringSplitOptions.RemoveEmptyEntries)
            |> Array.filter (fun w -> w.Length > 0)

        if words.Length = 0 then
            Fragment() { text }
        else
            // Build regex: full phrase first (higher priority), then individual words
            let escapedPhrase = Regex.Escape(query.Trim())
            let escapedWords = words |> Array.map Regex.Escape

            let pattern =
                if words.Length > 1 then
                    let wordAlts = String.Join("|", escapedWords)
                    $"{escapedPhrase}|{wordAlts}"
                else
                    escapedPhrase

            let re = Regex(pattern, RegexOptions.IgnoreCase)
            let matches = re.Matches(text)

            if matches.Count = 0 then
                Fragment() { text }
            else
                let parts = ResizeArray<struct (string * bool)>()
                let mutable pos = 0

                for m in matches do
                    if m.Index > pos then
                        parts.Add(struct (text.Substring(pos, m.Index - pos), false))

                    parts.Add(struct (m.Value, true))
                    pos <- m.Index + m.Length

                if pos < text.Length then
                    parts.Add(struct (text.Substring(pos), false))

                Fragment() {
                    for struct (segment, isMatch) in parts do
                        if isMatch then mark () { segment } else raw segment
                }

/// Escape a string for use inside a Datastar single-quoted signal value
let private escapeSignalValue (s: string) =
    s.Replace("\\", "\\\\")
     .Replace("'", "\\'")
     .Replace("\n", "\\n")
     .Replace("\r", "\\r")

/// Inline Feather icons (https://feathericons.com, MIT); decorative, so pair each with a text label
module Icons =
    let private svg (body: string) =
        raw
            $"""<svg class="icon" aria-hidden="true" focusable="false" width="20" height="20" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">{body}</svg>"""

    let home () =
        svg """<path d="M3 9l9-7 9 7v11a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2z"></path><polyline points="9 22 9 12 15 12 15 22"></polyline>"""

    let search () =
        svg """<circle cx="11" cy="11" r="8"></circle><line x1="21" y1="21" x2="16.65" y2="16.65"></line>"""

    let typeIcon () =
        svg """<polyline points="4 7 4 4 20 4 20 7"></polyline><line x1="9" y1="20" x2="15" y2="20"></line><line x1="12" y1="4" x2="12" y2="20"></line>"""

    let settings () =
        svg """<circle cx="12" cy="12" r="3"></circle><path d="M19.4 15a1.65 1.65 0 0 0 .33 1.82l.06.06a2 2 0 0 1 0 2.83 2 2 0 0 1-2.83 0l-.06-.06a1.65 1.65 0 0 0-1.82-.33 1.65 1.65 0 0 0-1 1.51V21a2 2 0 0 1-2 2 2 2 0 0 1-2-2v-.09A1.65 1.65 0 0 0 9 19.4a1.65 1.65 0 0 0-1.82.33l-.06.06a2 2 0 0 1-2.83 0 2 2 0 0 1 0-2.83l.06-.06a1.65 1.65 0 0 0 .33-1.82 1.65 1.65 0 0 0-1.51-1H3a2 2 0 0 1-2-2 2 2 0 0 1 2-2h.09A1.65 1.65 0 0 0 4.6 9a1.65 1.65 0 0 0-.33-1.82l-.06-.06a2 2 0 0 1 0-2.83 2 2 0 0 1 2.83 0l.06.06a1.65 1.65 0 0 0 1.82.33H9a1.65 1.65 0 0 0 1-1.51V3a2 2 0 0 1 2-2 2 2 0 0 1 2 2v.09a1.65 1.65 0 0 0 1 1.51 1.65 1.65 0 0 0 1.82-.33l.06-.06a2 2 0 0 1 2.83 0 2 2 0 0 1 0 2.83l-.06.06a1.65 1.65 0 0 0-.33 1.82V9a1.65 1.65 0 0 0 1.51 1H21a2 2 0 0 1 2 2 2 2 0 0 1-2 2h-.09a1.65 1.65 0 0 0-1.51 1z"></path>"""

    let eye () =
        svg """<path d="M1 12s4-8 11-8 11 8 11 8-4 8-11 8-11-8-11-8z"></path><circle cx="12" cy="12" r="3"></circle>"""

    let eyeOff () =
        svg """<path d="M17.94 17.94A10.07 10.07 0 0 1 12 20c-7 0-11-8-11-8a18.45 18.45 0 0 1 5.06-5.94M9.9 4.24A9.12 9.12 0 0 1 12 4c7 0 11 8 11 8a18.5 18.5 0 0 1-2.16 3.19m-6.72-1.07a3 3 0 1 1-4.24-4.24"></path><line x1="1" y1="1" x2="23" y2="23"></line>"""

    let monitor () =
        svg """<rect x="2" y="3" width="20" height="14" rx="2" ry="2"></rect><line x1="8" y1="21" x2="16" y2="21"></line><line x1="12" y1="17" x2="12" y2="21"></line>"""

/// Label read by screen readers (and shown as a tooltip) for an icon-only control
let private srLabel (text: string) = span (class' = "sr-only") { text }

let homeLink () =
    a (href = "/", class' = "icon-button home-link", title = "Home") {
        Icons.home ()
        srLabel "Home"
    }

let settingsLink () =
    a (href = "/settings", class' = "icon-button settings-link", title = "Settings") {
        Icons.settings ()
        srLabel "Settings"
    }

let private searchForm () =
    form(action = "/passage", method = "get", class' = "search-form")
        {
        div (class' = "search-bar") {
            div (class' = "search-input-wrap") {
                input(
                    type' = "search",
                    id = "q",
                    name = "search",
                    placeholder = "John 3:16 or a phrase",
                    autocomplete = "off"
                )
                    .attr("aria-label", "Search the Bible")
                    .attr("data-bind:search", "")
                    .attr ("data-on:input__debounce.500ms", "$search.length >= 3 && @get('/passage/sse')")

                div (id = "autocomplete-list", class' = "autocomplete-list") { }
            }

            button (type' = "submit", class' = "search-button", title = "Search") {
                Icons.search ()
                srLabel "Search"
            }
        }
    }

/// Applies a choice to the page at once, then saves it (the handler answers Datastar requests with 204)
let private applyNow (attribute: string) =
    $"document.documentElement.dataset.{attribute} = el.value; @post('/preferences', {{contentType: 'form'}})"

/// Theme and text size choices. Without JavaScript the submit button saves them and returns to returnUrl.
let appearanceForm (preferences: Preferences) (returnUrl: string) (showSubmit: bool) =
    form (action = "/preferences", method = "post", class' = "appearance-form") {
        input (type' = "hidden", name = "returnUrl", value = returnUrl)
        div (class' = "appearance-field") {
            label (for' = "theme") { "Theme" }
            select(id = "theme", name = "theme").attr ("data-on:change", applyNow "theme") {
                for value, text in themes do
                    option (value = value, selected = (value = preferences.Theme)) { text }
            }
        }
        div (class' = "appearance-field") {
            label (for' = "text-size") { "Text size" }
            select(id = "text-size", name = "textSize").attr ("data-on:change", applyNow "textSize") {
                for value, text in textSizes do
                    option (value = value, selected = (value = preferences.TextSize)) { text }
            }
        }
        if showSubmit then
            // Changes save as soon as they're made; the button is only for browsers without JavaScript
            button(type' = "submit").attr ("data-show", "false") { "Apply" }
    }

let private siteHeader (preferences: Preferences) (searchValue: string) (withAppearance: bool) =
    let escaped = escapeSignalValue searchValue

    header(class' = "site-header").attr("data-signals:search", $"'{escaped}'").attr ("data-signals:_appearance", "false") {
        div (class' = "topbar") {
            homeLink ()
            searchForm ()
            // Hidden until Datastar loads; without JavaScript, appearance lives on the settings page
            if withAppearance then
                button(type' = "button", class' = "icon-button appearance-toggle", title = "Reading appearance")
                    .attr("style", "display: none")
                    .attr("data-show", "true")
                    .attr("aria-controls", "appearance-panel")
                    .attr("data-attr:aria-expanded", "$_appearance ? 'true' : 'false'")
                    .attr("data-class:is-active", "$_appearance")
                    .attr ("data-on:click", "$_appearance = !$_appearance") {
                    Icons.typeIcon ()
                    srLabel "Reading appearance"
                }
            settingsLink ()
        }
        if withAppearance then
            div(id = "appearance-panel", class' = "appearance-panel")
                .attr("style", "display: none")
                .attr ("data-show", "$_appearance") {
                appearanceForm preferences preferences.ReturnUrl false
            }
    }

let private pageLayout (withAppearance: bool) (preferences: Preferences) (pageTitle: string) (searchValue: string) (content: #HtmlElement) =
    html().attr("lang", "en").attr("data-theme", preferences.Theme).attr("data-text-size", preferences.TextSize) {
        head () {
            meta (charset = "utf-8")
            meta (name = "viewport", content = "width=device-width, initial-scale=1")
            title () { documentTitle pageTitle }
            link (rel = "stylesheet", href = Assets.url "/app.css")
            script().attr("src", datastarScript ()).attr ("type", "module")
        }

        body () {
            siteHeader preferences searchValue withAppearance
            main (id = "results") { content }
            script () { raw $"window.__BIBLE_BOOKS__={bookDataJson};" }
            script().attr ("src", Assets.url "/autocomplete.js")
        }
    }

let layout preferences pageTitle searchValue (content: #HtmlElement) = pageLayout true preferences pageTitle searchValue content

// ─── Settings page ─────────────────────────────────────────────────────────

let settingsPage (preferences: Preferences) =
    let content =
        Fragment() {
            h2 () { "Settings" }

            section (class' = "settings-section") {
                h3 () { "Reading appearance" }
                appearanceForm preferences "/settings" true
            }

            section (class' = "settings-section") {
                h3 () { "Remote display" }
                p () { "Show verses on a screen or in OBS and control them from your phone." }
                a (href = "/remote", class' = "settings-link-row remote-link") {
                    Icons.monitor ()
                    "Open remote display"
                }
            }
        }

    // The settings page has its own appearance form, so the header panel would only duplicate it
    pageLayout false preferences "Settings" "" content

// ─── Home page ─────────────────────────────────────────────────────────────

let homePage preferences =
    let content =
        Fragment() {
            section () {
                h2 () { "Search the Scriptures" }
                p () { "Enter a Bible reference or phrase. You can look up multiple passages at once:" }

                ul () {
                    li () {
                        code () { "John 3:16" }
                        " — a single verse"
                    }

                    li () {
                        code () { "Psalm 23" }
                        " — a whole chapter"
                    }

                    li () {
                        code () { "Mark 12:28-34" }
                        " — a verse range"
                    }

                    li () {
                        code () { "Mark 12:28-34;James 2:14-17;Deut 6:4-5" }
                        " — multiple passages"
                    }
                }

                p () {
                    "Or search for words and phrases: "
                    a (href = "/search?q=God+so+loved") { "God so loved" }
                }
            }

            section () {
                h3 () { "Old Testament" }

                nav (class' = "book-grid") {
                    for b in Domain.allBooks |> List.filter (fun b -> b.BookOrder <= 39) do
                        a (href = $"/{b.OsisId}/1", class' = "book-link") { b.Name }
                }
            }

            section () {
                h3 () { "New Testament" }

                nav (class' = "book-grid") {
                    for b in Domain.allBooks |> List.filter (fun b -> b.BookOrder >= 40) do
                        a (href = $"/{b.OsisId}/1", class' = "book-link") { b.Name }
                }
            }
        }

    layout preferences "" "" content

// ─── Passage page ──────────────────────────────────────────────────────────

let private renderVerses (verses: ParsedVerse list) =
    div (class' = "passage-text") {
        for v in verses do
            p (class' = "verse") {
                sup () { v.Verse }
                " "
                v.Text
            }
    }

let private renderPassage (passage: Passage) =
    div (class' = "passage") {
        h2 () {
            passage.Reference
            " "
            small () { "King James Version" }
        }

        renderVerses passage.Verses

        if passage.Verses.Length > 0 then
            let v = passage.Verses.[0]

            div (class' = "passage-footer") {
                a (href = $"/{v.Book}/{v.Chapter}") { $"Read full chapter ({v.BookName} {v.Chapter})" }
            }
    }

let private renderSuggestions (suggestions: Suggestion list) =
    div (class' = "suggestions") {
        strong () { "Did you mean: " }

        for i in 0 .. suggestions.Length - 1 do
            let s = suggestions.[i]
            let encoded = System.Uri.EscapeDataString(s.SuggestedRef)
            a(href = $"/passage?search={encoded}") {
                s.SuggestedRef
            }

            if i < suggestions.Length - 1 then
                ", "
    }

let private passageContent (passages: Passage list) (suggestions: Suggestion list) (notFound: string list) =
    Fragment() {
        if not suggestions.IsEmpty then
            renderSuggestions suggestions

        if passages.IsEmpty && suggestions.IsEmpty && notFound.IsEmpty then
            p () { "No results found. Try a different reference." }
        else
            for passage in passages do
                renderPassage passage

            for msg in notFound do
                div (class' = "passage not-found") {
                    p (class' = "not-found-msg") { msg }
                }
    }

let passagePage preferences (searchValue: string) (passages: Passage list) (suggestions: Suggestion list) (notFound: string list) =
    layout preferences searchValue searchValue (passageContent passages suggestions notFound)

/// Render passage results as HTML string wrapped in #results for SSE patching
let passageContentHtml (passages: Passage list) (suggestions: Suggestion list) (notFound: string list) =
    let el = main (id = "results") { passageContent passages suggestions notFound }
    Render.toString el

/// Suggestions-only page (no passages matched)
let suggestionPage preferences (searchValue: string) (suggestions: Suggestion list) =
    layout preferences searchValue searchValue (Fragment() { renderSuggestions suggestions })

/// Render suggestion-only content as HTML string for SSE patching
let suggestionContentHtml (suggestions: Suggestion list) =
    let el = main (id = "results") { renderSuggestions suggestions }
    Render.toString el

// ─── Search results ────────────────────────────────────────────────────────

let private renderVectorResults (vectorResults: SearchResult list) =
    Fragment() {
        if not vectorResults.IsEmpty then
            div (class' = "vector-results") {
                div (class' = "vector-results-header") { small () { "Related Passages" } }

                for r in vectorResults do
                    div (class' = "vector-result") {
                        a (href = $"/passage?search={Uri.EscapeDataString(r.Reference)}") { strong () { r.Reference } }

                        " — "
                        r.Text
                    }
            }
    }

let private renderSearchResultRow (query: string) (r: SearchResult) =
    div (class' = "search-result") {
        a (href = $"/passage?search={Uri.EscapeDataString(r.Reference)}") { strong () { r.Reference } }
        " — "
        highlightText query r.Text
    }

let private renderSentinel (pageSize: int) =
    div(id = "search-sentinel")
        .attr("data-signals:offset", string pageSize)
        .attr ("data-on-intersect__once", "@get('/search/sse/more')") {
        small (class' = "loading-indicator") { "Loading more results..." }
    }

let private searchContent
    (query: string)
    (vectorResults: SearchResult list)
    (results: SearchResult list)
    (pageSize: int)
    (hasMore: bool)
    =
    Fragment() {
        h2 () { $"Search: \"{query}\"" }

        renderVectorResults vectorResults

        if results.IsEmpty then
            p () { "No verses found." }
        else
            div (id = "search-list") {
                for r in results do
                    renderSearchResultRow query r
            }

            if hasMore then
                renderSentinel pageSize
    }

let searchPage
    preferences
    (query: string)
    (vectorResults: SearchResult list)
    (results: SearchResult list)
    (pageSize: int)
    (hasMore: bool)
    =
    layout preferences $"Search: {query}" query (searchContent query vectorResults results pageSize hasMore)

/// Render search results as HTML string for SSE patching
let searchContentHtml
    (query: string)
    (vectorResults: SearchResult list)
    (results: SearchResult list)
    (pageSize: int)
    (hasMore: bool)
    =
    let el =
        main (id = "results") { searchContent query vectorResults results pageSize hasMore }

    Render.toString el

/// Render result rows only (for appending in infinite scroll)
let searchResultRowsHtml (query: string) (results: SearchResult list) =
    let el =
        Fragment() {
            for r in results do
                renderSearchResultRow query r
        }

    Render.toString el

/// Render the infinite scroll sentinel with updated offset
let searchSentinelHtml (offset: int) =
    let el =
        div(id = "search-sentinel")
            .attr("data-signals:offset", string offset)
            .attr ("data-on-intersect__once", "@get('/search/sse/more')") {
            small (class' = "loading-indicator") { "Loading more results..." }
        }

    Render.toString el

// ─── Book page ─────────────────────────────────────────────────────────────

let bookPage preferences (book: BookInfo) (chapterCount: int) =
    let content =
        Fragment() {
            h2 () { book.Name }

            nav (class' = "chapter-grid") {
                for ch in 1..chapterCount do
                    a (href = $"/{book.OsisId}/{ch}", class' = "chapter-link") { ch }
            }
        }

    layout preferences book.Name "" content

// ─── Chapter page ──────────────────────────────────────────────────────────

let chapterPage preferences (book: BookInfo) (chapter: int) (verses: ParsedVerse list) (chapterCount: int) =
    let content =
        Fragment() {
            nav (class' = "chapter-nav") {
                if chapter > 1 then
                    a (href = $"/{book.OsisId}/{chapter - 1}") { "← Previous" }

                strong () { $"{book.Name} {chapter}" }

                if chapter < chapterCount then
                    a (href = $"/{book.OsisId}/{chapter + 1}") { "Next →" }
            }

            h2 () {
                $"{book.Name} {chapter} "
                small () { "King James Version" }
            }

            renderVerses verses
        }

    layout preferences $"{book.Name} {chapter}" "" content
