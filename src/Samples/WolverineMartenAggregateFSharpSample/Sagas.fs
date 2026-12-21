namespace WolverineMartenAggregateFSharpSample

open System
open JasperFx.Events
open Marten.Events.Aggregation
open Wolverine

// GH-6842: an event-sourced saga written in F#. The JasperFx.Events source generator that dispatches Apply methods only
// reads C#, so the saga is folded by a projection that overrides Evolve. The application registers it, which replaces
// Wolverine's own Inline snapshot of the saga, and the override hands every event to ApplyWolverineEvent first so
// Wolverine's own events (SagaCompleted, compensation, timeouts, child sagas) reach the base type.

type RequestReturn = { Id: Guid; Amount: decimal }
type ReturnRequested = { Amount: decimal }
type ReceiveReturnedItems = { Id: Guid }
type ReturnedItemsReceived = { At: DateTimeOffset }
type CloseReturn = { Id: Guid }

// begin-snippet: sample_fsharp_event_sourced_saga
type ReturnRequest() =
    inherit EventSourcedSaga()
    member val Id = Guid.Empty with get, set
    member val Amount = 0m with get, set
    member val ItemsReceived = false with get, set

    static member Start(request: RequestReturn) : ReturnRequested = { Amount = request.Amount }

    member this.Handle(received: ReceiveReturnedItems) : ReturnedItemsReceived = { At = DateTimeOffset.UtcNow }

    member this.Handle(close: CloseReturn) : unit = this.MarkCompleted()

type ReturnRequestProjection() =
    inherit SingleStreamProjection<ReturnRequest, Guid>()

    override this.Evolve(snapshot: ReturnRequest, id: Guid, e: IEvent) : ReturnRequest =
        let saga = if isNull (box snapshot) then ReturnRequest(Id = id) else snapshot

        // Wolverine's own events first; false for any event of the application's
        if not (saga.ApplyWolverineEvent e) then
            match e.Data with
            | :? ReturnRequested as requested -> saga.Amount <- requested.Amount
            | :? ReturnedItemsReceived -> saga.ItemsReceived <- true
            | _ -> ()

        saga
// end-snippet
