namespace WolverineMartenFSharpSample

open System
open System.Collections.Generic
open System.Linq
open Marten
open Wolverine
open Wolverine.Marten
open Wolverine.Marten.Requirements
open Wolverine.Persistence

// GH-6411: the reads that had no F# rendering, each alone and in a batched query with another read. The F# compile
// gate (src/Testing/Wolverine.Marten.FSharpTests) renders these chains to F# and builds them.

/// A second document, so two reads of different documents can share a batch
[<CLIMutable>]
type Supplier = { Id: Guid; Name: string }

/// A Marten query plan written in F#. QueryListPlan is an IQueryPlan and an IBatchQueryPlan, so it can batch.
type AllProductsPlan() =
    inherit QueryListPlan<Product>()
    override _.Query(session: IQuerySession) = session.Query<Product>() :> IQueryable<Product>

/// A plan with a settable property, which [<FromQuerySpecification>] fills from the message
type ProductsNamedPlan() =
    inherit QueryListPlan<Product>()
    member val Name = "" with get, set

    override this.Query(session: IQuerySession) =
        let name = this.Name
        session.Query<Product>().Where(fun p -> p.Name = name)

type CountProducts = { Marker: int }
type CountCatalog = { Marker: int }
type ListAllProducts = { Marker: int }
type ListProductsAndSuppliers = { Marker: int }
type FindProductsNamed = { Name: string }
type RequireProduct = { ProductId: Guid }
type RequireProductBesideSuppliers = { ProductId: Guid }
type RequireProductsBesideSuppliers = { ProductId: Guid; SupplierId: Guid }

/// [<All>] alone, then beside a second [<All>]
type CountProductsHandler =
    static member Handle(_command: CountProducts, [<All>] products: IReadOnlyList<Product>) : unit =
        ignore products

// begin-snippet: sample_fsharp_batched_all_reads
type CountCatalogHandler =
    static member Handle(_command: CountCatalog, [<All>] products: IReadOnlyList<Product>,
                         [<All>] suppliers: IReadOnlyList<Supplier>) : unit =
        ignore products
        ignore suppliers
// end-snippet

/// A query plan returned from Load, alone and beside an [<All>]
type ListAllProductsHandler =
    static member Load(_command: ListAllProducts) : AllProductsPlan = AllProductsPlan()

    static member Handle(_command: ListAllProducts, products: IReadOnlyList<Product>) : unit =
        ignore products

type ListProductsAndSuppliersHandler =
    static member Load(_command: ListProductsAndSuppliers) : AllProductsPlan = AllProductsPlan()

    static member Handle(_command: ListProductsAndSuppliers, products: IReadOnlyList<Product>,
                         [<All>] suppliers: IReadOnlyList<Supplier>) : unit =
        ignore products
        ignore suppliers

/// A query plan constructed from the message by [<FromQuerySpecification>]
type FindProductsNamedHandler =
    static member Handle(_command: FindProductsNamed,
                         [<FromQuerySpecification(typeof<ProductsNamedPlan>)>] products: IReadOnlyList<Product>) : unit =
        ignore products

/// A data requirement alone, beside an [<All>], and several of them beside an [<All>]
type RequireProductHandler =
    static member Before(command: RequireProduct) : IMartenDataRequirement =
        MartenOps.Document<Product>().MustExist(command.ProductId)

    static member Handle(_command: RequireProduct) : unit = ()

type RequireProductBesideSuppliersHandler =
    static member Before(command: RequireProductBesideSuppliers) : IMartenDataRequirement =
        MartenOps.Document<Product>().MustExist(command.ProductId)

    static member Handle(_command: RequireProductBesideSuppliers, [<All>] suppliers: IReadOnlyList<Supplier>) : unit =
        ignore suppliers

type RequireProductsBesideSuppliersHandler =
    static member Before(command: RequireProductsBesideSuppliers) : IEnumerable<IMartenDataRequirement> =
        [ MartenOps.Document<Product>().MustExist(command.ProductId)
          MartenOps.Document<Supplier>().MustNotExist(command.SupplierId) ]
        :> IEnumerable<IMartenDataRequirement>

    static member Handle(_command: RequireProductsBesideSuppliers, [<All>] suppliers: IReadOnlyList<Supplier>) : unit =
        ignore suppliers

type ShowProduct = { ProductId: Guid }
type ShowProductOrFail = { ProductId: Guid }

/// GH-6438: [<Entity>] is required by default, so a missing product stops the handler before it runs
type ShowProductHandler =
    static member Handle(_command: ShowProduct, [<Entity>] product: Product) : unit =
        ignore product

/// GH-6438: the same load, throwing RequiredDataMissingException when the product is missing
type ShowProductOrFailHandler =
    static member Handle(_command: ShowProductOrFail, [<Entity(OnMissing = OnMissing.ThrowException)>] product: Product) : unit =
        ignore product

type StartShipment = { ShipmentSagaId: Guid }
type ShipShipment = { ShipmentSagaId: Guid }

/// The saga's load beside an [<All>] read. The saga is loaded inside the saga workflow, outside the batch
type AuditShipment = { ShipmentSagaId: Guid }

/// A saga kept as a Marten document. It implements IRevisioned over Saga's own Version, so Wolverine updates it at the
/// revision after the one it was loaded with.
type ShipmentSaga() =
    inherit Saga()
    member val Id = Guid.Empty with get, set
    member val Shipped = false with get, set

    static member Start(command: StartShipment) : ShipmentSaga = ShipmentSaga(Id = command.ShipmentSagaId)

    member this.Handle(_command: ShipShipment) : unit =
        this.Shipped <- true
        this.MarkCompleted()

    member this.Handle(_command: AuditShipment, [<All>] suppliers: IReadOnlyList<Supplier>) : unit =
        ignore suppliers

    interface JasperFx.IRevisioned with
        member this.Version
            with get () = (this :> Saga).Version
            and set value = (this :> Saga).Version <- value

// GH-6753: the rest of the reads the persistence docs show: the raw IQueryable, and the event store's write API

type BrowseProducts = { Prefix: string }

/// [Queryable] hands the handler Marten's raw IQueryable
type BrowseProductsHandler =
    static member Handle(command: BrowseProducts, [<Queryable>] products: IQueryable<Product>) : unit =
        ignore (products.Where(fun p -> p.Name.StartsWith(command.Prefix)))

type ProductNoted = { Note: string }

type NoteProduct = { ProductId: Guid; Note: string }

/// IEventStoreOperations injected into the handler
type NoteProductHandler =
    [<Wolverine.Attributes.Transactional>]
    static member Handle(command: NoteProduct, events: Marten.Events.IEventStoreOperations) : unit =
        events.Append(command.ProductId, [| box { Note = command.Note } |]) |> ignore

/// GH-6887: a supplier that was soft deleted counts as missing
type ShowLiveSupplier = { SupplierId: Guid }

/// Records the suppliers ShowLiveSupplierHandler saw, for the sample's test to read
module LiveSuppliers =
    let seen = System.Collections.Concurrent.ConcurrentQueue<Guid>()

type ShowLiveSupplierHandler =
    /// Marten still loads a soft deleted document. MaybeSoftDeleted = false has Wolverine null it out, so the
    /// required load stops the handler
    static member Handle(_command: ShowLiveSupplier, [<Entity(MaybeSoftDeleted = false)>] supplier: Supplier) : unit =
        LiveSuppliers.seen.Enqueue supplier.Id
