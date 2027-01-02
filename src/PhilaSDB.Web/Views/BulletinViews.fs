module PhilaSDB.Web.Views.BulletinViews

open System
open System.Globalization
open Oxpecker.ViewEngine
open PhilaSDB.Web.BulletinService
open PhilaSDB.Web.Domain
open PhilaSDB.Web.OsisBible
open PhilaSDB.Web.Views.Components
open PhilaSDB.Web.Views.Layout

let formatDateStr (dateStr: string) (format: string) =
    match DateOnly.TryParseExact(dateStr, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None) with
    | true, d -> d.ToString(format, CultureInfo.InvariantCulture)
    | false, _ -> dateStr

let private scriptureView (bibleBaseUrl: string) (titleText: string) (reference: string) =
    let encoded = Uri.EscapeDataString(reference)
    let url = $"{bibleBaseUrl.TrimEnd('/')}/passage?search={encoded}"

    div (class' = "scripture") {
        b () { $"{titleText}:" }
        raw " "
        a (href = url, target = "_blank", rel = "noopener noreferrer") { reference }
    }

let private passageView (bible: OsisBibleStore) (reference: string) : HtmlElement =
    let verses = bible.GetPassage(reference)

    if verses.IsEmpty then
        Fragment() :> HtmlElement
    else
        em () {
            for v in verses do
                sup () { string v.Verse }
                v.Text
        }
        :> HtmlElement

let private songView (store: BulletinStore) (songRef: SongRef) : HtmlElement =
    match store.ResolveSong(songRef) with
    | None -> Fragment() :> HtmlElement
    | Some song ->
        div (class' = "song") {
            match song.Url, song.HymnNumber with
            | Some url, None -> a (href = url, target = "_blank", rel = "noopener noreferrer") { song.Title }
            | _ -> em () { song.Title }

            match song.HymnNumber with
            | Some num ->
                let hymnalName = song.Hymnal |> Option.defaultValue ""

                div () {
                    match song.Url with
                    | Some url ->
                        a (href = url, target = "_blank", rel = "noopener noreferrer") {
                            $"{hymnalName} #{num}"
                        }
                    | None -> $"{hymnalName} #{num}"
                }
            | None -> ()

            match song.Artist with
            | Some artist -> div () { $"by {artist}" }
            | None -> ()

            match song.AdditionalInfo with
            | Some info -> div () { $"by {info}" }
            | None -> ()
        }

let private announcementView (aItem: Announcement) =
    div (class' = "announcement") {
        b () {
            formatDateStr aItem.StartDate "MMMM d"

            match aItem.Time with
            | Some t -> span () { $" @ {t}" }
            | None -> ()

            match aItem.EndDate with
            | Some ed ->
                let endDay = formatDateStr ed "d"
                span () { $" - {endDay}" }
            | None -> ()
        }

        div () { aItem.Description }

        match aItem.AdditionalInfo with
        | Some info -> i () { info }
        | None -> ()

        match aItem.Location with
        | Some loc ->
            div () {
                address () { small () { loc } }
            }
        | None -> ()

        match aItem.Link with
        | Some linkInfo ->
            div (class' = "hide-on-print") {
                a (href = linkInfo.Href, target = "_blank", rel = "noopener noreferrer") { linkInfo.Name }
            }
        | None -> ()
    }

let private worshipItemView (bibleBaseUrl: string) (bible: OsisBibleStore) (store: BulletinStore) (item: WorshipItem) : HtmlElement =
    match item with
    | WorshipLeader name ->
        div (class' = "item") {
            b () { "Worship Leader:" }
            $" {name}"
        }

    | ThoughtOfTheDay(reference, presentedBy) ->
        div (class' = "item") {
            scriptureView bibleBaseUrl "Thought of the Day" reference
            passageView bible reference

            match presentedBy with
            | Some p -> div () { i () { p } }
            | None -> ()
        }

    | SongItem(label, songRef, presentedBy) ->
        div (class' = "item") {
            div () { b () { label } }
            songView store songRef

            match presentedBy with
            | Some p -> div () { i () { p } }
            | None -> ()
        }

    | TextItem(label, contentOpt, italic, smallText, presentedBy) ->
        div (class' = "item") {
            match contentOpt with
            | Some text ->
                let inner: HtmlElement =
                    if italic then i () { text } else Fragment() { text }

                div () {
                    if smallText then
                        small () { b () { inner } }
                    else
                        b () { inner }
                }
            | None -> ()

            div () { b () { label } }

            match presentedBy with
            | Some p -> div () { i () { p } }
            | None -> ()
        }

    | ScriptureItem(label, reference, showPassage, presentedBy) ->
        div (class' = "item") {
            scriptureView bibleBaseUrl label reference

            if showPassage then
                passageView bible reference

            match presentedBy with
            | Some p -> div () { i () { p } }
            | None -> ()
        }

    | TithesAndOffering(songRef, presentedBy) ->
        Fragment() {
            div (class' = "item") {
                div () {
                    b () { "Tithes and Offering" }
                    raw " "

                    span (class' = "hide-on-print donate-link") {
                        a (href = "/giving", target = "_blank") { "Giving (Click Here)" }
                    }
                }

                songView store songRef
            }

            div (class' = "item") {
                div () { b () { "Prayer for Tithes and Offering" } }

                match presentedBy with
                | Some p -> div () { i () { p } }
                | None -> ()
            }
        }

    | Youth ->
        div (class' = "item") {
            div () {
                small () {
                    b () {
                        i () { "*Children and young people separate into Young Leaders Church*" }
                    }
                }
            }
        }

    | MessageItem msg ->
        div (class' = "item") {
            div () { b () { "Message" } }
            em () { msg.Title }
            div () { b () { msg.Speaker } }
        }

    | CommunionItem communion ->
        div (class' = "item") {
            div () {
                b () { "Communion" }

                if not (String.IsNullOrWhiteSpace(communion.Description)) then
                    raw " "
                    small () { em () { communion.Description } }
            }

            div () {
                small () {
                    em () { "Participation is open to all who are in good relationship with the Lord" }
                }
            }

            for song in communion.Songs do
                songView store song
        }

    | CustomItem(label, contentOpt, songOpt, presentedBy) ->
        div (class' = "item") {
            div () {
                match songOpt with
                | Some song -> songView store song
                | None -> ()

                b () { label }

                match contentOpt with
                | Some text -> div () { text }
                | None -> ()

                match presentedBy with
                | Some p -> div () { i () { p } }
                | None -> ()
            }
        }

