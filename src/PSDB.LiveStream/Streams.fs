/// Shared state across RTMP sessions: who is publishing, whether the stream is live, and HLS output folders.
module PSDB.LiveStream.Streams

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.IO
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.Logging

/// Stream names become directory names, so only a conservative character set is accepted.
let isValidName (name: string) =
    not (String.IsNullOrEmpty name)
    && name.Length <= 64
    && name |> Seq.forall (fun c -> Char.IsAsciiLetterOrDigit c || c = '-' || c = '_')

/// Splits "stream?key=value&..." into the stream name and its arguments.
let parsePublishName (publishName: string) =
    let name, query =
        match publishName.IndexOf '?' with
        | -1 -> publishName, ""
        | i -> publishName.Substring(0, i), publishName.Substring(i + 1)

    let arguments =
        query.Split('&', StringSplitOptions.RemoveEmptyEntries)
        |> Array.choose (fun pair ->
            match pair.IndexOf '=' with
            | -1 -> None
            | i ->
                let key = Uri.UnescapeDataString(pair.Substring(0, i))
                let value = Uri.UnescapeDataString(pair.Substring(i + 1))
                if key = "" || value = "" then None else Some(key, value))
        |> Map.ofArray

    name, arguments

type ClaimResult =
    | Claimed
    /// The same stream was already claimed (typically a dropped connection the encoder is reconnecting
    /// from); the previous session has been evicted.
    | TookOver
    | Busy of currentPath: string
    /// The claimant became ineligible (for example, already evicted or cancelled) before the claim took effect.
    | Cancelled

type private Publisher =
    { SessionId: int64
      Path: string
      Evict: unit -> unit }

type StreamSnapshot =
    { IsLive: bool
      StreamPath: string option
      InstanceId: string
      Sequence: int64 }

/// Only one stream is published at a time. The website's "live" indicator follows that stream.
type StreamRegistry(?onLiveChanged: StreamSnapshot -> unit) =
    let gate = obj ()
    let claimGate = obj ()
    let instanceId = Guid.NewGuid().ToString("N")
    let mutable publisher: Publisher option = None
    let mutable live = false
    let mutable sequence = 0L
    let notify = defaultArg onLiveChanged ignore

    let releaseLocked (sessionId: int64) =
        match publisher with
        | Some p when p.SessionId = sessionId ->
            let wasLive = live
            publisher <- None
            live <- false

            if wasLive then
                sequence <- sequence + 1L

                notify
                    { IsLive = false
                      StreamPath = None
                      InstanceId = instanceId
                      Sequence = sequence }
        | _ -> ()

    member _.IsLive = lock gate (fun () -> live)

    member _.CurrentPath = lock gate (fun () -> publisher |> Option.map _.Path)

    member _.GetSnapshot() : StreamSnapshot =
        lock gate (fun () ->
            { IsLive = live
              StreamPath = if live then publisher |> Option.map _.Path else None
              InstanceId = instanceId
              Sequence = sequence })

    /// Claims the single publishing slot for an authenticated session. Publishing to the stream that is already
    /// claimed replaces the old session: when an encoder's connection drops silently, the server can't tell
    /// until the idle timeout, and the encoder's reconnect would otherwise be refused until then.
    /// evict must stop the session from touching the stream's output before it returns.
    /// Optional canClaim is checked while holding the claim mutex before replacing any current publisher.
    member _.Claim(sessionId: int64, streamPath: string, evict: unit -> unit, ?canClaim: unit -> bool) =
        let isEligible = defaultArg canClaim (fun () -> true)

        lock claimGate (fun () ->
            if not (isEligible ()) then
                Cancelled
            else
                let result, previous =
                    lock gate (fun () ->
                        let claim () =
                            publisher <-
                                Some
                                    { SessionId = sessionId
                                      Path = streamPath
                                      Evict = evict }

                        match publisher with
                        | None ->
                            claim ()
                            Claimed, None
                        | Some current when current.Path = streamPath ->
                            claim ()
                            TookOver, Some current
                        | Some current -> Busy current.Path, None)

                // Outside the state lock (but serialized by claimGate): eviction waits for the old session's
                // in-flight HLS write to complete before any third publisher can take over the same stream.
                match previous with
                | None -> result
                | Some p ->
                    try
                        p.Evict()
                        result
                    with _ ->
                        lock gate (fun () -> releaseLocked sessionId)
                        reraise ())

    member _.MarkLive(sessionId: int64) =
        lock gate (fun () ->
            match publisher with
            | Some p when p.SessionId = sessionId && not live ->
                live <- true
                sequence <- sequence + 1L

                notify
                    { IsLive = true
                      StreamPath = Some p.Path
                      InstanceId = instanceId
                      Sequence = sequence }
            | _ -> ())

    member _.Release(sessionId: int64) = lock gate (fun () -> releaseLocked sessionId)

