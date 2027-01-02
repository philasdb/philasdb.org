module PhilaSDB.Bible.RemoteViews

open System
open Oxpecker.ViewEngine
open Domain
open ReadingPreferences
open Remote
open Handlers

// ─── Helpers ───────────────────────────────────────────────────────────────

/// Encode a string as a JavaScript string literal for Datastar expressions
let private js (s: string) = Json.str s

/// Commands must never cancel each other (Datastar cancels in-flight requests to the same URL by default)
let private post (url: string) =
    $"@post({js url}, {{requestCancellation: 'disabled'}})"

let controlBase (controlToken: string) = $"/remote/control/{controlToken}"

let hostBase (hostToken: string) = $"/remote/host/{hostToken}"

let displayPath (session: RemoteSession) =
    $"/remote/display/{session.DisplayToken}?{DisplayOptions.toQueryString session.Display}"

let previewPath (options: DisplayOptions) =
    $"/remote/preview?{DisplayOptions.toQueryString options}"

/// <fit-text> (wwwroot/fit-text.js): when the display fills the screen it sizes the verse to the space it has.
/// Text size depends on the screen, which only the browser knows, so this one piece of layout is done there.
type fitText() =
    inherit RegularNode("fit-text")

let private verseLabel (v: ParsedVerse) = $"{v.BookName} {v.Chapter}:{v.Verse}"

let private pluralVerses n = if n = 1 then "1 verse" else $"{n} verses"

let private copyButton (key: string) (inputId: string) =
    button(type' = "button", class' = "copy-button")
        .attr(
            "data-on:click",
            $"navigator.clipboard.writeText(document.getElementById({js inputId}).value).then(() => {{ $_copied = {js key}; setTimeout(() => $_copied = '', 2000) }})")
        .attr ("data-text", $"$_copied === {js key} ? 'Copied!' : 'Copy'") {
        "Copy"
    }

