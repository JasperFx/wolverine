namespace Wolverine.Core.FSharpFixture.Storage

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Linq
open JasperFx.Events
open JasperFx.Events.Documents
open Wolverine
open Wolverine.Persistence
open Wolverine.Persistence.EventSourcing

// GH-6893: F# handlers on Wolverine's in-memory prototyping store, Redis, Amazon S3 and Azure Blob Storage. The storage
// compile gate (Wolverine.Core.FSharpTests) renders their chains to F# into InMemoryGenerated.fs and
// StoresGenerated.fs and builds this project; the in-memory ones also run on that F# under TypeLoadMode.Static

/// What ran, for the in-memory run on pre-generated F#
module StorageSink =
    let seen = ConcurrentQueue<string>()
    let record (value: string) = seen.Enqueue value
    let reset () = seen.Clear()
    let all () = seen.ToArray()

// ---------------------------------------------------------------- the in-memory prototyping store

[<CLIMutable>]
type MemoryNote = { Id: Guid; Text: string }

type AddMemoryNote = { NoteId: Guid; Text: string }

// begin-snippet: sample_fsharp_in_memory_store
/// The store-agnostic session contract, opened on the in-memory store and committed after the handler
type AddMemoryNoteHandler =
    static member Handle(command: AddMemoryNote, session: IDocumentSessionOperations) : unit =
        session.Store({ MemoryNote.Id = command.NoteId; Text = command.Text })

type RenameMemoryNote = { NoteId: Guid; Text: string }

/// An [Entity] loaded from the store, and a storage action returned
type RenameMemoryNoteHandler =
    static member Handle(command: RenameMemoryNote, [<Entity("NoteId")>] note: MemoryNote) : IStorageAction<MemoryNote> =
        Storage.Store({ note with Text = command.Text }) :> IStorageAction<_>
// end-snippet

type CountMemoryNotes = { Text: string }

/// [All], [FirstOrDefault] and [Queryable] against the in-memory store
type CountMemoryNotesHandler =
    static member Handle(command: CountMemoryNotes, [<All>] notes: IReadOnlyList<MemoryNote>,
                         [<FirstOrDefault>] first: MemoryNote, [<Queryable>] queryable: IQueryable<MemoryNote>) : unit =
        let matching = queryable.Where(fun note -> note.Text = command.Text).Count()
        StorageSink.record $"count {notes.Count} {not (isNull (box first))} {matching}"

type StartTrip = { Id: Guid }
type FinishTrip = { Id: Guid }

/// A saga on the in-memory store: loaded, stored, and deleted when it completes
type TripSaga() =
    inherit Saga()
    member val Id = Guid.Empty with get, set
    member val Legs = 0 with get, set

    static member Start(command: StartTrip) =
        StorageSink.record "trip started"
        TripSaga(Id = command.Id, Legs = 1)

    member this.Handle(command: FinishTrip) =
        StorageSink.record $"trip finished after {this.Legs} leg(s)"
        this.MarkCompleted()

/// The events of an in-memory event-sourced account
type AccountOpened = { Balance: decimal }
type Deposited = { Amount: decimal }

[<CLIMutable>]
type MemoryAccount = { Id: Guid; Balance: decimal }

/// The JasperFx.Events source generator is C# only, so the F# aggregate folds its events in a projection that overrides
/// Evolve, registered on the in-memory store
type MemoryAccountProjection() =
    inherit JasperFx.Events.InMemory.Projections.SingleStreamProjection<MemoryAccount, Guid>()

    override _.Evolve(snapshot: MemoryAccount, id: Guid, e: IEvent) : MemoryAccount =
        match e.Data with
        | :? AccountOpened as opened -> { Id = id; Balance = opened.Balance }
        | :? Deposited as deposited -> { snapshot with Balance = snapshot.Balance + deposited.Amount }
        | _ -> snapshot

type Deposit = { MemoryAccountId: Guid; Amount: decimal }

/// The aggregate handler workflow against the in-memory store
type DepositHandler =
    static member Handle(command: Deposit, [<WriteModel>] account: MemoryAccount) : Deposited =
        { Amount = command.Amount }

type ReadBalance = { MemoryAccountId: Guid }

/// The aggregate's latest state, for a read
type ReadBalanceHandler =
    static member Handle(command: ReadBalance, [<ReadModel>] account: MemoryAccount) : unit =
        StorageSink.record $"balance {account.Balance}"

// ---------------------------------------------------------------- Redis, Amazon S3 and Azure Blob Storage

[<CLIMutable>]
type RedisQuote = { Id: string; Price: decimal }

type QuoteRedis = { Id: string; Price: decimal }
type RepriceRedis = { QuoteId: string; Price: decimal }

/// A document written to Redis with a storage action, and an [Entity] loaded from it
type RedisQuoteHandler =
    static member Handle(command: QuoteRedis) : IStorageAction<RedisQuote> =
        Storage.Insert({ RedisQuote.Id = command.Id; Price = command.Price }) :> IStorageAction<_>

    static member Handle(command: RepriceRedis, [<Entity("QuoteId")>] quote: RedisQuote) : IStorageAction<RedisQuote> =
        Storage.Update({ quote with Price = command.Price }) :> IStorageAction<_>

type StartRedisOrder = { Id: string }
type ShipRedisOrder = { Id: string }

/// A saga on Redis: inserted, updated and deleted compare-and-swap against the revision it was read at
type RedisOrderSaga() =
    inherit Saga()
    member val Id = "" with get, set
    member val Shipped = false with get, set

    static member Start(command: StartRedisOrder) = RedisOrderSaga(Id = command.Id)

    member this.Handle(command: ShipRedisOrder) =
        this.Shipped <- true
        this.MarkCompleted()

[<CLIMutable>]
type S3Invoice = { Id: string; Body: string }

type WriteS3Invoice = { Id: string; Body: string }
type DeleteS3Invoice = { InvoiceId: string }

/// A document written to Amazon S3, and an [Entity] loaded from it and deleted
type S3InvoiceHandler =
    static member Handle(command: WriteS3Invoice) : IStorageAction<S3Invoice> =
        Storage.Store({ S3Invoice.Id = command.Id; Body = command.Body }) :> IStorageAction<_>

    static member Handle(command: DeleteS3Invoice, [<Entity("InvoiceId")>] invoice: S3Invoice) : IStorageAction<S3Invoice> =
        Storage.Delete(invoice) :> IStorageAction<_>

[<CLIMutable>]
type BlobReport = { Id: string; Body: string }

type WriteBlobReport = { Id: string; Body: string }
type DeleteBlobReport = { ReportId: string }

/// A document written to Azure Blob Storage, and an [Entity] loaded from it and deleted
type BlobReportHandler =
    static member Handle(command: WriteBlobReport) : IStorageAction<BlobReport> =
        Storage.Store({ BlobReport.Id = command.Id; Body = command.Body }) :> IStorageAction<_>

    static member Handle(command: DeleteBlobReport, [<Entity("ReportId")>] report: BlobReport) : IStorageAction<BlobReport> =
        Storage.Delete(report) :> IStorageAction<_>