type PreparedOutput =
    { Directory: string
      Generation: int64 }

/// Owns the HLS output root: prepares a clean folder when a stream starts and deletes it a while after it ends.
type HlsOutputs(root: string, cleanupDelay: TimeSpan, logger: ILogger) =
    let gate = obj ()
    let mutable nextGeneration = 0L
    let activeGenerations = Dictionary<string, int64>(StringComparer.Ordinal)
    let pendingCleanups = Dictionary<string, int64 * CancellationTokenSource>(StringComparer.Ordinal)

    let cancelCleanupLocked (directory: string) =
        match pendingCleanups.TryGetValue directory with
        | true, (_, cts) ->
            pendingCleanups.Remove directory |> ignore
            cts.Cancel()
        | false, _ -> ()

    member _.Root = root

    /// Returns an empty directory for app/stream (both already validated by isValidName) paired with a generation token.
    member _.Prepare(app: string, stream: string) : PreparedOutput =
        lock gate (fun () ->
            let directory = Path.Combine(root, app, stream)
            cancelCleanupLocked directory

            if Directory.Exists directory then
                Directory.Delete(directory, true)

            Directory.CreateDirectory directory |> ignore
            nextGeneration <- nextGeneration + 1L
            let generation = nextGeneration
            activeGenerations[directory] <- generation

            { Directory = directory
              Generation = generation })

    member _.ScheduleCleanup(output: PreparedOutput) =
        let scheduled =
            lock gate (fun () ->
                match activeGenerations.TryGetValue output.Directory with
                | true, currentGeneration when currentGeneration = output.Generation ->
                    cancelCleanupLocked output.Directory
                    let cts = new CancellationTokenSource()
                    pendingCleanups[output.Directory] <- (output.Generation, cts)
                    Some cts
                | _ -> None)

        match scheduled with
        | None -> ()
        | Some cts ->
            task {
                try
                    try
                        do! Task.Delay(cleanupDelay, cts.Token)

                        let deleted =
                            lock gate (fun () ->
                                let stillActive =
                                    match activeGenerations.TryGetValue output.Directory with
                                    | true, g -> g = output.Generation
                                    | false, _ -> false

                                let stillPending =
                                    match pendingCleanups.TryGetValue output.Directory with
                                    | true, (g, c) when g = output.Generation && obj.ReferenceEquals(c, cts) ->
                                        pendingCleanups.Remove output.Directory |> ignore
                                        true
                                    | _ -> false

                                if stillActive && stillPending then
                                    activeGenerations.Remove output.Directory |> ignore

                                    if Directory.Exists output.Directory then
                                        Directory.Delete(output.Directory, true)
                                        true
                                    else
                                        false
                                else
                                    false)

                        if deleted then
                            logger.LogInformation("Removed HLS output {Directory}", output.Directory)
                    with
                    | :? OperationCanceledException -> ()
                    | ex -> logger.LogWarning(ex, "Failed to remove HLS output {Directory}", output.Directory)
                finally
                    lock gate (fun () ->
                        match pendingCleanups.TryGetValue output.Directory with
                        | true, (_, c) when obj.ReferenceEquals(c, cts) ->
                            pendingCleanups.Remove output.Directory |> ignore
                        | _ -> ())

                    cts.Dispose()
            }
            |> ignore
