module PSDB.LiveStream.Tests.StreamsTests

open System
open System.Collections.Concurrent
open System.IO
open System.Net
open System.Net.Http
open System.Net.Sockets
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Microsoft.Extensions.Logging
open Microsoft.Extensions.Logging.Abstractions
open Xunit
open Config
open PSDB.LiveStream.Amf0
open PSDB.LiveStream.Program
open PSDB.LiveStream.Rtmp
open PSDB.LiveStream.Rtmp.Chunks
open PSDB.LiveStream.Rtmp.Session
open PSDB.LiveStream.Streams

[<Theory>]
[<InlineData("stream", true)>]
[<InlineData("Main_Service-2", true)>]
[<InlineData("", false)>]
[<InlineData("..", false)>]
[<InlineData("../etc", false)>]
[<InlineData("a/b", false)>]
[<InlineData("a\\b", false)>]
[<InlineData("strëam", false)>]
[<InlineData("with space", false)>]
let ``only safe stream names are accepted`` (name: string, valid: bool) = Assert.Equal(valid, isValidName name)

[<Fact>]
let ``rejects overly long names`` () =
    Assert.True(isValidName (System.String('a', 64)))
    Assert.False(isValidName (System.String('a', 65)))

[<Fact>]
let ``parses the stream key and its arguments`` () =
    let name, args = parsePublishName "stream?password=p%40ss%20word&empty=&flag&x=1"
    Assert.Equal("stream", name)
    Assert.Equal(Some "p@ss word", Map.tryFind "password" args)
    Assert.Equal(Some "1", Map.tryFind "x" args)
    Assert.False(args.ContainsKey "empty")
    Assert.False(args.ContainsKey "flag")

    let bare, none = parsePublishName "stream"
    Assert.Equal("stream", bare)
    Assert.True none.IsEmpty

[<Fact>]
let ``allows a single publisher and tracks live state`` () =
    let registry = StreamRegistry()
    Assert.Equal(Claimed, registry.Claim(1L, "/live/a", ignore))
    Assert.Equal(Busy "/live/a", registry.Claim(2L, "/live/b", ignore))
    Assert.False registry.IsLive

    registry.MarkLive 2L // not the publisher
    Assert.False registry.IsLive
    registry.MarkLive 1L
    Assert.True registry.IsLive

    registry.Release 2L // not the publisher
    Assert.True registry.IsLive
    registry.Release 1L
    Assert.False registry.IsLive
    Assert.Equal(Claimed, registry.Claim(2L, "/live/b", ignore))

[<Fact>]
let ``republishing the same stream takes over from the previous session`` () =
    let registry = StreamRegistry()
    let mutable evicted = []
    Assert.Equal(Claimed, registry.Claim(1L, "/live/a", fun () -> evicted <- 1L :: evicted))
    registry.MarkLive 1L

    Assert.Equal(TookOver, registry.Claim(2L, "/live/a", fun () -> evicted <- 2L :: evicted))
    Assert.Equal<int64 list>([ 1L ], evicted) // the old session was evicted, the new one wasn't
    Assert.Equal(Some "/live/a", registry.CurrentPath)
    Assert.True registry.IsLive // viewers stay on the stream during a reconnect

    // The evicted session finishing up doesn't release the new session's claim.
    registry.Release 1L
    Assert.Equal(Some "/live/a", registry.CurrentPath)
    registry.Release 2L
    Assert.Equal(None, registry.CurrentPath)

[<Fact>]
let ``password comparison`` () =
    Assert.True(passwordMatches "secret" "secret")
    Assert.False(passwordMatches "secret" "Secret")
    Assert.False(passwordMatches "secret" "")
    Assert.False(passwordMatches "secret" "secret ")