let bulletinBodyContent (bibleBaseUrl: string) (bible: OsisBibleStore) (store: BulletinStore) (bulletin: Bulletin) =
    div (class' = "bulletin-sheet container") {
        div (class' = "left-column") {
            h1 () { formatDateStr bulletin.Date "MMMM d, yyyy" }

            section (class' = "sabbath-school") {
                h2 () { "Sabbath School @ 11am" }

                div () {
                    b () { "Topic:" }
                    $" \"{bulletin.SabbathSchool.Topic}\""
                }

                scriptureView bibleBaseUrl "Study" bulletin.SabbathSchool.Study
                scriptureView bibleBaseUrl "Background" bulletin.SabbathSchool.Background
                scriptureView bibleBaseUrl "Devotional" bulletin.SabbathSchool.Devotional
            }

            section (class' = "announcements") {
                h2 () { "Announcements" }

                for aItem in bulletin.Announcements do
                    announcementView aItem
            }

            for note in bulletin.Notes do
                div (class' = "notes") { b () { note } }
        }

        div (class' = "right-column") {
            section () {
                div (class' = "item") { h2 () { "Divine Worship" } }

                for item in bulletin.WorshipService do
                    worshipItemView bibleBaseUrl bible store item
            }
        }
    }

let standaloneBulletinPage (bibleBaseUrl: string) (bible: OsisBibleStore) (store: BulletinStore) (bulletin: Bulletin) =
    html (lang = "en") {
        head () {
            meta (charset = "UTF-8")
            meta (name = "viewport", content = "width=device-width, initial-scale=1.0")
            link (rel = "icon", type' = "image/x-icon", href = "/favicon.ico")
            link (rel = "stylesheet", href = "/css/bulletin.css?v=1")
            let formattedDate = formatDateStr bulletin.Date "MMMM dd, yyyy"
            title () { $"Philadelphia Seventh Day Baptist Church | Bulletin | {formattedDate}" }
        }

        body () { bulletinBodyContent bibleBaseUrl bible store bulletin }
    }

let latestBulletinPage
    (status: LivestreamStatus)
    (bibleBaseUrl: string)
    (bible: OsisBibleStore)
    (store: BulletinStore)
    (bulletinOpt: Bulletin option)
    =
    let titleText =
        bulletinOpt
        |> Option.map (fun b -> formatDateStr b.Date "MMMM dd, yyyy")
        |> Option.defaultValue "Bulletin"

    let content : HtmlElement =
        match bulletinOpt with
        | Some b ->
            div () {
                breadcrumb [ "Home", Some "/"; "Bulletin", None ]

                div (style = "margin-bottom: 1rem;") {
                    a (href = $"/bulletin/{b.Date}", target = "_blank") { "Printable Version" }
                    raw " &middot; "
                    a (href = "/bulletin/archive") { "Bulletin Archive" }
                }

                bulletinBodyContent bibleBaseUrl bible store b

                div (style = "margin-top: 1.5rem;") {
                    a (href = "/bulletin/archive") { "Bulletin Archive" }
                }
            }
            :> HtmlElement
        | None ->
            article () {
                h1 () { "No bulletins available" }
                p () { "Check back later for upcoming service bulletins." }
            }
            :> HtmlElement

    mainLayout
        titleText
        "bulletin"
        "Philadelphia Seventh Day Baptist Church"
        status
        false
        [ link (rel = "stylesheet", href = "/css/bulletin.css?v=1") :> HtmlElement ]
        content

let bulletinArchivePage (status: LivestreamStatus) (bulletins: Bulletin list) =
    let content =
        Fragment() {
            breadcrumb [ "Home", Some "/"; "Bulletin", Some "/bulletin"; "Archive", None ]

            section (class' = "bulletin-archive") {
                h1 () { "Bulletin Archive" }

                ul (class' = "bulletin-list") {
                    for b in bulletins do
                        li () {
                            a (href = $"/bulletin/{b.Date}", target = "_blank") {
                                formatDateStr b.Date "MMMM d, yyyy"
                            }
                        }
                }
            }
        }

    mainLayout "Bulletin Archive" "bulletin/archive" "Philadelphia Seventh Day Baptist Church" status false [] content
