module PhilaSDB.Bible.Remote

open System
open System.Buffers.Text
open System.Security.Cryptography
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Microsoft.Data.Sqlite
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging
open Microsoft.Extensions.Options
open FsToolkit.ErrorHandling
open Domain

// ─── Configuration ─────────────────────────────────────────────────────────

[<CLIMutable>]
type RemoteConfig = {
    ConnectionString: string
    /// Sessions with no activity for this many days are deleted
    IdleDays: int
}

let validateConfig (config: RemoteConfig) =
    validation {
        do!
            if String.IsNullOrWhiteSpace config.ConnectionString then
                Error "RemoteDb connection string must not be empty"
            else
                Ok ()
        do!
            if config.IdleDays < 1 || config.IdleDays > 3650 then
                Error $"Remote:IdleDays must be between 1 and 3650, got {config.IdleDays}"
            else
                Ok ()
        return config
    }

// ─── Display options (query string on the OBS display URL) ─────────────────

type DisplayOptions = {
    Position: string
    Size: string
    Theme: string
    Align: string
    ShowReference: bool
    /// Box colour as #rrggbb, used by the "custom" theme
    BgColor: string
    /// Box opacity, 0 (invisible) to 100 (solid), used by the "custom" theme
    BgAlpha: int
}

module DisplayOptions =
    let positions = [ "bottom", "Bottom (lower third)"; "center", "Centre"; "top", "Top" ]
    let sizes = [ "small", "Small"; "medium", "Medium"; "large", "Large"; "x-large", "Extra large"; "fill", "Fill the screen" ]
    let themes = [ "dark", "Dark box"; "light", "Light box"; "custom", "Custom box"; "clear", "Text only (shadowed)" ]
    let aligns = [ "center", "Centre"; "left", "Left" ]

    let defaults = {
        Position = "bottom"
        Size = "medium"
        Theme = "dark"
        Align = "center"
        ShowReference = true
        BgColor = "#0a0c12"
        BgAlpha = 80
    }

    let private validated options fallback (value: string) =
        if options |> List.exists (fun (key, _) -> key = value) then value else fallback

    let create position size theme align showReference = {
        Position = validated positions defaults.Position position
        Size = validated sizes defaults.Size size
        Theme = validated themes defaults.Theme theme
        Align = validated aligns defaults.Align align
        ShowReference = showReference
        BgColor = defaults.BgColor
        BgAlpha = defaults.BgAlpha
    }

    let private isHexColor (value: string) =
        not (isNull value) && value.Length = 7 && value[0] = '#' && (value.Substring(1) |> Seq.forall Char.IsAsciiHexDigit)

    /// Invalid colours fall back to the default; the alpha is clamped to 0-100
    let withBackground (color: string) (alpha: int) (o: DisplayOptions) =
        { o with
            BgColor = if isHexColor color then color.ToLowerInvariant() else defaults.BgColor
            BgAlpha = max 0 (min 100 alpha) }

    let private parseAlpha (value: string) =
        match Int32.TryParse value with
        | true, n -> n
        | _ -> defaults.BgAlpha

    /// Build from query-string style lookups; anything missing or invalid falls back to the default
    let fromQuery (tryGet: string -> string option) =
        let get key = tryGet key |> Option.defaultValue ""
        create (get "position") (get "size") (get "theme") (get "align") (tryGet "ref" <> Some "0")
        |> withBackground (get "bg") (parseAlpha (get "alpha"))

    /// For form and signal values, where the alpha may arrive as a string
    let withBackgroundText (color: string) (alpha: string) = withBackground color (parseAlpha alpha)

    /// The box colour as a CSS rgba() value
    let backgroundCss (o: DisplayOptions) =
        let channel i = Convert.ToInt32(o.BgColor.Substring(i, 2), 16)
        let a = (float o.BgAlpha / 100.0).ToString("0.##", Globalization.CultureInfo.InvariantCulture)
        $"rgba({channel 1}, {channel 3}, {channel 5}, {a})"

    /// Black or white, whichever reads better on the box colour
    let textColorCss (o: DisplayOptions) =
        let channel (color: string) i =
            let value = float (Convert.ToInt32(color.Substring(i, 2), 16)) / 255.0
            if value <= 0.04045 then value / 12.92 else ((value + 0.055) / 1.055) ** 2.4
        let luminance color =
            0.2126 * channel color 1 + 0.7152 * channel color 3 + 0.0722 * channel color 5
        let background = luminance o.BgColor
        let dark = luminance "#16181d"
        let darkContrast = (max background dark + 0.05) / (min background dark + 0.05)
        let whiteContrast = 1.05 / (background + 0.05)
        if darkContrast > whiteContrast then "#16181d" else "#fff"

    let toQueryString (o: DisplayOptions) =
        let showRef = if o.ShowReference then "1" else "0"
        $"position={o.Position}&size={o.Size}&theme={o.Theme}&align={o.Align}&ref={showRef}&bg={Uri.EscapeDataString o.BgColor}&alpha={o.BgAlpha}"