[<Fact>]
let ``notifies only on live state transitions with atomic monotonic sequence`` () =
    let mutable events: StreamSnapshot list = []
    let registry = StreamRegistry(fun snap -> events <- events @ [ snap ])

    let initial = registry.GetSnapshot()
    Assert.False initial.IsLive
    Assert.Equal(None, initial.StreamPath)
    Assert.Equal(0L, initial.Sequence)

    Assert.Equal(Claimed, registry.Claim(1L, "/live/demo", ignore))
    // Releasing before ever going live should not emit a stop event.
    registry.Release 1L
    Assert.Empty events
    Assert.Equal(0L, registry.GetSnapshot().Sequence)

    Assert.Equal(Claimed, registry.Claim(2L, "/live/demo", ignore))
    registry.MarkLive 2L
    registry.MarkLive 2L // duplicate MarkLive should not re-notify

    let liveSnap = registry.GetSnapshot()
    Assert.True liveSnap.IsLive
    Assert.Equal(Some "/live/demo", liveSnap.StreamPath)
    Assert.Equal(1L, liveSnap.Sequence)
    Assert.Equal(initial.InstanceId, liveSnap.InstanceId)

    registry.Release 99L // non-publisher release should not notify
    registry.Release 2L

    let offSnap = registry.GetSnapshot()
    Assert.False offSnap.IsLive
    Assert.Equal(None, offSnap.StreamPath)
    Assert.Equal(2L, offSnap.Sequence)

    Assert.Equal(2, events.Length)
    Assert.Equal((true, Some "/live/demo", 1L), (events[0].IsLive, events[0].StreamPath, events[0].Sequence))
    Assert.Equal((false, None, 2L), (events[1].IsLive, events[1].StreamPath, events[1].Sequence))

type private RecordingHandler(onSend: HttpRequestMessage -> string -> Task<HttpResponseMessage>) =
    inherit HttpMessageHandler()

    override _.SendAsync(request: HttpRequestMessage, ct: CancellationToken) =
        task {
            let! body =
                match request.Content with
                | null -> Task.FromResult ""
                | content -> content.ReadAsStringAsync(ct)

            return! onSend request body
        }

type private SingleClientFactory(client: HttpClient) =
    interface IHttpClientFactory with
        member _.CreateClient(_name: string) = client

[<Fact>]
let ``webhook dispatcher delivers single and coalesced queued events without throwing`` () =
    task {
        let received = ConcurrentQueue<string * string>()
        let firstDelivered = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let secondDelivered = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let mutable count = 0

        use handler =
            new RecordingHandler(fun req body ->
                task {
                    let secret =
                        if req.Headers.Contains("X-Internal-Secret") then
                            req.Headers.GetValues("X-Internal-Secret") |> String.concat ","
                        else
                            ""

                    received.Enqueue(secret, body)
                    let n = Interlocked.Increment(&count)
                    if n = 1 then firstDelivered.TrySetResult() |> ignore
                    if n = 2 then secondDelivered.TrySetResult() |> ignore
                    return new HttpResponseMessage(HttpStatusCode.OK)
                })

        use client = new HttpClient(handler)
        let factory = SingleClientFactory(client) :> IHttpClientFactory

        let cfg =
            { HttpPort = 10000
              RtmpPort = 1935
              Password = "pw"
              AllowedOrigins = []
              WebsiteInternalUrl = "https://philasdb-org.fly.dev/internal/livestream"
              InternalWebhookSecret = "top-secret"
              PublicBaseUrl = "https://psdb-livestream.fly.dev"
              PublicHlsUrl = "" }

        let channel = Channel.CreateUnbounded<StreamSnapshot>(UnboundedChannelOptions(SingleReader = true))
        use dispatcher = new WebhookDispatcherService(cfg, channel.Reader, factory, NullLogger.Instance)

        // Pre-queue rapid transitions before starting so the drain loop coalesces them to sequence 2.
        channel.Writer.TryWrite(
            { IsLive = true
              StreamPath = Some "/live/stream"
              InstanceId = "inst-abc"
              Sequence = 1L }
        )
        |> ignore

        channel.Writer.TryWrite(
            { IsLive = false
              StreamPath = None
              InstanceId = "inst-abc"
              Sequence = 2L }
        )
        |> ignore

        use cts = new CancellationTokenSource(TimeSpan.FromSeconds 5.0)
        do! dispatcher.StartAsync(cts.Token)
        do! firstDelivered.Task.WaitAsync(cts.Token)

        // Enqueue one more single event while running to exercise single-item delivery too.
        channel.Writer.TryWrite(
            { IsLive = true
              StreamPath = Some "/live/sunday"
              InstanceId = "inst-abc"
              Sequence = 3L }
        )
        |> ignore

        do! secondDelivered.Task.WaitAsync(cts.Token)
        do! dispatcher.StopAsync(cts.Token)

        let items = received.ToArray()
        Assert.Equal(2, items.Length)
        Assert.Equal("top-secret", fst items[0])
        Assert.Contains("\"isLive\":false", snd items[0])
        Assert.Contains("\"sequence\":2", snd items[0])
        Assert.Equal("top-secret", fst items[1])
        Assert.Contains("\"isLive\":true", snd items[1])
        Assert.Contains("\"hlsUrl\":\"https://psdb-livestream.fly.dev/hls/live/sunday/output.m3u8\"", snd items[1])
        Assert.Contains("\"sequence\":3", snd items[1])
    }