let private copyRow (key: string) (inputId: string) (labelText: string) (value: string) =
    div (class' = "copy-field") {
        label (for' = inputId) { labelText }
        div (class' = "copy-row") {
            input(type' = "text", id = inputId, value = value, readonly = true)
                .attr ("data-on:focus", "el.select()")
            copyButton key inputId
        }
    }

let private remoteLayout (preferences: Preferences) (pageTitle: string) (withAutocomplete: bool) (content: #HtmlElement) =
    html().attr("lang", "en").attr("data-theme", preferences.Theme).attr("data-text-size", preferences.TextSize) {
        head () {
            meta (charset = "utf-8")
            meta (name = "viewport", content = "width=device-width, initial-scale=1")
            title () { Views.documentTitle pageTitle }
            link (rel = "stylesheet", href = Views.Assets.url "/app.css")
            link (rel = "stylesheet", href = Views.Assets.url "/remote.css")
            script().attr("src", Views.datastarScript ()).attr ("type", "module")
        }

        body(class' = "remote-page").attr ("data-signals:_copied", "''") {
            header (class' = "remote-header") {
                nav (class' = "topbar") {
                    Views.homeLink ()
                    a (href = "/remote", class' = "topbar-title") { "Remote display" }
                    Views.settingsLink ()
                }
            }

            main (id = "remote-main") { content }

            if withAutocomplete then
                script () { raw $"window.__BIBLE_BOOKS__={Views.bookDataJson};" }
                script().attr ("src", Views.Assets.url "/autocomplete.js")
        }
    }

// ─── Display (the OBS browser source) ──────────────────────────────────────

/// The overlay; each verse gets its own id so a change replaces the node and replays the fade-in
let displayContent (verse: ParsedVerse option) =
    div (id = "display", class' = "display-stage") {
        match verse with
        | Some v ->
            fitText () {
                figure (id = $"verse-{v.Book}-{v.Chapter}-{v.Verse}", class' = "overlay") {
                    blockquote (class' = "overlay-text") { v.Text }
                    figcaption (class' = "overlay-ref") {
                        verseLabel v
                        span (class' = "overlay-version") { " KJV" }
                    }
                }
            }
        | None -> ()
    }

let displayContentHtml (verse: ParsedVerse option) = Render.toString (displayContent verse)

/// Transparent page for OBS. Without a stream URL it is a static preview.
let displayPage (options: DisplayOptions) (streamUrl: string option) (verse: ParsedVerse option) =
    html()
        .attr("lang", "en")
        .attr("data-position", options.Position)
        .attr("data-size", options.Size)
        .attr("data-overlay", options.Theme)
        .attr("style", $"--overlay-bg: {DisplayOptions.backgroundCss options}; --overlay-fg: {DisplayOptions.textColorCss options}")
        .attr("data-align", options.Align)
        .attr ("data-show-ref", (if options.ShowReference then "true" else "false")) {
        head () {
            meta (charset = "utf-8")
            meta (name = "viewport", content = "width=device-width, initial-scale=1")
            title () { "Bible display" }
            link (rel = "stylesheet", href = Views.Assets.url "/remote.css")
            script().attr("src", Views.Assets.url "/fit-text.js").attr ("type", "module")

            if streamUrl.IsSome then
                script().attr("src", Views.datastarScript ()).attr ("type", "module")
        }

        body (class' = "remote-display") {
            match streamUrl with
            | Some url ->
                // Reconnect forever so the display survives deploys and network blips
                div()
                    .attr("hidden", "")
                    .attr ("data-init", $"@get({js url}, {{retry: 'always', retryMaxCount: Infinity, retryMaxWait: 15000}})")
            | None -> ()

            displayContent verse
        }
    }

/// Shown (as visible text) when an OBS source points at a deleted display
let displayNotFoundPage () =
    html().attr ("lang", "en") {
        head () {
            meta (charset = "utf-8")
            title () { "Display not found" }
            link (rel = "stylesheet", href = Views.Assets.url "/remote.css")
        }

        body (class' = "remote-display") {
            div (class' = "display-stage display-missing") {
                p () { "This Bible display link is no longer active. Create a new one at /remote." }
            }
        }
    }

// ─── Overlay style options ─────────────────────────────────────────────────

let private optionSelectWith (attrs: select -> select) (id': string) (name': string) (labelText: string) (options: (string * string) list) (selectedValue: string) =
    Fragment() {
        label (for' = id') { labelText }
        (select(id = id', name = name').attr ("data-bind:" + name', "") |> attrs) {
            for value, text in options do
                option (value = value, selected = (value = selectedValue)) { text }
        }
    }

let private optionSelect = optionSelectWith id

let private displayOptionsFieldset (o: DisplayOptions) =
    let signals =
        Json.write (fun w ->
            w.WriteStartObject()
            w.WriteString("position", o.Position)
            w.WriteString("size", o.Size)
            w.WriteString("theme", o.Theme)
            w.WriteString("align", o.Align)
            w.WriteBoolean("showref", o.ShowReference)
            w.WriteString("bg", o.BgColor)
            w.WriteNumber("alpha", o.BgAlpha)
            w.WriteEndObject())

    fieldset(class' = "display-options").attr ("data-signals", signals) {
        legend () { "Overlay style" }
        // A verse that fills the screen has no position
        let disabledWhenFilling (el: select) =
            let el = el.attr ("data-attr:disabled", "$size === 'fill'")
            if o.Size = "fill" then el.attr ("disabled", "") else el
        optionSelectWith disabledWhenFilling "opt-position" "position" "Position" DisplayOptions.positions o.Position
        optionSelect "opt-size" "size" "Text size" DisplayOptions.sizes o.Size
        optionSelect "opt-theme" "theme" "Style" DisplayOptions.themes o.Theme
        optionSelect "opt-align" "align" "Alignment" DisplayOptions.aligns o.Align

        // The colour and opacity only apply to the custom box
        div(class' = "custom-box-options").attr ("data-show", "$theme === 'custom'") {
            label (for' = "opt-bg") { "Box colour" }
            input(type' = "color", id = "opt-bg", name = "bg", value = o.BgColor).attr ("data-bind:bg", "")
            label (for' = "opt-alpha") { "Box opacity" }
            span (class' = "alpha-control") {
                input(type' = "range", id = "opt-alpha", name = "alpha", min = "0", max = "100", step = "5", value = string o.BgAlpha)
                    .attr ("data-bind:alpha", "")
                span().attr ("data-text", "$alpha + '%'") { $"{o.BgAlpha}%%" }
            }
        }

        label (class' = "checkbox-label") {
            input(type' = "checkbox", name = "ref", value = "1", checked' = o.ShowReference)
                .attr ("data-bind:showref", "")
            " Show reference"
        }
    }

let private previewFrame (src: string) (titleText: string) =
    div (class' = "preview-frame") {
        iframe(src = src).attr ("title", titleText)
    }

let previewPanel (options: DisplayOptions) =
    div (id = "display-preview") { previewFrame (previewPath options) "Overlay preview with a sample verse" }

let previewPanelHtml options = Render.toString (previewPanel options)

// ─── Landing page ──────────────────────────────────────────────────────────

let landingPage preferences (existing: RemoteSession option) =
    let options = DisplayOptions.defaults

    let content =
        Fragment() {
            section (class' = "remote-intro") {
                h1 () { "Remote display" }
                p () {
                    "Show verses over your video in OBS (or on any screen) and change them from a phone or another browser. "
                    "The display shows one verse at a time; you step through passages from the controller."
                }
            }

            match existing with
            | Some session ->
                section (class' = "remote-card") {
                    h2 () { "Your remote display" }
                    p () { "This browser has a remote display set up." }
                    a (href = hostBase session.HostToken, class' = "button-link") { "Open it" }
                }
            | None -> ()

            section (class' = "remote-card") {
                h2 () { "Join as a controller" }
                p () { "Got a code from the host? Enter it to control their display." }
                form (action = "/remote/join", method = "post", class' = "join-form") {
                    label (for' = "join-code", class' = "visually-hidden") { "Code" }
                    input(type' = "text", id = "join-code", name = "code", placeholder = "ABC-DEF", maxlength = 9, required = true, autocomplete = "off")
                        .attr("autocapitalize", "characters")
                        .attr ("spellcheck", "false")
                    button (type' = "submit") { "Join" }
                }
            }

            section (class' = "remote-card") {
                h2 () { "Create a remote display" }
                p () { "Pick a style. You can change it later; the preview shows how a verse will look over video." }

                form(action = "/remote", method = "post", class' = "create-form")
                    .attr ("data-on:change", "@get('/remote/preview-panel')") {
                    displayOptionsFieldset options
                    previewPanel options
                    button (type' = "submit", class' = "primary-button") { "Create remote display" }
                }
            }
        }

    remoteLayout preferences "Remote display" false content

// ─── Join page ─────────────────────────────────────────────────────────────

let joinPage preferences (code: string) (error: string option) =
    let content =
        section (class' = "remote-card") {
            h1 () { "Join a remote display" }
            form (action = "/remote/join", method = "post", class' = "join-form") {
                label (for' = "join-code") { "Enter the code shown on the host's screen" }
                div (class' = "join-row") {
                    input(type' = "text", id = "join-code", name = "code", value = code, placeholder = "ABC-DEF", maxlength = 9, required = true, autofocus = true, autocomplete = "off")
                        .attr("autocapitalize", "characters")
                        .attr ("spellcheck", "false")
                    button (type' = "submit") { "Join" }
                }
            }

            match error with
            | Some message -> p(class' = "form-error").attr ("role", "alert") { message }
            | None -> ()
        }

    remoteLayout preferences "Join remote display" false content

// ─── Controller ────────────────────────────────────────────────────────────

let liveSection (controlUrl: string) (state: RemoteState) =
    let live = RemoteState.liveItem state
    let verse = RemoteState.liveVerse state

    section (id = "remote-live", class' = "remote-live") {
        div (class' = "remote-section-header") {
            h2 () { "On screen" }

            if state.Hidden then
                span (class' = "badge badge-hidden") { "Hidden" }
            elif verse.IsSome then
                span (class' = "badge badge-live") { "Live" }
        }

        match verse with
        | Some v ->
            div (class' = (if state.Hidden then "live-verse is-hidden" else "live-verse")) {
                strong (class' = "live-ref") { verseLabel v }
                p () { v.Text }
            }
        | None -> p (class' = "remote-empty") { "Nothing selected. Look up a passage below." }

        div (class' = "transport") {
            button(type' = "button", class' = "transport-button").attr ("data-on:click", post $"{controlUrl}/prev") { "◀ Prev" }

            // The icon shows what pressing does: open eye to show the verse, closed eye to hide it
            if state.Hidden then
                button(type' = "button", class' = "transport-button visibility-button is-hidden", title = "Show the verse on the display")
                    .attr ("data-on:click", post $"{controlUrl}/unhide") {
                    Views.Icons.eye ()
                    span () { "Show" }
                }
            else
                button(type' = "button", class' = "transport-button visibility-button", title = "Hide the verse from the display")
                    .attr ("data-on:click", post $"{controlUrl}/hide") {
                    Views.Icons.eyeOff ()
                    span () { "Hide" }
                }

            button(type' = "button", class' = "transport-button next-button").attr ("data-on:click", post $"{controlUrl}/next") {
                "Next ▶"
            }
        }

        match live with
        | Some(item, index) when item.Verses.Length > 1 ->
            nav (class' = "verse-chips") {
                for i, v in List.indexed item.Verses do
                    // Mark chapter boundaries in multi-chapter passages
                    let text =
                        if i > 0 && item.Verses.[i - 1].Chapter <> v.Chapter then $"{v.Chapter}:{v.Verse}"
                        else string v.Verse
                    let chip =
                        button(type' = "button", class' = (if i = index then "verse-chip is-current" else "verse-chip"))
                            .attr("title", verseLabel v)
                            .attr ("data-on:click", post $"{controlUrl}/live?item={item.Id}&verse={i}")
                    if i = index then chip.attr ("aria-current", "true") { text } else chip { text }
            }
        | _ -> ()
    }

let queueSection (controlUrl: string) (state: RemoteState) =
    let liveId = state.Live |> Option.map _.ItemId

    section (id = "remote-queue", class' = "remote-queue") {
        div (class' = "remote-section-header") {
            h2 () { "Queue" }

            if state.Items.Length > 1 then
                let clearQueue = post $"{controlUrl}/clear-queue"
                button(type' = "button", class' = "link-button")
                    .attr ("data-on:click", $"confirm('Remove every passage except the one on screen?') && {clearQueue}") {
                    "Clear"
                }
        }

        if state.Items.IsEmpty then
            p (class' = "remote-empty") { "Nothing queued. Use Queue to line up passages ahead of time." }
        else
            ol (class' = "queue-list") {
                for item in state.Items do
                    let isLive = liveId = Some item.Id

                    li (class' = (if isLive then "queue-item is-live" else "queue-item")) {
                        button(type' = "button", class' = "queue-show")
                            .attr ("data-on:click", post $"{controlUrl}/live?item={item.Id}&verse=0") {
                            strong () { item.Reference }
                            small () { pluralVerses item.Verses.Length }
                        }

                        div (class' = "queue-actions") {
                            button(type' = "button", title = "Move up")
                                .attr("aria-label", $"Move {item.Reference} up")
                                .attr ("data-on:click", post $"{controlUrl}/up?item={item.Id}") {
                                "↑"
                            }
                            button(type' = "button", title = "Move down")
                                .attr("aria-label", $"Move {item.Reference} down")
                                .attr ("data-on:click", post $"{controlUrl}/down?item={item.Id}") {
                                "↓"
                            }
                            button(type' = "button", title = "Remove")
                                .attr("aria-label", $"Remove {item.Reference}")
                                .attr ("data-on:click", post $"{controlUrl}/remove?item={item.Id}") {
                                "✕"
                            }
                        }
                    }
            }
    }

let liveSectionHtml controlUrl state = Render.toString (liveSection controlUrl state)

let queueSectionHtml controlUrl state = Render.toString (queueSection controlUrl state)

/// Replaces the live panel when a controller's link has been revoked or the display deleted
let revokedHtml () =
    Render.toString (
        section (id = "remote-live", class' = "remote-live remote-revoked") {
            h2 () { "Disconnected" }
            p () { "This controller link is no longer active. Ask the host for the new code." }
            a (href = "/remote/join", class' = "button-link") { "Enter a new code" }
        }
    )

let controlMessageHtml (message: string option) =
    Render.toString (
        div(id = "control-message").attr ("role", "status") {
            match message with
            | Some m -> p (class' = "form-error") { m }
            | None -> ()
        }
    )

let private resultActions (showUrl: string) (queueUrl: string) (label: string) =
    div (class' = "result-actions") {
        button(type' = "button", class' = "result-show")
            .attr("aria-label", $"Show {label}")
            .attr ("data-on:click", post showUrl) {
            "Show"
        }
        button(type' = "button", class' = "result-queue")
            .attr("aria-label", $"Queue {label}")
            .attr ("data-on:click", post queueUrl) {
            "Queue"
        }
    }

let private referenceActions (controlUrl: string) (reference: string) =
    let encoded = Uri.EscapeDataString reference
    resultActions $"{controlUrl}/show?ref={encoded}" $"{controlUrl}/queue?ref={encoded}" reference

let private suggestionButtons (controlUrl: string) (suggestions: Suggestion list) =
    let lookupUrl = js $"{controlUrl}/lookup"

    div (class' = "suggestions") {
        strong () { "Did you mean: " }

        for s in suggestions do
            button(type' = "button", class' = "link-button")
                .attr ("data-on:click", $"$query = {js s.SuggestedRef}; @get({lookupUrl})") {
                s.SuggestedRef
            }
    }

/// Results for what the controller has typed: a passage preview, suggestions, or search results
let lookupResults (controlUrl: string) (query: string) (result: PassageResult) =
    div (id = "remote-results", class' = "remote-results") {
        match result with
        | Passages(passages, suggestions, notFound) ->
            if not suggestions.IsEmpty then
                suggestionButtons controlUrl suggestions

            for passage in passages do
                div (class' = "result-card") {
                    strong () { passage.Reference }
                    small () { $" · {pluralVerses passage.Verses.Length}" }

                    match passage.Verses with
                    | first :: _ -> p (class' = "result-snippet") { first.Text }
                    | [] -> ()
                }

            for message in notFound do
                p (class' = "not-found-msg") { message }

            if not passages.IsEmpty then
                resultActions $"{controlUrl}/show" $"{controlUrl}/queue" query

        | Suggestions suggestions -> suggestionButtons controlUrl suggestions

        | Search(vectorResults, results, _, _) ->
            if vectorResults.IsEmpty && results.IsEmpty then
                p () { "No verses found." }

            if not vectorResults.IsEmpty then
                h3 (class' = "results-heading") { "Related passages" }

                for r in vectorResults do
                    div (class' = "result-row") {
                        div (class' = "result-text") {
                            strong () { r.Reference }
                            " — "
                            r.Text
                        }
                        referenceActions controlUrl r.Reference
                    }

            if not results.IsEmpty then
                h3 (class' = "results-heading") { $"Verses containing \"{query}\"" }

                for r in results do
                    div (class' = "result-row search-result") {
                        div (class' = "result-text") {
                            strong () { r.Reference }
                            " — "
                            Views.highlightText query r.Text
                        }
                        referenceActions controlUrl r.Reference
                    }

        | Empty -> ()
    }

let lookupResultsHtml controlUrl query result = Render.toString (lookupResults controlUrl query result)

let emptyResultsHtml () = Render.toString (div (id = "remote-results", class' = "remote-results") { })

let private keyboardShortcuts (controlUrl: string) =
    let next = post $"{controlUrl}/next"
    let previous = post $"{controlUrl}/prev"
    let toggleHidden = post $"{controlUrl}/toggle-hidden"

    String.concat " " [
        "evt.target.closest('input, select, textarea') || evt.ctrlKey || evt.metaKey || evt.altKey ? null"
        $": ['ArrowRight', 'PageDown'].includes(evt.key) ? (evt.preventDefault(), {next})"
        $": ['ArrowLeft', 'PageUp'].includes(evt.key) ? (evt.preventDefault(), {previous})"
        // B and . are what presentation clickers send for their black-screen button
        $": ['h', 'H', 'b', 'B', '.'].includes(evt.key) ? {toggleHidden}"
        ": null"
    ]

/// The full controller UI; used on its own page (phones) and embedded on the host page
let controller (session: RemoteSession) =
    let controlUrl = controlBase session.ControlToken
    let streamUrl = js $"{controlUrl}/stream"
    let lookupUrl = js $"{controlUrl}/lookup"

    div(class' = "remote-controller")
        .attr("data-signals:_online", "false")
        .attr ("data-on:keydown__window", keyboardShortcuts controlUrl) {
        div()
            .attr("id", "remote-connection")
            .attr("hidden", "")
            .attr(
                "data-init",
                $"@get({streamUrl}, {{retry: 'always', retryMaxCount: Infinity, retryMaxWait: 15000, requestCancellation: 'cleanup'}})")
            .attr (
                "data-on:datastar-fetch",
                "evt.detail.el === el && ['retrying', 'retries-failed', 'error'].includes(evt.detail.type) && ($_online = false)")

        p(class' = "connection-status").attr("role", "status").attr ("data-class:is-online", "$_online") {
            span (class' = "status-dot") { }
            span().attr ("data-text", "$_online ? 'Connected' : 'Connecting…'") { "Connecting…" }
        }

        liveSection controlUrl session.State

        form(class' = "remote-lookup").attr ("data-on:submit", post (controlUrl + "/show")) {
            label (for' = "q") { "Passage or words to find" }

            div (class' = "search-bar") {
                div (class' = "search-input-wrap") {
                    input(type' = "search", id = "q", name = "query", placeholder = "e.g. John 3:16-18 or love one another", autocomplete = "off")
                        .attr("enterkeyhint", "go")
                        .attr("data-bind:query", "")
                        .attr ("data-on:input__debounce.400ms", $"$query.trim().length >= 2 && @get({lookupUrl})")

                    div (id = "autocomplete-list", class' = "autocomplete-list") { }
                }

                button (type' = "submit") { "Show" }
                button(type' = "button", class' = "secondary-button").attr ("data-on:click", post (controlUrl + "/queue")) { "Queue" }
            }

            div(id = "control-message").attr ("role", "status") { }
        }

        div (id = "remote-results", class' = "remote-results") { }

        queueSection controlUrl session.State
    }

let controlPage preferences (session: RemoteSession) =
    let content =
        Fragment() {
            h1 (class' = "visually-hidden") { "Remote control" }
            controller session
        }

    remoteLayout preferences "Remote control" true content

// ─── Host page ─────────────────────────────────────────────────────────────

let displayLinkPanel (origin: string) (session: RemoteSession) =
    let path = displayPath session

    div (id = "display-link", class' = "display-link") {
        copyRow "display" "display-url" "Display URL (OBS browser source)" (origin + path)
        previewFrame path "Live preview of your display"
    }

let displayLinkPanelHtml origin session = Render.toString (displayLinkPanel origin session)

// The setup sections can be put away so a host who is set up sees only the controls. The choice is a
// cookie the server reads: the page renders with it, and the toggle posts and gets the sections patched in.

let private setupSectionIds = "host-intro host-setup-obs host-setup-pairing host-setup-delete"

/// A hidden setup section keeps its id so the toggle can patch its content back in
let private putAway (id': string) = section(id = id').attr ("hidden", "")

let hostIntro (session: RemoteSession) (showSetup: bool) =
    let host = hostBase session.HostToken

    section (id = "host-intro", class' = "remote-intro") {
        div (class' = "host-title-row") {
            h1 () { "Your remote display" }

            button(type' = "button", class' = "secondary-button setup-toggle")
                .attr("aria-controls", setupSectionIds)
                .attr("aria-expanded", (if showSetup then "true" else "false"))
                .attr ("data-on:click", post $"""{host}/setup?show={if showSetup then "0" else "1"}""") {
                if showSetup then "Controls only" else "Show setup"
            }
        }

        if showSetup then
            p () {
                strong () { "Bookmark this page." }
                " It's how you get back to manage this display. This browser remembers it too, under "
                a (href = "/remote", class' = "nav-secondary") { "Remote display" }
                "."
            }
    }

let hostObsSection (origin: string) (session: RemoteSession) (showSetup: bool) =
    let id' = "host-setup-obs"

    if not showSetup then putAway id'
    else
        section (id = id', class' = "remote-card") {
            h2 () { "1. Add the display to OBS or a projector" }

            ol (class' = "remote-steps") {
                li () { "In OBS, add a Browser source, then paste the display URL below and set the width to 1920 and height to 1080." }
                li () { "For a projector or TV, open the display URL full screen in a browser on that screen. Fill the screen makes verses as large as they fit." }
                li () { "Changing the style below changes the URL, so update OBS or reload the projector's page if you do." }
            }

            form(class' = "display-settings").attr ("data-on:change", post (hostBase session.HostToken + "/display")) {
                displayOptionsFieldset session.Display
            }

            displayLinkPanel origin session
        }

let hostPairingSection (origin: string) (session: RemoteSession) (qrSvg: string) (showSetup: bool) =
    let id' = "host-setup-pairing"
    let host = hostBase session.HostToken

    if not showSetup then putAway id'
    else
        section (id = id', class' = "remote-card") {
            h2 () { "2. Connect a phone or another browser" }

            div (class' = "pairing") {
                div (class' = "pairing-qr") {
                    raw qrSvg
                }

                div (class' = "pairing-details") {
                    p () { "Scan the QR code, or open " }
                    p () { code () { $"{origin}/remote/join" } }
                    p () { "and enter:" }
                    p (class' = "pair-code") { Tokens.formatPairCode session.PairCode }
                }
            }

            copyRow "control" "control-url" "Controller link" (origin + controlBase session.ControlToken)

            form (action = $"{host}/reset", method = "post", class' = "inline-form") {
                button(type' = "submit", class' = "secondary-button")
                    .attr ("data-on:click", "confirm('Disconnect every controller and make a new code and link?') || evt.preventDefault()") {
                    "Reset code and link"
                }
                small () { " Disconnects every controller." }
            }
        }

let hostControlsHeading (showSetup: bool) =
    h2 (id = "host-controls-heading") { if showSetup then "3. Control" else "Control" }

let hostDeleteSection (session: RemoteSession) (showSetup: bool) =
    let id' = "host-setup-delete"

    if not showSetup then putAway id'
    else
        section (id = id', class' = "remote-card remote-danger") {
            details () {
                summary () { "Delete this remote display" }
                p () { "The OBS display link and every controller link will stop working. This can't be undone." }

                form (action = $"{hostBase session.HostToken}/delete", method = "post") {
                    button(type' = "submit", class' = "danger-button")
                        .attr ("data-on:click", "confirm('Delete this remote display?') || evt.preventDefault()") {
                        "Delete remote display"
                    }
                }
            }
        }

/// Everything the setup toggle changes, for patching in place
let hostSetupPatches origin session qrSvg showSetup = [
    Render.toString (hostIntro session showSetup)
    Render.toString (hostObsSection origin session showSetup)
    Render.toString (hostPairingSection origin session qrSvg showSetup)
    Render.toString (hostControlsHeading showSetup)
    Render.toString (hostDeleteSection session showSetup)
]

let hostPage preferences (origin: string) (session: RemoteSession) (qrSvg: string) (showSetup: bool) =
    let content =
        Fragment() {
            hostIntro session showSetup
            hostObsSection origin session showSetup
            hostPairingSection origin session qrSvg showSetup

            section (class' = "remote-card") {
                hostControlsHeading showSetup
                p (class' = "hint") {
                    "Keyboard: → or Page Down for next, ← or Page Up for previous, H or B to hide or show. Works with most presentation clickers."
                }

                controller session
            }

            hostDeleteSection session showSetup
        }

    remoteLayout preferences "Your remote display" true content