// ─── Remote state: a queue of passages and a cursor on the live verse ──────

type QueueItem = {
    Id: string
    Reference: string
    Verses: ParsedVerse list
}

type LiveCursor = { ItemId: string; VerseIndex: int }

type RemoteState = {
    Items: QueueItem list
    Live: LiveCursor option
    Hidden: bool
}

type Command =
    /// Insert after the live item and put the first verse on screen
    | Show of QueueItem list
    /// Append to the end of the queue without changing the screen
    | Enqueue of QueueItem list
    | GoLive of itemId: string * verseIndex: int
    | Next
    | Previous
    | SetHidden of bool
    | ToggleHidden
    | Remove of itemId: string
    | Move of itemId: string * offset: int
    /// Remove everything except the item currently on screen
    | ClearQueue

module RemoteState =
    let empty = { Items = []; Live = None; Hidden = false }

    let maxItems = 100
    let maxVersesPerItem = 200

    let private indexOf itemId state =
        state.Items |> List.tryFindIndex (fun i -> i.Id = itemId)

    /// The live queue item and the index of the live verse within it
    let liveItem (state: RemoteState) =
        state.Live
        |> Option.bind (fun cursor ->
            state.Items
            |> List.tryFind (fun i -> i.Id = cursor.ItemId)
            |> Option.map (fun item -> item, cursor.VerseIndex))

    let liveVerse (state: RemoteState) =
        liveItem state |> Option.bind (fun (item, index) -> List.tryItem index item.Verses)

    /// What the display should show right now
    let onScreen (state: RemoteState) =
        if state.Hidden then None else liveVerse state

    let private goLive (item: QueueItem) index state =
        { state with Live = Some { ItemId = item.Id; VerseIndex = index }; Hidden = false }

    let private addItems (items: QueueItem list) state insertAt =
        if state.Items.Length + items.Length > maxItems then
            Error $"The queue is full (maximum {maxItems} passages). Remove some first."
        else
            Ok { state with Items = List.insertManyAt insertAt items state.Items }

    let apply (command: Command) (state: RemoteState) : Result<RemoteState, string> =
        match command with
        | Show []
        | Enqueue [] -> Ok state

        | Show items ->
            let insertAt =
                liveItem state
                |> Option.bind (fun (item, _) -> indexOf item.Id state)
                |> Option.map ((+) 1)
                |> Option.defaultValue state.Items.Length
            addItems items state insertAt |> Result.map (goLive items.Head 0)

        | Enqueue items -> addItems items state state.Items.Length

        | GoLive(itemId, verseIndex) ->
            match state.Items |> List.tryFind (fun i -> i.Id = itemId) with
            | Some item when verseIndex >= 0 && verseIndex < item.Verses.Length -> Ok(goLive item verseIndex state)
            | _ -> Ok state

        | Next ->
            match liveItem state with
            | None ->
                match state.Items with
                | first :: _ -> Ok(goLive first 0 state)
                | [] -> Ok state
            | Some(item, index) when index + 1 < item.Verses.Length -> Ok(goLive item (index + 1) state)
            | Some(item, _) ->
                match indexOf item.Id state |> Option.bind (fun i -> List.tryItem (i + 1) state.Items) with
                | Some nextItem -> Ok(goLive nextItem 0 state)
                | None -> Ok { state with Hidden = false }

        | Previous ->
            match liveItem state with
            | None -> Ok state
            | Some(item, index) when index > 0 -> Ok(goLive item (index - 1) state)
            | Some(item, _) ->
                match indexOf item.Id state |> Option.bind (fun i -> List.tryItem (i - 1) state.Items) with
                | Some previous -> Ok(goLive previous (previous.Verses.Length - 1) state)
                | None -> Ok { state with Hidden = false }

        | SetHidden hidden -> Ok { state with Hidden = hidden }

        | ToggleHidden -> Ok { state with Hidden = not state.Hidden }

        | Remove itemId ->
            let live =
                match state.Live with
                | Some cursor when cursor.ItemId = itemId -> None
                | live -> live
            Ok { state with Items = state.Items |> List.filter (fun i -> i.Id <> itemId); Live = live }

        | Move(itemId, offset) ->
            match indexOf itemId state with
            | Some index ->
                let target = Math.Clamp(index + offset, 0, state.Items.Length - 1)
                let item = state.Items.[index]
                let items = state.Items |> List.removeAt index |> List.insertAt target item
                Ok { state with Items = items }
            | None -> Ok state

        | ClearQueue ->
            let keep =
                match liveItem state with
                | Some(item, _) -> [ item ]
                | None -> []
            Ok { state with Items = keep; Live = (if keep.IsEmpty then None else state.Live) }