[<Fact>]
let ``delayed HLS cleanup ignores stale generation after successor prepares output`` () =
    task {
        let root = Path.Combine(Path.GetTempPath(), $"psdb-hls-test-{Guid.NewGuid():N}")

        try
            let outputs = HlsOutputs(root, TimeSpan.FromMilliseconds 40.0, NullLogger.Instance)

            let first = outputs.Prepare("live", "demo")
            File.WriteAllText(Path.Combine(first.Directory, "old.ts"), "old")

            // Successor prepares the same stream before the departing publisher schedules cleanup.
            let second = outputs.Prepare("live", "demo")
            Assert.NotEqual(first.Generation, second.Generation)
            let activeFile = Path.Combine(second.Directory, "active.ts")
            File.WriteAllText(activeFile, "active")

            outputs.ScheduleCleanup first
            do! Task.Delay(TimeSpan.FromMilliseconds 120.0)

            Assert.True(Directory.Exists second.Directory)
            Assert.True(File.Exists activeFile)

            // Current generation cleanup still removes the directory once no successor exists.
            outputs.ScheduleCleanup second
            do! Task.Delay(TimeSpan.FromMilliseconds 150.0)

            Assert.False(Directory.Exists second.Directory)
        finally
            if Directory.Exists root then
                Directory.Delete(root, true)
    }

[<Fact>]
let ``session releases registry claim when HLS output initialization fails`` () =
    task {
        let blockingFile = Path.Combine(Path.GetTempPath(), $"psdb-hls-block-{Guid.NewGuid():N}")
        File.WriteAllText(blockingFile, "not a directory")

        try
            let registry = StreamRegistry()
            let outputs = HlsOutputs(blockingFile, TimeSpan.FromSeconds 1.0, NullLogger.Instance)
            let options = defaultSessionOptions "secret"

            let listener = new TcpListener(IPAddress.Loopback, 0)
            listener.Start()

            try
                let port = (listener.LocalEndpoint :?> IPEndPoint).Port
                let acceptTask = listener.AcceptSocketAsync()

                use client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
                do! client.ConnectAsync(IPAddress.Loopback, port)
                let! serverSocket = acceptTask

                let session = RtmpSession(1L, serverSocket, options, registry, outputs, NullLogger.Instance)
                let runTask = session.RunAsync(CancellationToken.None)

                use stream = new NetworkStream(client, false)

                // Simple RTMP handshake: C0 + C1 -> S0 + S1 + S2 -> C2
                let c0c1 = Array.zeroCreate<byte> (1 + Handshake.PacketSize)
                c0c1[0] <- 3uy
                do! stream.WriteAsync(c0c1.AsMemory())

                let s0s1s2 = Array.zeroCreate<byte> (1 + 2 * Handshake.PacketSize)
                do! stream.ReadExactlyAsync(s0s1s2.AsMemory())
                do! stream.WriteAsync(s0s1s2.AsMemory(1, Handshake.PacketSize))

                let writer = ChunkWriter(stream)

                let sendCommand streamId values =
                    writer.Write(
                        Messages.ChunkStreamId.Command,
                        { Timestamp = 0u
                          TypeId = MessageType.CommandAmf0
                          StreamId = streamId
                          Payload = encode values }
                    )

                sendCommand 0 [ String "connect"; Number 1.0; Object [ "app", String "live" ] ]
                sendCommand 0 [ String "createStream"; Number 2.0; Null ]
                sendCommand 1 [ String "publish"; Number 3.0; Null; String "demo?password=secret"; String "live" ]
                do! writer.FlushAsync(CancellationToken.None)

                do! runTask.WaitAsync(TimeSpan.FromSeconds 5.0)

                Assert.Equal(None, registry.CurrentPath)
                Assert.Equal(Claimed, registry.Claim(2L, "/live/other", ignore))
            finally
                listener.Stop()
        finally
            if File.Exists blockingFile then
                File.Delete(blockingFile)
    }

