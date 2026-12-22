namespace WolverineMartenAggregateFSharpSample

open System
open System.Threading.Tasks
open JasperFx.Events
open Marten
open Marten.Events.Aggregation
open Wolverine.Marten

// GH-6887: a projection written in F# that overrides RaiseSideEffects to publish a message through Wolverine when the
// events it folds take the aggregate over a line

type TallyStarted = { Id: Guid }
type Tallied = { Amount: int }

[<CLIMutable>]
type Tally = { Id: Guid; Total: int }

/// Published by TallyProjection when a tally reaches ten
type TallyReachedTen = { TallyId: Guid; Total: int }

// begin-snippet: sample_fsharp_raise_side_effects
type TallyProjection() =
    inherit SingleStreamProjection<Tally, Guid>()

    override _.Evolve(snapshot: Tally, _id: Guid, e: IEvent) : Tally =
        match e.Data with
        | :? TallyStarted as started -> { Id = started.Id; Total = 0 }
        | :? Tallied as tallied -> { snapshot with Total = snapshot.Total + tallied.Amount }
        | _ -> snapshot

    /// Runs after the slice's events are folded. Inline, the message goes out with the same commit
    override _.RaiseSideEffects(_operations: IDocumentOperations, slice: IEventSlice<Tally>) : ValueTask =
        let tally = slice.Snapshot
        let added = slice.Events() |> Seq.sumBy (fun e -> match e.Data with :? Tallied as t -> t.Amount | _ -> 0)

        // Only the commit that takes the tally over the line publishes
        if not (isNull (box tally)) && tally.Total >= 10 && tally.Total - added < 10 then
            slice.PublishMessage({ TallyId = tally.Id; Total = tally.Total })

        ValueTask.CompletedTask
// end-snippet

type AddToTally = { TallyId: Guid; Amount: int }

type AddToTallyHandler =
    [<AggregateHandler>]
    static member Handle(command: AddToTally, tally: Tally) : Tallied = { Amount = command.Amount }

/// What the published TallyReachedTen messages said, for the sample's test to read
module TallyMilestones =
    let received = System.Collections.Concurrent.ConcurrentQueue<TallyReachedTen>()

type TallyReachedTenHandler =
    static member Handle(message: TallyReachedTen) = TallyMilestones.received.Enqueue message
