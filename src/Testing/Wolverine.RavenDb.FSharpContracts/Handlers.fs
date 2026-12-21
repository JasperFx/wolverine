namespace Wolverine.RavenDb.FSharpContracts

open System.Collections.Generic
open System.Linq
open System.Threading.Tasks
open Raven.Client.Documents.Session
open Wolverine
open Wolverine.Attributes
open Wolverine.Persistence
open Wolverine.RavenDb

/// The RavenDB document the handlers store and load
[<AllowNullLiteral>]
type FakeDoc() =
    member val Id: string = null with get, set
    member val Name: string = null with get, set

type CreateDoc = { DocId: string }
type StoreDocCommand = { StoreId: string }
type DeleteDocCommand = { DeleteId: string }
type RenameDoc = { FakeDocId: string; Name: string }
type CountDocs = { CountMarker: string }
type FirstDoc = { FirstMarker: string }
type QueryDocs = { QueryMarker: string }
type AuditDoc = { AuditId: string }

/// The handlers of GH-6841: every RavenDB-backed chain goes through the RavenDB TransactionalFrame
// begin-snippet: sample_fsharp_ravendb_handlers
type SweepHandler =
    [<Transactional>]
    static member Handle(message: CreateDoc, session: IAsyncDocumentSession) : Task =
        session.StoreAsync(FakeDoc(Id = message.DocId))

    static member Handle(message: StoreDocCommand) : IRavenDbOp =
        RavenOps.Store(FakeDoc(Id = message.StoreId))

    static member Handle(message: DeleteDocCommand) : IRavenDbOp =
        RavenOps.DeleteById(message.DeleteId)

    static member Handle(message: RenameDoc, [<Entity>] doc: FakeDoc, session: IAsyncDocumentSession) : Task =
        doc.Name <- message.Name
        session.StoreAsync(doc)
// end-snippet

type ReadingHandler =
    [<Transactional>]
    static member Handle(_message: CountDocs, [<All>] docs: IReadOnlyList<FakeDoc>) : unit =
        ignore docs

    [<Transactional>]
    static member Handle(_message: FirstDoc, [<FirstOrDefault>] doc: FakeDoc) : unit =
        ignore doc

    [<Transactional>]
    static member Handle(_message: QueryDocs, [<Queryable>] docs: IQueryable<FakeDoc>) : unit =
        ignore docs

/// Middleware that asks for the session before the transactional frame does (GH-5678)
type AuditDocHandler =
    static member Before(message: AuditDoc, session: IAsyncDocumentSession) : Task =
        session.StoreAsync(FakeDoc(Id = message.AuditId, Name = "audit"))

    [<Transactional>]
    static member Handle(message: AuditDoc, session: IAsyncDocumentSession) : unit =
        session.Delete(message.AuditId)

// ── RavenDB saga ────────────────────────────────────────────────────────────

type StartDocSaga = { Id: string }
type TouchDocSaga = { DocSagaId: string }
type FinishDocSaga = { DocSagaId: string }

[<AllowNullLiteral>]
type DocSaga() =
    inherit Saga()
    member val Id = "" with get, set
    member val Touches = 0 with get, set

    static member Start(command: StartDocSaga) : DocSaga = DocSaga(Id = command.Id)

    member this.Handle(_: TouchDocSaga) : unit = this.Touches <- this.Touches + 1

    member this.Handle(_: FinishDocSaga) : unit = this.MarkCompleted()