let private waitUntilBlocked (t: Thread) (timeout: TimeSpan) =
    let sw = Diagnostics.Stopwatch.StartNew()

    while (t.ThreadState &&& ThreadState.WaitSleepJoin) = enum 0 && sw.Elapsed < timeout do
        Thread.Yield() |> ignore

    (t.ThreadState &&& ThreadState.WaitSleepJoin) <> enum 0

type private RecordingLogger(?onLog: LogLevel -> string -> unit) =
    let entries = ConcurrentQueue<LogLevel * string>()

    member _.Entries = entries.ToArray()

    interface ILogger with
        member _.BeginScope<'TState when 'TState: not null>(_state: 'TState) : IDisposable =
            { new IDisposable with
                member _.Dispose() = () }

        member _.IsEnabled(_level: LogLevel) = true

        member _.Log<'TState>(level: LogLevel, _eventId: EventId, state: 'TState, ex: exn, formatter: Func<'TState, exn, string>) =
            let message = formatter.Invoke(state, ex)
            entries.Enqueue(level, message)
            onLog |> Option.iter (fun cb -> cb level message)

[<Fact>]
let ``evicted publisher cannot reclaim or strand the registry`` () =
    let registry = StreamRegistry()
    use aEvictStarted = new ManualResetEventSlim(false)
    use allowAEvictToFinish = new ManualResetEventSlim(false)
    use aReadyToReclaim = new ManualResetEventSlim(false)
    let mutable aEvicted = false
    let mutable bEvicted = false
    let mutable resultB = Unchecked.defaultof<ClaimResult>
    let mutable resultA = Unchecked.defaultof<ClaimResult>

    let canClaimA () = not (Volatile.Read(&aEvicted))

    Assert.Equal(
        Claimed,
        registry.Claim(
            1L,
            "/live/a",
            (fun () ->
                Volatile.Write(&aEvicted, true)
                aEvictStarted.Set()
                allowAEvictToFinish.Wait()),
            canClaimA
        )
    )

    let threadB =
        Thread(fun () ->
            resultB <- registry.Claim(2L, "/live/a", fun () -> Volatile.Write(&bEvicted, true)))

    threadB.Start()
    Assert.True(aEvictStarted.Wait(TimeSpan.FromSeconds 5.0))

    // Evicted publisher A attempts to reclaim while B still holds the claim mutex.
    let threadA =
        Thread(fun () ->
            aReadyToReclaim.Set()
            resultA <- registry.Claim(1L, "/live/a", ignore, canClaimA))

    threadA.Start()
    Assert.True(aReadyToReclaim.Wait(TimeSpan.FromSeconds 5.0))
    Assert.True(waitUntilBlocked threadA (TimeSpan.FromSeconds 5.0))

    allowAEvictToFinish.Set()
    Assert.True(threadB.Join(TimeSpan.FromSeconds 5.0))
    Assert.True(threadA.Join(TimeSpan.FromSeconds 5.0))

    Assert.Equal(TookOver, resultB)
    Assert.Equal(Cancelled, resultA)
    Assert.False(Volatile.Read(&bEvicted))
    Assert.Equal(Some "/live/a", registry.CurrentPath)

    // Releasing B cleanly frees the registry (not stranded by A).
    registry.Release 2L
    Assert.Equal(None, registry.CurrentPath)
    Assert.Equal(Claimed, registry.Claim(3L, "/live/other", ignore))

[<Fact>]
let ``concurrent three-publisher takeover waits for prior eviction before allowing third publisher`` () =
    let registry = StreamRegistry()
    use aEvictStarted = new ManualResetEventSlim(false)
    use allowAEvictToFinish = new ManualResetEventSlim(false)
    use cReadyToClaim = new ManualResetEventSlim(false)
    let mutable aEvictFinished = false
    let mutable cEnteredClaimGate = false
    let mutable aFinishedBeforeCEntered = false
    let mutable aFinishedBeforeBEvicted = false
    let mutable resultB = Unchecked.defaultof<ClaimResult>
    let mutable resultC = Unchecked.defaultof<ClaimResult>

    Assert.Equal(
        Claimed,
        registry.Claim(
            1L,
            "/live/a",
            fun () ->
                aEvictStarted.Set()
                allowAEvictToFinish.Wait()
                Volatile.Write(&aEvictFinished, true)
        )
    )

    let threadB =
        Thread(fun () ->
            resultB <-
                registry.Claim(
                    2L,
                    "/live/a",
                    fun () -> aFinishedBeforeBEvicted <- Volatile.Read(&aEvictFinished)
                ))

    threadB.Start()
    Assert.True(aEvictStarted.Wait(TimeSpan.FromSeconds 5.0))

    // Third publisher attempts to take over while B is still waiting for A's eviction.
    let threadC =
        Thread(fun () ->
            cReadyToClaim.Set()

            resultC <-
                registry.Claim(
                    3L,
                    "/live/a",
                    ignore,
                    canClaim = fun () ->
                        aFinishedBeforeCEntered <- Volatile.Read(&aEvictFinished)
                        Volatile.Write(&cEnteredClaimGate, true)
                        true
                ))

    threadC.Start()
    Assert.True(cReadyToClaim.Wait(TimeSpan.FromSeconds 5.0))
    // Deterministically verify C is blocked on the claim mutex while A's eviction has not completed.
    Assert.True(waitUntilBlocked threadC (TimeSpan.FromSeconds 5.0))
    Assert.False(Volatile.Read(&cEnteredClaimGate))
    Assert.False(Volatile.Read(&aEvictFinished))

    allowAEvictToFinish.Set()

    Assert.True(threadB.Join(TimeSpan.FromSeconds 5.0))
    Assert.True(threadC.Join(TimeSpan.FromSeconds 5.0))

    Assert.Equal(TookOver, resultB)
    Assert.Equal(TookOver, resultC)
    Assert.True(aFinishedBeforeCEntered)
    Assert.True(aFinishedBeforeBEvicted)
    Assert.Equal(Some "/live/a", registry.CurrentPath)

[<Fact>]
let ``takeover rolls back successor claim if previous session eviction throws`` () =
    let registry = StreamRegistry()

    Assert.Equal(Claimed, registry.Claim(1L, "/live/a", fun () -> raise (ObjectDisposedException("abort"))))
    registry.MarkLive 1L

    Assert.Throws<ObjectDisposedException>(fun () ->
        registry.Claim(2L, "/live/a", ignore) |> ignore)
    |> ignore

    Assert.Equal(None, registry.CurrentPath)
    Assert.False registry.IsLive
    Assert.Equal(Claimed, registry.Claim(3L, "/live/other", ignore))

[<Fact>]
let ``disconnect racing with takeover does not throw or strand registry claim`` () =
    task {
        let root = Path.Combine(Path.GetTempPath(), $"psdb-takeover-race-{Guid.NewGuid():N}")

        try
            let listener = new TcpListener(IPAddress.Loopback, 0)
            listener.Start()

            try
                let port = (listener.LocalEndpoint :?> IPEndPoint).Port

                let acceptPair () =
                    task {
                        let acceptTask = listener.AcceptSocketAsync()
                        let client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
                        do! client.ConnectAsync(IPAddress.Loopback, port)
                        let! serverSocket = acceptTask
                        return client, serverSocket
                    }

                let sendCommand (writer: ChunkWriter) streamId values =
                    writer.Write(
                        Messages.ChunkStreamId.Command,
                        { Timestamp = 0u
                          TypeId = MessageType.CommandAmf0
                          StreamId = streamId
                          Payload = encode values }
                    )

                let connectAndCreateStream (client: Socket) =
                    task {
                        let stream = new NetworkStream(client, false)
                        let c0c1 = Array.zeroCreate<byte> (1 + Handshake.PacketSize)
                        c0c1[0] <- 3uy
                        do! stream.WriteAsync(c0c1.AsMemory())

                        let s0s1s2 = Array.zeroCreate<byte> (1 + 2 * Handshake.PacketSize)
                        do! stream.ReadExactlyAsync(s0s1s2.AsMemory())
                        do! stream.WriteAsync(s0s1s2.AsMemory(1, Handshake.PacketSize))

                        let writer = ChunkWriter(stream)
                        sendCommand writer 0 [ String "connect"; Number 1.0; Object [ "app", String "live" ] ]
                        sendCommand writer 0 [ String "createStream"; Number 2.0; Null ]
                        do! writer.FlushAsync(CancellationToken.None)

                        // Wait until the server has processed connect/createStream and replied,
                        // so the session is in Connected state ready for publish.
                        let drainBuf = Array.zeroCreate<byte> 1024
                        let! _ = stream.ReadAsync(drainBuf.AsMemory())
                        return stream, writer
                    }

                let sendPublish (writer: ChunkWriter) =
                    task {
                        sendCommand writer 1 [ String "publish"; Number 3.0; Null; String "demo?password=secret"; String "live" ]
                        do! writer.FlushAsync(CancellationToken.None)
                    }

                let registry = StreamRegistry()
                let outputs = HlsOutputs(root, TimeSpan.FromSeconds 5.0, NullLogger.Instance)
                let options = defaultSessionOptions "secret"

                use session1Publishing = new ManualResetEventSlim(false)
                use session1Disconnecting = new ManualResetEventSlim(false)
                use allowSession1Finally = new ManualResetEventSlim(false)
                use session2TookOver = new ManualResetEventSlim(false)
                use session2Publishing = new ManualResetEventSlim(false)

                let log1 =
                    RecordingLogger(fun _ msg ->
                        if msg.Contains("publishing /live/demo") then
                            session1Publishing.Set()
                        elif msg.Contains("disconnected") then
                            session1Disconnecting.Set()
                            allowSession1Finally.Wait(TimeSpan.FromSeconds 5.0) |> ignore)

                let log2 =
                    RecordingLogger(fun _ msg ->
                        if msg.Contains("took over /live/demo") then
                            session2TookOver.Set()
                            allowSession1Finally.Set()
                        elif msg.Contains("publishing /live/demo") then
                            session2Publishing.Set())

                let! client1, server1 = acceptPair ()
                let session1 = RtmpSession(1L, server1, options, registry, outputs, log1)
                let run1 = session1.RunAsync(CancellationToken.None)
                let! stream1, writer1 = connectAndCreateStream client1
                use _s1 = stream1
                do! sendPublish writer1

                Assert.True(session1Publishing.Wait(TimeSpan.FromSeconds 5.0))
                Assert.Equal(Some "/live/demo", registry.CurrentPath)

                // Prepare session 2 through handshake + connect + createStream BEFORE triggering disconnect/takeover.
                let! client2, server2 = acceptPair ()
                let session2 = RtmpSession(2L, server2, options, registry, outputs, log2)
                let run2 = session2.RunAsync(CancellationToken.None)
                let! stream2, writer2 = connectAndCreateStream client2
                use _s2 = stream2

                // Disconnect client 1 and pause session 1 right before finally cleanup (while still registered).
                client1.Dispose()
                Assert.True(session1Disconnecting.Wait(TimeSpan.FromSeconds 5.0))

                // Now trigger session 2's publish: takeover is guaranteed to run against the disconnecting session 1,
                // and session 1's finally (stopPublishing + abort.Dispose) is released once takeover occurs.
                do! sendPublish writer2

                Assert.True(session2TookOver.Wait(TimeSpan.FromSeconds 5.0))
                Assert.True(session2Publishing.Wait(TimeSpan.FromSeconds 5.0))
                do! run1.WaitAsync(TimeSpan.FromSeconds 5.0)

                Assert.Equal(Some "/live/demo", registry.CurrentPath)

                client2.Dispose()
                do! run2.WaitAsync(TimeSpan.FromSeconds 5.0)

                // Assert zero errors after both sessions have completely shut down.
                Assert.DoesNotContain(log1.Entries, fun (lvl, _) -> lvl >= LogLevel.Error)
                Assert.DoesNotContain(log2.Entries, fun (lvl, _) -> lvl >= LogLevel.Error)
                Assert.Contains(log2.Entries, fun (_, m) -> m.Contains("took over /live/demo"))
                Assert.Equal(None, registry.CurrentPath)
                Assert.Equal(Claimed, registry.Claim(999L, "/live/other", ignore))
            finally
                listener.Stop()
        finally
            if Directory.Exists root then
                Directory.Delete(root, true)
    }
