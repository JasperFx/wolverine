namespace WolverineBehaviouralFSharpHttpApp

open System
open System.Collections.Generic
open System.Linq
open System.Net.ServerSentEvents
open System.Threading
open System.Threading.Tasks
open Wolverine.Http

// GH-6887. Handlers and endpoints that return an IAsyncEnumerable<T>, run on their pre-generated F#. F# has no
// IAsyncEnumerable builder of its own: AsyncEnumerable.ToAsyncEnumerable (part of the .NET 10 base library) turns a
// seq into one, and FSharp.Control.TaskSeq's taskSeq { } can await between the items

type Reading = { Sequence: int; Value: string }

module Readings =
    let take (count: int) : IAsyncEnumerable<Reading> =
        AsyncEnumerable.ToAsyncEnumerable(seq { for i in 1..count -> { Sequence = i; Value = $"reading {i}" } })

// begin-snippet: sample_fsharp_stream_response
type ReadingsEndpoint =
    /// Newline-delimited JSON, one line per reading, written as each one is read
    [<WolverineGet("/fsharp/readings/ndjson"); StreamResponse>]
    static member NdJson() : IAsyncEnumerable<Reading> = Readings.take 3

    /// One JSON array, streamed
    [<WolverineGet("/fsharp/readings/array"); StreamResponse(StreamFormat.JsonArray)>]
    static member Array() : IAsyncEnumerable<Reading> = Readings.take 3

    /// Server-Sent Events, one event per reading
    [<WolverineGet("/fsharp/readings/sse"); StreamResponse(StreamFormat.ServerSentEvents)>]
    static member Sse() : IAsyncEnumerable<Reading> = Readings.take 3
// end-snippet

    /// Server-Sent Events whose event type and id the endpoint sets itself
    [<WolverineGet("/fsharp/readings/events"); StreamResponse>]
    static member Events() : IAsyncEnumerable<SseItem<Reading>> =
        AsyncEnumerable.ToAsyncEnumerable(
            seq { for i in 1..2 -> SseItem<Reading>({ Sequence = i; Value = $"event {i}" }, "reading", EventId = string i) })

/// Answered with a stream through IMessageBus.StreamAsync<int>
type CountTo = { Limit: int }

/// Each one is handled as a cascaded message
type CountdownTick = { Remaining: int }

type StartCountdown = { From: int }

type ReadingSummary = { Count: int; Last: int }

// begin-snippet: sample_fsharp_async_enumerable_handlers
/// Streams its answer back to IMessageBus.StreamAsync<int>
type CountToHandler =
    static member Handle(command: CountTo) : IAsyncEnumerable<int> =
        AsyncEnumerable.ToAsyncEnumerable(seq { 1 .. command.Limit })

/// Cascades every message it yields
type StartCountdownHandler =
    static member Handle(command: StartCountdown) : IAsyncEnumerable<obj> =
        AsyncEnumerable.ToAsyncEnumerable(seq { for i in command.From .. -1 .. 1 -> box { Remaining = i } })

/// Takes a whole stream of readings from IMessageBus.StreamAsync<Reading, ReadingSummary>
type ReadingSummaryHandler =
    static member Handle(readings: IAsyncEnumerable<Reading>, cancellation: CancellationToken) : Task<ReadingSummary> =
        task {
            let! all = AsyncEnumerable.ToListAsync(readings, cancellation)
            return { Count = all.Count; Last = (if all.Count = 0 then 0 else all[all.Count - 1].Sequence) }
        }
// end-snippet

type CountdownTickHandler =
    static member Handle(tick: CountdownTick) = HttpSink.record $"tick {tick.Remaining}"

type CountdownEndpoint =
    /// An endpoint's IAsyncEnumerable<obj> cascades each message it yields
    [<WolverinePost("/fsharp/countdown")>]
    static member Post(command: StartCountdown) : IAsyncEnumerable<obj> =
        AsyncEnumerable.ToAsyncEnumerable(seq { for i in command.From .. -1 .. 1 -> box { Remaining = i } })
