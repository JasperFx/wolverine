namespace WolverineBehaviouralFSharpHttpApp

open System
open System.Threading.Tasks
open Wolverine.Runtime.Batching
open Wolverine.Shims.MassTransit

// GH-6893: a batched message handler taking IBatchContext, and a MassTransit-style IConsumer<T>, written in F# and
// run on their pre-generated F#

type Tally = { Name: string }

// begin-snippet: sample_fsharp_batch_handler
/// Handles Tally messages in batches, configured with opts.BatchMessagesOf<Tally>()
type TallyBatchHandler =
    static member Handle(tallies: Tally[], batch: IBatchContext) =
        let names = tallies |> Array.map (fun t -> t.Name) |> Array.sort
        HttpSink.record $"""batch {String.Join(",", names)} of {batch.Members.Count} ({batch.BatchId <> Guid.Empty})"""
// end-snippet

type PlaceOrder = { OrderId: string }
type OrderPlaced = { OrderId: string }

// begin-snippet: sample_fsharp_masstransit_consumer
/// Wolverine finds the public Consume method. F# implements interfaces explicitly, so the class exposes one and the
/// interface implementation calls it
type PlaceOrderConsumer() =
    member this.Consume(context: ConsumeContext<PlaceOrder>) : Task =
        HttpSink.record $"consumed {context.Message.OrderId}"
        context.Publish({ OrderPlaced.OrderId = context.Message.OrderId })

    interface IConsumer<PlaceOrder> with
        member this.Consume(context) = this.Consume(context)
// end-snippet

type OrderPlacedHandler =
    static member Handle(placed: OrderPlaced) = HttpSink.record $"placed {placed.OrderId}"