// ─── Tokens and pairing codes ──────────────────────────────────────────────

module Tokens =
    /// No 0/O, 1/I/L so codes can be read aloud and typed on a phone
    let pairCodeAlphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789"
    let pairCodeLength = 6

    /// Unguessable URL-safe token
    let newToken () = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes 18)

    let newItemId () = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes 6)

    let newPairCode () =
        String(Array.init pairCodeLength (fun _ -> pairCodeAlphabet.[RandomNumberGenerator.GetInt32 pairCodeAlphabet.Length]))

    /// Accepts "abc-def", "ABC DEF" etc.
    let normalizePairCode (input: string) =
        if isNull input then ""
        else input.ToUpperInvariant() |> Seq.filter Char.IsLetterOrDigit |> Seq.toArray |> String

    /// "ABCDEF" -> "ABC-DEF"
    let formatPairCode (code: string) =
        if code.Length = pairCodeLength then $"{code.[..2]}-{code.[3..]}" else code

// ─── Persistence ───────────────────────────────────────────────────────────

type RemoteSession = {
    Id: int64
    HostToken: string
    DisplayToken: string
    ControlToken: string
    PairCode: string
    Display: DisplayOptions
    State: RemoteState
    LastUsedAt: DateTimeOffset
}

type TokenKind =
    | HostToken
    | DisplayToken
    | ControlToken
    | PairCode

