namespace WolverineMartenAggregateFSharpSample

open System
open System.Collections.Generic
open System.Linq
open Wolverine.Marten

/// GH-6887: increments the counter once per step, one Incremented event each
type IncrementInSteps = { CounterId: Guid; Steps: int }

/// GH-6887. An aggregate handler that returns its events as an IAsyncEnumerable<obj>, each one appended to the
/// counter's stream as it is read. F# has no IAsyncEnumerable builder of its own: AsyncEnumerable.ToAsyncEnumerable
/// (in the .NET 10 base library) turns a seq into one, and FSharp.Control.TaskSeq's taskSeq { } can await between items
// begin-snippet: sample_fsharp_aggregate_handler_async_enumerable
type IncrementInStepsHandler =
    [<AggregateHandler>]
    static member Handle(command: IncrementInSteps, counter: Counter) : IAsyncEnumerable<obj> =
        AsyncEnumerable.ToAsyncEnumerable(seq { for _ in 1 .. command.Steps -> box { By = 1 } })
// end-snippet
