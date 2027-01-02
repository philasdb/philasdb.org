/// One RTMP connection: handshake, then connect -> createStream -> publish, then media into HLS.
/// Only publishing is supported (viewers watch over HLS), and the publish must carry the configured password
/// before any media is accepted.
module PSDB.LiveStream.Rtmp.Session

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Net.Sockets
open System.Security.Cryptography
open System.Text
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.Logging
open PSDB.LiveStream.Amf0
open PSDB.LiveStream.Bytes
open PSDB.LiveStream.Hls.Segmenter
open PSDB.LiveStream.Media
open PSDB.LiveStream.Rtmp.Chunks
open PSDB.LiveStream.Streams

type SessionOptions =
    { Password: string
      /// Time allowed for the handshake.
      HandshakeTimeout: TimeSpan
      /// Time allowed from connecting until publishing starts (and after publishing stops).
      PublishTimeout: TimeSpan
      /// Longest gap between messages while publishing.
      IdleTimeout: TimeSpan
      MaxMessageSize: int
      MaxChunkStreams: int
      MaxStreamsPerConnection: int
      OutChunkSize: int
      WindowAcknowledgementSize: int
      Hls: HlsOptions }

let defaultSessionOptions password =
    { Password = password
      HandshakeTimeout = TimeSpan.FromSeconds 10.0
      PublishTimeout = TimeSpan.FromSeconds 15.0
      IdleTimeout = TimeSpan.FromSeconds 30.0
      MaxMessageSize = 8 * 1024 * 1024
      MaxChunkStreams = 32
      MaxStreamsPerConnection = 4
      OutChunkSize = 4096
      WindowAcknowledgementSize = 2_500_000
      Hls = defaultOptions }

type private Publication =
    { App: string
      Stream: string
      StreamId: int
      Output: PreparedOutput
      Hls: HlsWriter }

    member p.Path = $"/{p.App}/{p.Stream}"

type private State =
    | AwaitingConnect
    | Connected of app: string
    | Publishing of Publication

    // Explicit, because a union's generated ToString uses reflection-based formatting (not NativeAOT friendly).
    member s.Describe() =
        match s with
        | AwaitingConnect -> "awaiting connect"
        | Connected _ -> "connected"
        | Publishing p -> $"publishing {p.Path}"

/// Compares secrets in constant time, without leaking their lengths.
let passwordMatches (expected: string) (provided: string) =
    let hash (s: string) = SHA256.HashData(Encoding.UTF8.GetBytes s)
    CryptographicOperations.FixedTimeEquals(ReadOnlySpan(hash expected), ReadOnlySpan(hash provided))

/// AMF3 command/data messages start with a format byte, then carry AMF0 values.
let private decodeAmf (message: Message) =
    let skip = if message.TypeId = MessageType.CommandAmf3 || message.TypeId = MessageType.DataAmf3 then 1 else 0

    if message.Payload.Length < skip then
        protocolError "Empty AMF message"

    decode message.Payload skip (message.Payload.Length - skip)