/// Persisted JSON shape. Property names match what System.Text.Json's reflection serializer wrote before,
/// so sessions saved by earlier releases still load.
module Dto =
    let writeDisplay (o: DisplayOptions) =
        Json.write (fun w ->
            w.WriteStartObject()
            w.WriteString("Position", o.Position)
            w.WriteString("Size", o.Size)
            w.WriteString("Theme", o.Theme)
            w.WriteString("Align", o.Align)
            w.WriteBoolean("ShowReference", o.ShowReference)
            w.WriteString("BgColor", o.BgColor)
            w.WriteNumber("BgAlpha", o.BgAlpha)
            w.WriteEndObject())

    /// Missing or invalid values fall back to the defaults, and allowed values are re-validated
    /// in case they change between releases
    let readDisplay (json: string) : DisplayOptions =
        match Json.tryParse json with
        | None -> DisplayOptions.defaults
        | Some e ->
            let get key = Json.tryString key e |> Option.defaultValue ""
            DisplayOptions.create
                (get "Position")
                (get "Size")
                (get "Theme")
                (get "Align")
                (Json.tryBool "ShowReference" e |> Option.defaultValue DisplayOptions.defaults.ShowReference)
            |> DisplayOptions.withBackground
                (get "BgColor")
                (Json.tryInt "BgAlpha" e |> Option.defaultValue DisplayOptions.defaults.BgAlpha)

    let writeState (s: RemoteState) =
        Json.write (fun w ->
            w.WriteStartObject()
            w.WriteStartArray("Items")
            for item in s.Items do
                w.WriteStartObject()
                w.WriteString("Id", item.Id)
                w.WriteString("Reference", item.Reference)
                w.WriteStartArray("Verses")
                for v in item.Verses do
                    w.WriteStartObject()
                    w.WriteString("Book", v.Book)
                    w.WriteNumber("Chapter", v.Chapter)
                    w.WriteNumber("Verse", v.Verse)
                    w.WriteString("Text", v.Text)
                    w.WriteEndObject()
                w.WriteEndArray()
                w.WriteEndObject()
            w.WriteEndArray()
            match s.Live with
            | Some live ->
                w.WriteString("LiveItemId", live.ItemId)
                w.WriteNumber("LiveVerse", live.VerseIndex)
            | None ->
                w.WriteNull("LiveItemId")
                w.WriteNumber("LiveVerse", 0)
            // Stored under its old name so existing and rolled-back data stay compatible
            w.WriteBoolean("Blank", s.Hidden)
            w.WriteEndObject())

    let readState (json: string) : RemoteState =
        match Json.tryParse json with
        | None -> RemoteState.empty
        | Some e ->
            let text key el = Json.tryString key el |> Option.defaultValue ""
            let number key el = Json.tryInt key el |> Option.defaultValue 0
            {
                Items = [
                    for item in Json.array "Items" e ->
                        { Id = text "Id" item
                          Reference = text "Reference" item
                          Verses = [
                              for v in Json.array "Verses" item ->
                                  let book = text "Book" v
                                  { Book = book
                                    BookName = bookName book
                                    Chapter = number "Chapter" v
                                    Verse = number "Verse" v
                                    Text = text "Text" v } ] } ]
                Live =
                    Json.tryString "LiveItemId" e
                    |> Option.map (fun id -> { ItemId = id; VerseIndex = number "LiveVerse" e })
                Hidden = Json.tryBool "Blank" e |> Option.defaultValue false
            }

