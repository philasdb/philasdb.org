module PhilaSDB.Web.BulletinService

open System
open System.Globalization
open System.IO
open System.Text.Json
open Microsoft.Extensions.Logging
open PhilaSDB.Web.Domain

[<Literal>]
let DefaultHymnalCode = "HHOF1980"

type HymnEntry =
    { Number: int
      Title: string
      Url: string }

type HymnalData =
    { Name: string
      Code: string
      Hymns: Map<int, HymnEntry> }

let private tryGetProp (name: string) (el: JsonElement) =
    let mutable prop = Unchecked.defaultof<JsonElement>
    if el.ValueKind = JsonValueKind.Object && el.TryGetProperty(name, &prop) && prop.ValueKind <> JsonValueKind.Null then
        Some prop
    else
        None

let private getStringProp (name: string) (el: JsonElement) =
    tryGetProp name el
    |> Option.bind (fun p ->
        if p.ValueKind = JsonValueKind.String then
            let s = p.GetString()
            if String.IsNullOrEmpty(s) then None else Some s
        elif p.ValueKind = JsonValueKind.Number then
            Some(p.GetRawText())
        else
            None)

let private getBoolProp (name: string) (el: JsonElement) =
    tryGetProp name el
    |> Option.map (fun p -> p.ValueKind = JsonValueKind.True)
    |> Option.defaultValue false

let private parseSongElement (el: JsonElement) : SongRef option =
    match el.ValueKind with
    | JsonValueKind.Number ->
        let mutable n = 0
        if el.TryGetInt32(&n) then Some(HymnNumber n) else None
    | JsonValueKind.Object ->
        let title = getStringProp "title" el |> Option.defaultValue ""
        Some(
            CustomSong
                { Title = title
                  Hymnal = getStringProp "hymnal" el
                  HymnNumber = getStringProp "hymnNumber" el
                  Artist = getStringProp "artist" el
                  AdditionalInfo = getStringProp "additionalInfo" el
                  Url = getStringProp "url" el }
        )
    | _ -> None

let private parseAnnouncement (el: JsonElement) : Announcement =
    let link =
        tryGetProp "link" el
        |> Option.bind (fun l ->
            match getStringProp "href" l, getStringProp "name" l with
            | Some href, Some name -> Some { Href = href; Name = name }
            | _ -> None)

    { StartDate = getStringProp "startDate" el |> Option.defaultValue ""
      EndDate = getStringProp "endDate" el
      Time = getStringProp "time" el
      Description = getStringProp "description" el |> Option.defaultValue ""
      AdditionalInfo = getStringProp "additionalInfo" el
      Location = getStringProp "location" el
      Link = link }

let private parseMessage (el: JsonElement) : MessageInfo =
    { Title = getStringProp "title" el |> Option.defaultValue ""
      Speaker = getStringProp "speaker" el |> Option.defaultValue "" }

let private parseCommunion (el: JsonElement) : CommunionInfo =
    let songs =
        tryGetProp "songs" el
        |> Option.map (fun arr ->
            if arr.ValueKind = JsonValueKind.Array then
                arr.EnumerateArray() |> Seq.choose parseSongElement |> Seq.toList
            else
                [])
        |> Option.defaultValue []

    { Name = getStringProp "name" el |> Option.defaultValue ""
      Description = getStringProp "description" el |> Option.defaultValue ""
      Songs = songs }

let private parseWorshipItem (el: JsonElement) : WorshipItem option =
    let presentedBy = getStringProp "presentedBy" el
    match getStringProp "type" el with
    | Some "worshipLeader" ->
        Some(WorshipLeader(getStringProp "name" el |> Option.defaultValue ""))
    | Some "thoughtOfTheDay" ->
        Some(ThoughtOfTheDay(getStringProp "reference" el |> Option.defaultValue "", presentedBy))
    | Some "song" ->
        tryGetProp "song" el
        |> Option.bind parseSongElement
        |> Option.map (fun song -> SongItem(getStringProp "label" el |> Option.defaultValue "", song, presentedBy))
    | Some "text" ->
        Some(
            TextItem(
                getStringProp "label" el |> Option.defaultValue "",
                getStringProp "content" el,
                getBoolProp "italic" el,
                getBoolProp "small" el,
                presentedBy
            )
        )
    | Some "scripture" ->
        Some(
            ScriptureItem(
                getStringProp "label" el |> Option.defaultValue "",
                getStringProp "reference" el |> Option.defaultValue "",
                getBoolProp "showPassage" el,
                presentedBy
            )
        )
    | Some "tithesAndOffering" ->
        tryGetProp "song" el
        |> Option.bind parseSongElement
        |> Option.map (fun song -> TithesAndOffering(song, presentedBy))
    | Some "youth" -> Some Youth
    | Some "message" ->
        tryGetProp "message" el |> Option.map (parseMessage >> MessageItem)
    | Some "communion" ->
        tryGetProp "communion" el |> Option.map (parseCommunion >> CommunionItem)
    | Some "custom" ->
        let song = tryGetProp "song" el |> Option.bind parseSongElement
        Some(CustomItem(getStringProp "label" el |> Option.defaultValue "", getStringProp "content" el, song, presentedBy))
    | _ -> None

