namespace WolverineMartenFSharpSample

open System
open Marten
open Wolverine.Attributes
open Wolverine.Persistence
open Wolverine.Persistence.Requirements

/// A Marten document transactional message handler written in F#. [<Transactional>] + the command +
/// an injected IDocumentSession: store a document and return an event that Wolverine sends as a
/// cascading message. Wolverine's Marten middleware opens the outbox-enrolled session and saves
/// changes around this call — both of which the F# codegen now emits.
// begin-snippet: sample_fsharp_marten_document_handler
type CreateProductHandler =
    [<Transactional>]
    static member Handle(command: CreateProductCommand, session: IDocumentSession) : ProductCreated =
        let product = { Id = Guid.NewGuid(); Name = command.Name }
        session.Store<Product>(product)
        { Id = product.Id }
// end-snippet

/// Renames a Product, but only one that exists. F# cannot apply a generic attribute, so this is the
/// non-generic [DocumentExists] that takes the document type as an argument (GH-6753).
// begin-snippet: sample_fsharp_document_exists
type RenameProductHandler =
    [<DocumentExists(typeof<Product>)>]
    static member Handle(command: RenameProductCommand, session: IDocumentSession) : unit =
        session.Store<Product>({ Id = command.ProductId; Name = command.Name })
// end-snippet

/// GH-6753. A unit of work: several storage actions on one document type, applied to the Marten session in turn
// begin-snippet: sample_fsharp_unit_of_work
type ImportProductsHandler =
    static member Handle(command: ImportProducts) : UnitOfWork<Product> =
        let work = UnitOfWork<Product>()
        for name in command.Names do
            work.Insert({ Id = Guid.NewGuid(); Name = name }) |> ignore
        work
// end-snippet
