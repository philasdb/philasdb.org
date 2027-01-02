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
    let instanceId = Guid.NewGuid().ToString("N")
    let mutable publisher: Publisher option = None
    let mutable live = false
    let mutable sequence = 0L
    let notify = defaultArg onLiveChanged ignore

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
    member _.Claim(sessionId: int64, streamPath: string, evict: unit -> unit) =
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

        // Outside the lock: eviction waits for the old session's in-flight HLS write.
        previous |> Option.iter (fun p -> p.Evict())
        result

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

    member _.Release(sessionId: int64) =
        lock gate (fun () ->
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
            | _ -> ())

/// Owns the HLS output root: prepares a clean folder when a stream starts and deletes it a while after it ends.
type HlsOutputs(root: string, cleanupDelay: TimeSpan, logger: ILogger) =
    let pendingCleanups = ConcurrentDictionary<string, CancellationTokenSource>()

    let cancelCleanup (directory: string) =
        match pendingCleanups.TryRemove directory with
        | true, cts -> cts.Cancel()
        | _ -> ()

    member _.Root = root

    /// Returns an empty directory for app/stream (both already validated by isValidName).
    member _.Prepare(app: string, stream: string) =
        let directory = Path.Combine(root, app, stream)
        cancelCleanup directory

        if Directory.Exists directory then
            Directory.Delete(directory, true)

        Directory.CreateDirectory directory |> ignore
        directory

    member _.ScheduleCleanup(directory: string) =
        let cts = new CancellationTokenSource()
        cancelCleanup directory
        pendingCleanups[directory] <- cts

        task {
            try
                do! Task.Delay(cleanupDelay, cts.Token)

                if pendingCleanups.TryRemove(KeyValuePair(directory, cts)) && Directory.Exists directory then
                    Directory.Delete(directory, true)
                    logger.LogInformation("Removed HLS output {Directory}", directory)
            with
            | :? OperationCanceledException -> ()
            | ex -> logger.LogWarning(ex, "Failed to remove HLS output {Directory}", directory)
        }
        |> ignore