let private migrateV1WorshipItems (root: JsonElement) : WorshipItem list =
    let items = ResizeArray<WorshipItem>()

    getStringProp "worshipLeader" root
    |> Option.iter (fun name -> items.Add(WorshipLeader name))

    getStringProp "thoughtOfTheDay" root
    |> Option.iter (fun reference -> items.Add(ThoughtOfTheDay(reference, None)))

    tryGetProp "openingSong" root
    |> Option.bind parseSongElement
    |> Option.iter (fun song -> items.Add(SongItem("Opening Song", song, None)))

    items.Add(TextItem("Welcome of New Visitors", None, false, false, None))
    items.Add(TextItem("Opening Prayer", Some "*Prayer Requests*", true, true, None))

    getStringProp "responsiveReading" root
    |> Option.iter (fun reference -> items.Add(ScriptureItem("Responsive Reading", reference, false, None)))

    let tithesSong = tryGetProp "tithesAndOfferingSong" root |> Option.bind parseSongElement
    tithesSong |> Option.iter (fun song -> items.Add(TithesAndOffering(song, None)))

    if getBoolProp "youth" root then
        items.Add(Youth)

    let specialMusic = tryGetProp "specialMusic" root |> Option.bind parseSongElement
    match specialMusic, tithesSong with
    | Some song, None ->
        items.Add(TextItem("Special Music", None, false, false, None))
        items.Add(SongItem("Special Music", song, None))
    | _ -> ()

    tryGetProp "message" root
    |> Option.iter (fun m -> items.Add(MessageItem(parseMessage m)))

    tryGetProp "communion" root
    |> Option.iter (fun c -> items.Add(CommunionItem(parseCommunion c)))

    getStringProp "itemAfterMessage" root
    |> Option.iter (fun label ->
        let song = tryGetProp "itemAfterMessageSong" root |> Option.bind parseSongElement
        items.Add(CustomItem(label, None, song, None)))

    tryGetProp "closingSong" root
    |> Option.bind parseSongElement
    |> Option.iter (fun song -> items.Add(SongItem("Closing Song", song, None)))

    items.Add(TextItem("Closing Prayer & Benediction", None, false, false, None))

    items |> Seq.toList

let private parseBulletinFile (path: string) : Bulletin =
    use doc = JsonDocument.Parse(File.ReadAllText(path))
    let root = doc.RootElement
    let dateStr = getStringProp "date" root |> Option.defaultValue (Path.GetFileNameWithoutExtension(path))
    let parsedDate = DateOnly.ParseExact(dateStr, "yyyy-MM-dd", CultureInfo.InvariantCulture)

    let ss =
        tryGetProp "sabbathSchool" root
        |> Option.map (fun s ->
            { Topic = getStringProp "topic" s |> Option.defaultValue ""
              Study = getStringProp "study" s |> Option.defaultValue ""
              Background = getStringProp "background" s |> Option.defaultValue ""
              Devotional = getStringProp "devotional" s |> Option.defaultValue "" })
        |> Option.defaultValue { Topic = ""; Study = ""; Background = ""; Devotional = "" }

    let announcements =
        tryGetProp "announcements" root
        |> Option.map (fun arr ->
            if arr.ValueKind = JsonValueKind.Array then
                arr.EnumerateArray() |> Seq.map parseAnnouncement |> Seq.toList
            else
                [])
        |> Option.defaultValue []

    let notes =
        tryGetProp "notes" root
        |> Option.map (fun arr ->
            if arr.ValueKind = JsonValueKind.Array then
                arr.EnumerateArray()
                |> Seq.choose (fun n -> if n.ValueKind = JsonValueKind.String then Some(n.GetString()) else None)
                |> Seq.toList
            else
                [])
        |> Option.defaultValue []

    let version =
        tryGetProp "version" root
        |> Option.bind (fun v ->
            let mutable n = 0
            if v.ValueKind = JsonValueKind.Number && v.TryGetInt32(&n) then Some n else None)
        |> Option.defaultValue 1

    let worshipService =
        if version = 2 then
            let baseItems =
                tryGetProp "worshipService" root
                |> Option.map (fun arr ->
                    if arr.ValueKind = JsonValueKind.Array then
                        arr.EnumerateArray() |> Seq.choose parseWorshipItem |> Seq.toList
                    else
                        [])
                |> Option.defaultValue []

            if getBoolProp "youth" root then
                baseItems @ [ Youth ]
            else
                baseItems
        else
            migrateV1WorshipItems root

    { Date = dateStr
      ParsedDate = parsedDate
      SabbathSchool = ss
      Announcements = announcements
      Notes = notes
      WorshipService = worshipService }