type RemoteStore(connectionString: string) =
    let openConnection () =
        let conn = new SqliteConnection(connectionString)
        conn.Open()
        conn

    let tokenColumn =
        function
        | HostToken -> "host_token"
        | DisplayToken -> "display_token"
        | ControlToken -> "control_token"
        | PairCode -> "pair_code"

    let readSession (reader: SqliteDataReader) =
        {
            Id = reader.GetInt64 0
            HostToken = reader.GetString 1
            DisplayToken = reader.GetString 2
            ControlToken = reader.GetString 3
            PairCode = reader.GetString 4
            Display = Dto.readDisplay (reader.GetString 5)
            State = Dto.readState (reader.GetString 6)
            LastUsedAt = DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64 7)
        }

    let selectColumns =
        "id, host_token, display_token, control_token, pair_code, display_json, state_json, last_used_at"

    let isUniqueViolation (ex: SqliteException) = ex.SqliteErrorCode = 19 // SQLITE_CONSTRAINT

    member _.Initialize() =
        let dataSource = SqliteConnectionStringBuilder(connectionString).DataSource
        let directory = IO.Path.GetDirectoryName(IO.Path.GetFullPath dataSource)
        if not (String.IsNullOrEmpty directory) then
            IO.Directory.CreateDirectory directory |> ignore
        use conn = openConnection ()
        use cmd = conn.CreateCommand()
        cmd.CommandText <- """
PRAGMA journal_mode=WAL;

CREATE TABLE IF NOT EXISTS remote_sessions (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    host_token TEXT NOT NULL UNIQUE,
    display_token TEXT NOT NULL UNIQUE,
    control_token TEXT NOT NULL UNIQUE,
    pair_code TEXT NOT NULL UNIQUE,
    display_json TEXT NOT NULL,
    state_json TEXT NOT NULL,
    created_at INTEGER NOT NULL,
    last_used_at INTEGER NOT NULL
);
"""
        cmd.ExecuteNonQuery() |> ignore

    member this.Create(display: DisplayOptions, now: DateTimeOffset) : RemoteSession =
        let session = {
            Id = 0L
            HostToken = Tokens.newToken ()
            DisplayToken = Tokens.newToken ()
            ControlToken = Tokens.newToken ()
            PairCode = Tokens.newPairCode ()
            Display = display
            State = RemoteState.empty
            LastUsedAt = now
        }
        use conn = openConnection ()
        let rec insert (session: RemoteSession) attempts =
            use cmd = conn.CreateCommand()
            cmd.CommandText <- """
INSERT INTO remote_sessions(host_token, display_token, control_token, pair_code, display_json, state_json, created_at, last_used_at)
VALUES(@host, @display, @control, @code, @displayJson, @stateJson, @now, @now)
RETURNING id"""
            cmd.Parameters.AddWithValue("@host", session.HostToken) |> ignore
            cmd.Parameters.AddWithValue("@display", session.DisplayToken) |> ignore
            cmd.Parameters.AddWithValue("@control", session.ControlToken) |> ignore
            cmd.Parameters.AddWithValue("@code", session.PairCode) |> ignore
            cmd.Parameters.AddWithValue("@displayJson", Dto.writeDisplay session.Display) |> ignore
            cmd.Parameters.AddWithValue("@stateJson", Dto.writeState session.State) |> ignore
            cmd.Parameters.AddWithValue("@now", now.ToUnixTimeSeconds()) |> ignore
            try
                { session with Id = cmd.ExecuteScalar() :?> int64 }
            with :? SqliteException as ex when isUniqueViolation ex && attempts < 5 ->
                // Pairing codes are short, so a collision is possible; tokens are not
                insert { session with PairCode = Tokens.newPairCode () } (attempts + 1)
        insert session 0

    member _.TryFind(kind: TokenKind, token: string) : RemoteSession option =
        if String.IsNullOrEmpty token then None
        else
            use conn = openConnection ()
            use cmd = conn.CreateCommand()
            cmd.CommandText <- $"SELECT {selectColumns} FROM remote_sessions WHERE {tokenColumn kind} = @token"
            cmd.Parameters.AddWithValue("@token", token) |> ignore
            use reader = cmd.ExecuteReader()
            if reader.Read() then Some(readSession reader) else None

    member _.TryFindById(id: int64) : RemoteSession option =
        use conn = openConnection ()
        use cmd = conn.CreateCommand()
        cmd.CommandText <- $"SELECT {selectColumns} FROM remote_sessions WHERE id = @id"
        cmd.Parameters.AddWithValue("@id", id) |> ignore
        use reader = cmd.ExecuteReader()
        if reader.Read() then Some(readSession reader) else None

    /// Save everything except the host and display tokens, which never change
    member _.Save(session: RemoteSession) =
        use conn = openConnection ()
        use cmd = conn.CreateCommand()
        cmd.CommandText <- """
UPDATE remote_sessions
SET control_token = @control, pair_code = @code, display_json = @displayJson, state_json = @stateJson, last_used_at = @lastUsed
WHERE id = @id"""
        cmd.Parameters.AddWithValue("@id", session.Id) |> ignore
        cmd.Parameters.AddWithValue("@control", session.ControlToken) |> ignore
        cmd.Parameters.AddWithValue("@code", session.PairCode) |> ignore
        cmd.Parameters.AddWithValue("@displayJson", Dto.writeDisplay session.Display) |> ignore
        cmd.Parameters.AddWithValue("@stateJson", Dto.writeState session.State) |> ignore
        cmd.Parameters.AddWithValue("@lastUsed", session.LastUsedAt.ToUnixTimeSeconds()) |> ignore
        cmd.ExecuteNonQuery() |> ignore

    member _.Touch(id: int64, now: DateTimeOffset) =
        use conn = openConnection ()
        use cmd = conn.CreateCommand()
        cmd.CommandText <- "UPDATE remote_sessions SET last_used_at = @now WHERE id = @id"
        cmd.Parameters.AddWithValue("@id", id) |> ignore
        cmd.Parameters.AddWithValue("@now", now.ToUnixTimeSeconds()) |> ignore
        cmd.ExecuteNonQuery() |> ignore

    member _.Delete(id: int64) =
        use conn = openConnection ()
        use cmd = conn.CreateCommand()
        cmd.CommandText <- "DELETE FROM remote_sessions WHERE id = @id"
        cmd.Parameters.AddWithValue("@id", id) |> ignore
        cmd.ExecuteNonQuery() |> ignore

    /// Delete sessions not used since the cutoff; returns how many were removed
    member _.DeleteIdleSince(cutoff: DateTimeOffset) =
        use conn = openConnection ()
        use cmd = conn.CreateCommand()
        cmd.CommandText <- "DELETE FROM remote_sessions WHERE last_used_at < @cutoff"
        cmd.Parameters.AddWithValue("@cutoff", cutoff.ToUnixTimeSeconds()) |> ignore
        cmd.ExecuteNonQuery()

    /// Issue a new controller link and pairing code, retrying if the short code collides
    member this.RotateAccess(session: RemoteSession) =
        let rec attempt n =
            let rotated = { session with ControlToken = Tokens.newToken (); PairCode = Tokens.newPairCode () }
            try
                this.Save rotated
                rotated
            with :? SqliteException as ex when isUniqueViolation ex && n < 5 ->
                attempt (n + 1)
        attempt 0

