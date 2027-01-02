module PhilaSDB.Web.LivestreamState

open System
open System.Collections.Concurrent
open System.Net.Http
open System.Text.Json
open System.Threading
open System.Threading.Channels
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging
open PhilaSDB.Web.Domain

type LivestreamStateService(config: WebsiteConfig, logger: ILogger<LivestreamStateService>) =
    let stateLock = obj ()
    let subscribers = ConcurrentDictionary<Guid, Channel<LivestreamStatus>>()

    let mutable status: LivestreamStatus =
        { IsLive = false
          HlsUrl = None
          UpdatedAt = DateTimeOffset.MinValue }

    let mutable lastInstanceId: string option = None
    let mutable lastSequence: int64 = -1L

    let broadcast (next: LivestreamStatus) =
        for kvp in subscribers do
            kvp.Value.Writer.TryWrite(next) |> ignore

    member _.GetStatus() : LivestreamStatus =
        lock stateLock (fun () -> status)

    member _.Update
        (
            isLive: bool,
            hlsUrl: string option,
            ?instanceId: string,
            ?sequence: int64
        ) : LivestreamStatus =
        let normalizedUrl =
            if isLive then
                hlsUrl
                |> Option.filter (fun u -> not (String.IsNullOrWhiteSpace(u)))
                |> Option.orElse (Some config.DefaultHlsUrl)
            else
                None

        let now = DateTimeOffset.UtcNow

        let accepted, changed, next =
            lock stateLock (fun () ->
                let isStale =
                    match instanceId, sequence, lastInstanceId with
                    | Some inst, Some seq, Some prevInst when
                        not (String.IsNullOrWhiteSpace(inst))
                        && String.Equals(inst, prevInst, StringComparison.Ordinal)
                        && seq <= lastSequence
                        ->
                        true
                    | _ -> false

                if isStale then
                    false, false, status
                else
                    match instanceId, sequence with
                    | Some inst, Some seq when not (String.IsNullOrWhiteSpace(inst)) ->
                        lastInstanceId <- Some inst
                        lastSequence <- seq
                    | _ -> ()

                    let prev = status

                    let nextState =
                        { IsLive = isLive
                          HlsUrl = normalizedUrl
                          UpdatedAt = now }

                    status <- nextState
                    let didChange = prev.IsLive <> nextState.IsLive || prev.HlsUrl <> nextState.HlsUrl

                    // Enqueue inside the lock so subscribers always observe accepted transitions in strict order.
                    if didChange then
                        broadcast nextState

                    true, didChange, nextState)

        if not accepted then
            logger.LogDebug(
                "Ignored stale livestream update: InstanceId={InstanceId}, Sequence={Sequence}",
                instanceId,
                sequence
            )
        elif changed then
            logger.LogInformation("Livestream state changed: IsLive={IsLive}, HlsUrl={HlsUrl}", next.IsLive, next.HlsUrl)

        next

    member _.Subscribe() : Guid * ChannelReader<LivestreamStatus> =
        let id = Guid.NewGuid()
        let options = BoundedChannelOptions(16, FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true)
        let channel = Channel.CreateBounded<LivestreamStatus>(options)
        subscribers[id] <- channel
        id, channel.Reader

    member _.Unsubscribe(id: Guid) : unit =
        match subscribers.TryRemove(id) with
        | true, ch -> ch.Writer.TryComplete() |> ignore
        | false, _ -> ()

/// One-shot best-effort check on startup against the livestream server's internal .internal URL
/// (which does not wake a stopped Fly machine) so mid-service restarts pick up an active stream.
type LivestreamStartupSyncService
    (
        state: LivestreamStateService,
        httpClientFactory: IHttpClientFactory,
        config: WebsiteConfig,
        logger: ILogger<LivestreamStartupSyncService>
    ) =
    inherit BackgroundService()

    override _.ExecuteAsync(stoppingToken: CancellationToken) =
        task {
            if not (String.IsNullOrWhiteSpace(config.LivestreamInternalUrl)) then
                try
                    use cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken)
                    cts.CancelAfter(TimeSpan.FromSeconds(2.0))
                    let client = httpClientFactory.CreateClient("LivestreamSync")
                    use! response = client.GetAsync(config.LivestreamInternalUrl, cts.Token)

                    if response.IsSuccessStatusCode then
                        use! stream = response.Content.ReadAsStreamAsync(cts.Token)
                        use! doc = JsonDocument.ParseAsync(stream, cancellationToken = cts.Token)
                        let mutable isLiveEl = Unchecked.defaultof<JsonElement>

                        if doc.RootElement.TryGetProperty("isLive", &isLiveEl) && isLiveEl.ValueKind = JsonValueKind.True then
                            let mutable hlsEl = Unchecked.defaultof<JsonElement>
                            let hlsUrl =
                                if doc.RootElement.TryGetProperty("hlsUrl", &hlsEl) && hlsEl.ValueKind = JsonValueKind.String then
                                    Some(hlsEl.GetString())
                                else
                                    None

                            let mutable instEl = Unchecked.defaultof<JsonElement>
                            let instanceId =
                                if doc.RootElement.TryGetProperty("instanceId", &instEl) && instEl.ValueKind = JsonValueKind.String then
                                    Some(instEl.GetString())
                                else
                                    None

                            let mutable seqEl = Unchecked.defaultof<JsonElement>
                            let sequence =
                                if doc.RootElement.TryGetProperty("sequence", &seqEl) && seqEl.ValueKind = JsonValueKind.Number then
                                    match seqEl.TryGetInt64() with
                                    | true, s -> Some s
                                    | false, _ -> None
                                else
                                    None

                            match instanceId, sequence with
                            | Some inst, Some seq -> state.Update(true, hlsUrl, inst, seq) |> ignore
                            | _ -> state.Update(true, hlsUrl) |> ignore
                            logger.LogInformation("Startup sync detected active livestream.")
                with ex ->
                    logger.LogDebug(ex, "Startup livestream sync skipped (server likely offline or unreachable).")
        }