let private loadHymnals (path: string) : Map<string, HymnalData> =
    if not (File.Exists(path)) then
        Map.empty
    else
        use doc = JsonDocument.Parse(File.ReadAllText(path))
        doc.RootElement.EnumerateArray()
        |> Seq.map (fun h ->
            let name = getStringProp "Name" h |> Option.defaultValue ""
            let code = getStringProp "Code" h |> Option.defaultValue ""
            let hymns =
                tryGetProp "Hymns" h
                |> Option.map (fun arr ->
                    arr.EnumerateArray()
                    |> Seq.choose (fun item ->
                        match tryGetProp "Number" item with
                        | Some numEl when numEl.ValueKind = JsonValueKind.Number ->
                            let num = numEl.GetInt32()
                            Some(
                                num,
                                { Number = num
                                  Title = getStringProp "Title" item |> Option.defaultValue ""
                                  Url = getStringProp "Url" item |> Option.defaultValue "" }
                            )
                        | _ -> None)
                    |> Map.ofSeq)
                |> Option.defaultValue Map.empty

            code, { Name = name; Code = code; Hymns = hymns })
        |> Map.ofSeq

type BulletinStore(dataDir: string, logger: ILogger<BulletinStore>) =
    let hymnals = loadHymnals (Path.Combine(dataDir, "hymnals.json"))

    let bulletins =
        let bulletinsDir = Path.Combine(dataDir, "bulletins")
        if not (Directory.Exists(bulletinsDir)) then
            logger.LogWarning("Bulletins directory not found at {Dir}", bulletinsDir)
            []
        else
            Directory.GetFiles(bulletinsDir, "*.json")
            |> Seq.choose (fun file ->
                try
                    Some(parseBulletinFile file)
                with ex ->
                    logger.LogError(ex, "Failed to parse bulletin file {File}", file)
                    None)
            |> Seq.sortByDescending (fun b -> b.ParsedDate)
            |> Seq.toList

    let byDate = bulletins |> Seq.map (fun b -> b.Date, b) |> Map.ofSeq

    member _.GetAll() = bulletins
    member _.GetLatest() = bulletins |> List.tryHead
    member _.TryGetByDate(date: string) = byDate |> Map.tryFind date

    member _.ResolveSong(songRef: SongRef, ?hymnalCode: string) : SongInfo option =
        let code = defaultArg hymnalCode DefaultHymnalCode
        match songRef with
        | HymnNumber num ->
            hymnals
            |> Map.tryFind code
            |> Option.bind (fun hymnal ->
                hymnal.Hymns
                |> Map.tryFind num
                |> Option.map (fun hymn ->
                    { Title = hymn.Title
                      Hymnal = Some hymnal.Name
                      HymnNumber = Some(string hymn.Number)
                      Artist = None
                      AdditionalInfo = None
                      Url = Some hymn.Url }))
        | CustomSong info ->
            match hymnalCode, info.HymnNumber with
            | Some c, Some numStr ->
                match Int32.TryParse(numStr) with
                | true, num ->
                    match hymnals |> Map.tryFind c with
                    | Some hymnal ->
                        let hymn = hymnal.Hymns |> Map.tryFind num
                        Some
                            { info with
                                Hymnal = Some hymnal.Name
                                Url = hymn |> Option.map _.Url |> Option.orElse info.Url
                                HymnNumber = hymn |> Option.map (fun h -> string h.Number) |> Option.orElse info.HymnNumber
                                Title = hymn |> Option.map _.Title |> Option.defaultValue info.Title }
                    | None -> Some info
                | false, _ -> Some info
            | _ -> Some info