// ─── Hub: an agent that owns every write and notifies live SSE streams ─────

/// A live stream's subscription. Its channel is the stream's one-slot inbox: notifications coalesce,
/// so a slow stream only ever re-renders the latest state.
type Subscription(reader: ChannelReader<unit>, unsubscribe: unit -> unit) =
    member _.Reader = reader
    interface IDisposable with
        member _.Dispose() = unsubscribe ()

type private HubMessage =
    | Update of sessionId: int64 * change: (RemoteSession -> Result<RemoteSession, string>) * reply: TaskCompletionSource<Result<RemoteSession, string>>
    | RotateAccess of sessionId: int64 * reply: TaskCompletionSource<RemoteSession option>
    | Delete of sessionId: int64 * reply: TaskCompletionSource<unit>
    | Subscribe of sessionId: int64 * reply: TaskCompletionSource<Subscription>
    | Unsubscribe of sessionId: int64 * key: Guid
    | SubscriberCount of sessionId: int64 * reply: TaskCompletionSource<int>

/// Reads go straight to the store (SQLite allows concurrent readers); every read-modify-write goes through
/// one MailboxProcessor, so writes are serialised without locks and the subscriber registry is plain immutable state.
type RemoteHub(store: RemoteStore, timeProvider: TimeProvider) =
    let now () = timeProvider.GetUtcNow()

    let notify sessionId (subscribers: Map<int64, Map<Guid, Channel<unit>>>) =
        match subscribers.TryFind sessionId with
        | Some channels ->
            for channel in channels.Values do
                channel.Writer.TryWrite(()) |> ignore
        | None -> ()

    /// Run a write, notify streams if it succeeded, then reply. Failures go back to the caller,
    /// never up through the agent loop, so one bad write can't stop the agent.
    let run (reply: TaskCompletionSource<'T>) (work: unit -> 'T) (onSuccess: 'T -> unit) =
        match (try Ok(work ()) with ex -> Error ex) with
        | Ok result ->
            onSuccess result
            reply.SetResult result
        | Error ex -> reply.SetException ex

    let applyChange sessionId change =
        match store.TryFindById sessionId with
        | None -> Error "This remote display no longer exists."
        | Some session ->
            change session
            |> Result.map (fun updated ->
                let updated = { updated with LastUsedAt = now () }
                store.Save updated
                updated)

    let agent =
        MailboxProcessor<HubMessage>.Start(fun inbox ->
            let unsubscribe sessionId key () =
                // The agent may already be disposed if a stream outlives shutdown
                try inbox.Post(Unsubscribe(sessionId, key)) with :? ObjectDisposedException -> ()

            let rec loop (subscribers: Map<int64, Map<Guid, Channel<unit>>>) =
                async {
                    match! inbox.Receive() with
                    | Update(sessionId, change, reply) ->
                        run reply (fun () -> applyChange sessionId change) (fun result ->
                            if Result.isOk result then notify sessionId subscribers)
                        return! loop subscribers

                    | RotateAccess(sessionId, reply) ->
                        run reply
                            (fun () -> store.TryFindById sessionId |> Option.map (fun s -> store.RotateAccess { s with LastUsedAt = now () }))
                            (fun _ -> notify sessionId subscribers)
                        return! loop subscribers

                    | Delete(sessionId, reply) ->
                        run reply (fun () -> store.Delete sessionId) (fun () -> notify sessionId subscribers)
                        return! loop subscribers

                    | Subscribe(sessionId, reply) ->
                        let key = Guid.NewGuid()
                        let channel = Channel.CreateBounded<unit>(BoundedChannelOptions(1, FullMode = BoundedChannelFullMode.DropWrite))
                        let channels = subscribers.TryFind sessionId |> Option.defaultValue Map.empty |> Map.add key channel
                        reply.SetResult(new Subscription(channel.Reader, unsubscribe sessionId key))
                        return! loop (subscribers |> Map.add sessionId channels)

                    | Unsubscribe(sessionId, key) ->
                        let remaining = subscribers.TryFind sessionId |> Option.defaultValue Map.empty |> Map.remove key
                        let subscribers =
                            if remaining.IsEmpty then subscribers |> Map.remove sessionId
                            else subscribers |> Map.add sessionId remaining
                        return! loop subscribers

                    | SubscriberCount(sessionId, reply) ->
                        reply.SetResult(subscribers.TryFind sessionId |> Option.map _.Count |> Option.defaultValue 0)
                        return! loop subscribers
                }

            loop Map.empty)

    /// Post a message and await its reply; continuations run off the agent's thread
    let ask (message: TaskCompletionSource<'T> -> HubMessage) =
        let reply = TaskCompletionSource<'T>(TaskCreationOptions.RunContinuationsAsynchronously)
        agent.Post(message reply)
        reply.Task

    member _.Store = store

    member _.Now = now ()

    /// Completes once the agent has registered the subscription, so a read made afterwards can't miss a change
    member _.Subscribe(sessionId: int64) = ask (fun reply -> Subscribe(sessionId, reply))

    member _.SubscriberCount(sessionId: int64) = ask (fun reply -> SubscriberCount(sessionId, reply))

    /// Read-modify-write a session, then notify its streams
    member _.Update(sessionId: int64, change: RemoteSession -> Result<RemoteSession, string>) =
        ask (fun reply -> Update(sessionId, change, reply))

    member this.Apply(sessionId: int64, command: Command) =
        this.Update(sessionId, fun session ->
            RemoteState.apply command session.State |> Result.map (fun state -> { session with State = state }))

    member _.RotateAccess(sessionId: int64) = ask (fun reply -> RotateAccess(sessionId, reply))

    member _.Delete(sessionId: int64) : Task = ask (fun reply -> Delete(sessionId, reply))

    interface IDisposable with
        member _.Dispose() = (agent :> IDisposable).Dispose()

/// Periodically removes sessions that have not been used for Remote:IdleDays
type RemoteCleanupService(store: RemoteStore, config: IOptions<RemoteConfig>, timeProvider: TimeProvider, logger: ILogger<RemoteCleanupService>) =
    inherit BackgroundService()

    override _.ExecuteAsync(ct: CancellationToken) =
        task {
            use timer = new PeriodicTimer(TimeSpan.FromHours 6.0, timeProvider)
            let mutable keepRunning = true
            while keepRunning do
                try
                    let cutoff = timeProvider.GetUtcNow().AddDays(-(float config.Value.IdleDays))
                    let removed = store.DeleteIdleSince cutoff
                    if removed > 0 then
                        logger.LogInformation("Removed {Count} idle remote display sessions.", removed)
                with ex ->
                    logger.LogWarning(ex, "Remote session cleanup failed.")
                try
                    let! ticked = timer.WaitForNextTickAsync(ct)
                    keepRunning <- ticked
                with :? OperationCanceledException ->
                    keepRunning <- false
        }