type RtmpSession
    (id: int64, socket: Socket, options: SessionOptions, registry: StreamRegistry, outputs: HlsOutputs, logger: ILogger) =
    let remote = string socket.RemoteEndPoint
    let network = new NetworkStream(socket, true)
    // Reads go through a buffer (chunk headers are tiny); writes go straight to the socket.
    let input = new BufferedStream(network, 64 * 1024)

    let reader =
        ChunkReader(
            input,
            { MaxMessageSize = options.MaxMessageSize
              MaxChunkStreams = options.MaxChunkStreams }
        )

    let writer = ChunkWriter(network)
    let createdStreams = HashSet<int>()
    // Things logged once per connection (unsupported media types, stream metadata).
    let warnedAbout = HashSet<string>()
    let mutable state = AwaitingConnect
    let mutable phaseStarted = Stopwatch.GetTimestamp()
    let mutable clientWindow = 0L
    let mutable lastAcknowledged = 0L
    let mutable closeRequested = false
    // Set when a newer connection takes over this session's stream (see StreamRegistry.Claim).
    let abort = new CancellationTokenSource()
    let outputGate = obj ()
    let mutable evicted = false
    let mutable abortDisposed = false
    let mutable output: HlsWriter option = None

    /// Called from the session taking over. After it returns, this session never touches the stream output.
    let evict () =
        lock outputGate (fun () ->
            evicted <- true
            output |> Option.iter _.Abandon()

            if not abortDisposed then
                abort.Cancel())

    let send chunkStreamId message = writer.Write(chunkStreamId, message)

    let warnOnce (reason: string) =
        if warnedAbout.Add reason then
            logger.LogWarning("Session {Session}: ignoring unsupported media: {Reason}", id, reason)

    let stopPublishing (reason: string) =
        match state with
        | Publishing publication ->
            state <- Connected publication.App
            phaseStarted <- Stopwatch.GetTimestamp()

            // An evicted session's output now belongs to its successor: leave it alone.
            let wasEvicted = lock outputGate (fun () -> evicted)

            if not wasEvicted then
                try
                    publication.Hls.Finish()
                with ex ->
                    logger.LogError(ex, "Session {Session}: failed to finish HLS output", id)

                registry.Release id
                outputs.ScheduleCleanup publication.Output
                logger.LogInformation("Session {Session}: stopped publishing {Path} ({Reason})", id, publication.Path, reason)
        | _ -> ()

    /// Tells the client why its publish failed, then closes once that has been sent.
    let rejectPublish streamId (code: string) (description: string) =
        send Messages.ChunkStreamId.StreamStatus (Messages.onStatus streamId "error" code description)
        closeRequested <- true

    let handleConnect (transactionId: float) (commandObject: AmfValue) =
        match state with
        | AwaitingConnect ->
            let app = tryString "app" commandObject |> Option.map (fun a -> a.Trim '/')

            match app with
            | Some app when isValidName app ->
                state <- Connected app
                send Messages.ChunkStreamId.ProtocolControl (Messages.windowAcknowledgementSize options.WindowAcknowledgementSize)
                send Messages.ChunkStreamId.ProtocolControl (Messages.setPeerBandwidth options.WindowAcknowledgementSize)
                send Messages.ChunkStreamId.ProtocolControl (Messages.setChunkSize options.OutChunkSize)
                writer.ChunkSize <- options.OutChunkSize
                send Messages.ChunkStreamId.Command (Messages.connectSuccess transactionId)
                logger.LogInformation("Session {Session}: connected to app {App}", id, app)
            | _ -> protocolError "connect without a valid application name"
        | _ -> protocolError "connect sent twice"

    let handleCreateStream (transactionId: float) =
        match state with
        | AwaitingConnect -> protocolError "createStream before connect"
        | _ when createdStreams.Count >= options.MaxStreamsPerConnection -> protocolError "Too many streams"
        | _ ->
            let streamId = createdStreams.Count + 1
            createdStreams.Add streamId |> ignore
            send Messages.ChunkStreamId.Command (Messages.createStreamResult transactionId streamId)

    /// Prepares the stream output and tells the client publishing has started.
    let startPublishing (app: string) (stream: string) (streamId: int) =
        let path = $"/{app}/{stream}"
        let mutable preparedOpt: PreparedOutput option = None

        let created =
            try
                lock outputGate (fun () ->
                    // A newer connection may already have taken the stream over.
                    if evicted then
                        None
                    else
                        let prepared = outputs.Prepare(app, stream)
                        preparedOpt <- Some prepared

                        let hls =
                            HlsWriter(
                                prepared.Directory,
                                options.Hls,
                                fun () ->
                                    registry.MarkLive id
                                    logger.LogInformation("Session {Session}: {Path} is live", id, path)
                            )

                        output <- Some hls
                        Some(prepared, hls))
            with _ ->
                registry.Release id
                preparedOpt |> Option.iter outputs.ScheduleCleanup
                reraise ()

        match created with
        | None ->
            registry.Release id
            closeRequested <- true
        | Some(prepared, hls) ->
            state <-
                Publishing
                    { App = app
                      Stream = stream
                      StreamId = streamId
                      Output = prepared
                      Hls = hls }

            send Messages.ChunkStreamId.ProtocolControl (Messages.streamBegin streamId)

            send
                Messages.ChunkStreamId.StreamStatus
                (Messages.onStatus streamId "status" "NetStream.Publish.Start" $"{path} is now published.")

            logger.LogInformation("Session {Session}: publishing {Path} from {Remote}", id, path, remote)

    let handlePublish (streamId: int) (publishName: string) =
        match state with
        | Connected app when createdStreams.Contains streamId ->
            let stream, arguments = parsePublishName publishName
            let path = $"/{app}/{stream}"
            let password = arguments |> Map.tryFind "password" |> Option.defaultValue ""

            if not (isValidName stream) then
                rejectPublish streamId "NetStream.Publish.BadName" "Invalid stream name."
            elif not (passwordMatches options.Password password) then
                logger.LogWarning("Session {Session}: rejected publish to {Path} from {Remote}: wrong password", id, path, remote)
                rejectPublish streamId "NetStream.Publish.Unauthorized" "Authorization failed."
            else
                let canClaim () =
                    lock outputGate (fun () -> not evicted && not abortDisposed)

                match registry.Claim(id, path, evict, canClaim) with
                | Busy current ->
                    logger.LogWarning("Session {Session}: rejected publish to {Path}: {Current} is live", id, path, current)
                    rejectPublish streamId "NetStream.Publish.BadName" "Another stream is already being published."
                | Cancelled -> closeRequested <- true
                | TookOver ->
                    logger.LogInformation("Session {Session}: took over {Path} from a previous connection", id, path)
                    startPublishing app stream streamId
                | Claimed -> startPublishing app stream streamId
        | Connected _ -> protocolError "publish on a stream that wasn't created"
        | Publishing _ -> protocolError "publish while already publishing"
        | AwaitingConnect -> protocolError "publish before connect"

    let handleCommand (message: Message) =
        match decodeAmf message with
        | String "connect" :: Number transactionId :: commandObject :: _ -> handleConnect transactionId commandObject
        | String "createStream" :: Number transactionId :: _ -> handleCreateStream transactionId
        | String "publish" :: Number _ :: _ :: String publishName :: _ -> handlePublish message.StreamId publishName
        | String("FCUnpublish" | "deleteStream" | "closeStream") :: _ -> stopPublishing "client unpublished"
        | String("play" | "play2") :: _ -> protocolError "Playback over RTMP is not supported"
        // releaseStream, FCPublish, _checkbw, ... need no response for publishing clients.
        | String name :: _ -> logger.LogDebug("Session {Session}: ignoring command {Command}", id, name)
        | _ -> protocolError "Malformed command message"

    let handleData (message: Message) =
        match decodeAmf message with
        | String "@setDataFrame" :: String "onMetaData" :: metadata :: _
        | String "onMetaData" :: metadata :: _ when warnedAbout.Add "metadata" ->
            let describe key =
                match tryProperty key metadata with
                | Some(Number n) -> string n
                | Some(String s) -> s
                | _ -> "?"

            logger.LogInformation(
                "Session {Session}: stream metadata {Width}x{Height} @ {Fps} fps, video codec {VideoCodec}, audio codec {AudioCodec}",
                id,
                describe "width",
                describe "height",
                describe "framerate",
                describe "videocodecid",
                describe "audiocodecid"
            )
        | _ -> ()

    let handleUserControl (message: Message) =
        let r = ByteReader message.Payload

        match r.U16() with
        | 6 -> send Messages.ChunkStreamId.ProtocolControl (Messages.pingResponse (r.U32()))
        | _ -> ()

    let handleMessage (message: Message) =
        match message.TypeId with
        | MessageType.SetChunkSize -> reader.ChunkSize <- int ((ByteReader message.Payload).U32() &&& 0x7FFFFFFFu)
        | MessageType.Abort -> reader.Abort(int ((ByteReader message.Payload).U32()))
        | MessageType.WindowAcknowledgementSize -> clientWindow <- int64 ((ByteReader message.Payload).U32())
        | MessageType.UserControl -> handleUserControl message
        | MessageType.CommandAmf0
        | MessageType.CommandAmf3 -> handleCommand message
        | MessageType.DataAmf0
        | MessageType.DataAmf3 -> handleData message
        | MessageType.Video ->
            match state with
            | Publishing p when message.StreamId = p.StreamId ->
                match Flv.parseVideo message.Payload with
                | Flv.UnsupportedVideo reason -> warnOnce reason
                | packet -> p.Hls.OnVideo(message.Timestamp, packet)
            | _ -> ()
        | MessageType.Audio ->
            match state with
            | Publishing p when message.StreamId = p.StreamId && message.Payload.Length > 0 ->
                match Flv.parseAudio message.Payload with
                | Flv.UnsupportedAudio reason -> warnOnce reason
                | packet -> p.Hls.OnAudio(message.Timestamp, packet)
            | _ -> ()
        | _ -> () // Acknowledgement, SetPeerBandwidth and anything else need no action.

    let acknowledgeIfNeeded () =
        if clientWindow > 0L && reader.BytesRead - lastAcknowledged >= clientWindow then
            lastAcknowledged <- reader.BytesRead
            send Messages.ChunkStreamId.ProtocolControl (Messages.acknowledgement reader.BytesRead)

    let handshake (ct: CancellationToken) =
        task {
            let c0c1 = Array.zeroCreate<byte> (1 + Handshake.PacketSize)
            do! input.ReadExactlyAsync(c0c1.AsMemory(), ct)

            if c0c1[0] <> 3uy then
                protocolError $"Unsupported RTMP version {c0c1[0]}"

            let c1 = c0c1[1..]

            let variant =
                match Handshake.detectComplexLayout c1 with
                | Some Handshake.OffsetAt8 -> "complex (digest offset at 8)"
                | Some Handshake.OffsetAt772 -> "complex (digest offset at 772)"
                | None -> "simple"

            logger.LogDebug("Session {Session}: {Variant} handshake from {Remote}", id, variant, remote)
            let response = Handshake.createResponse c1
            do! network.WriteAsync(response.AsMemory(), ct)
            // C2 echoes S1; nothing in it needs checking for a publishing server.
            do! input.ReadExactlyAsync((Array.zeroCreate<byte> Handshake.PacketSize).AsMemory(), ct)
        }

    let remainingTime () =
        match state with
        | Publishing _ -> options.IdleTimeout
        | _ ->
            let remaining = options.PublishTimeout - Stopwatch.GetElapsedTime phaseStarted
            if remaining > TimeSpan.Zero then remaining else TimeSpan.FromMilliseconds 1.0

    member _.RunAsync(ct: CancellationToken) : Task =
        task {
            use timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, abort.Token)

            try
                try
                    timeout.CancelAfter options.HandshakeTimeout
                    do! handshake timeout.Token
                    phaseStarted <- Stopwatch.GetTimestamp()

                    while not closeRequested do
                        timeout.CancelAfter(remainingTime ())
                        let! message = reader.ReadMessageAsync timeout.Token
                        handleMessage message
                        acknowledgeIfNeeded ()
                        do! writer.FlushAsync ct
                with
                | :? OperationCanceledException when abort.IsCancellationRequested ->
                    logger.LogInformation("Session {Session}: replaced by a newer connection for the same stream", id)
                | :? OperationCanceledException when not ct.IsCancellationRequested ->
                    logger.LogInformation("Session {Session}: closed {Remote} after a timeout ({State})", id, remote, state.Describe())
                | :? OperationCanceledException -> ()
                | ProtocolError reason -> logger.LogWarning("Session {Session}: closing {Remote}: {Reason}", id, remote, reason)
                | :? EndOfStreamException
                | :? IOException -> logger.LogInformation("Session {Session}: {Remote} disconnected", id, remote)
                | ex -> logger.LogError(ex, "Session {Session}: unexpected error", id)
            finally
                stopPublishing "connection closed"
                input.Dispose()
                network.Dispose()

                lock outputGate (fun () ->
                    abortDisposed <- true
                    abort.Dispose())
        }
