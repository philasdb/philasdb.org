/// Accepts RTMP connections and runs a session for each, up to a connection limit.
module PSDB.LiveStream.Rtmp.Server

open System
open System.Net
open System.Net.Sockets
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging
open PSDB.LiveStream.Rtmp.Session
open PSDB.LiveStream.Streams

type RtmpServer
    (
        endpoint: IPEndPoint,
        maxConnections: int,
        options: SessionOptions,
        registry: StreamRegistry,
        outputs: HlsOutputs,
        logger: ILogger
    ) =
    inherit BackgroundService()

    override _.ExecuteAsync(ct: CancellationToken) : Task =
        task {
            use listener = new TcpListener(endpoint)
            listener.Start()
            logger.LogInformation("RTMP server listening on {Endpoint}", endpoint)
            // Not disposed: sessions that outlive the listener still release their slot.
            let slots = new SemaphoreSlim(maxConnections)
            let mutable nextSessionId = 0L

            try
                while not ct.IsCancellationRequested do
                    let! socket = listener.AcceptSocketAsync ct

                    if slots.Wait 0 then
                        socket.NoDelay <- true
                        nextSessionId <- nextSessionId + 1L
                        let session = RtmpSession(nextSessionId, socket, options, registry, outputs, logger)
                        session.RunAsync(ct).ContinueWith(fun (_: Task) -> slots.Release() |> ignore) |> ignore
                    else
                        logger.LogWarning("Refused RTMP connection from {Remote}: connection limit reached", socket.RemoteEndPoint)
                        socket.Dispose()
            with :? OperationCanceledException ->
                ()
        }
