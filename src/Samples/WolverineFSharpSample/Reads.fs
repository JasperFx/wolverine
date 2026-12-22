namespace WolverineFSharpSample

open System
open System.Collections.Generic
open System.Linq
open Wolverine.Attributes
open Wolverine.EntityFrameworkCore
open Wolverine.Persistence

// GH-6753: the EF Core reads and side effects Wolverine's persistence documentation shows, written in F#. The
// F# compile gate (src/Testing/Wolverine.EfCore.FSharpTests) renders each chain to F# and builds it.

type CountItems = { Tag: string }

/// [All], [FirstOrDefault] and [Queryable] against an EF Core DbContext
type CountItemsHandler =
    [<Transactional>]
    static member Handle(command: CountItems, [<All>] items: IReadOnlyList<Item>,
                         [<FirstOrDefault>] first: Item, [<Queryable>] queryable: IQueryable<Item>) : unit =
        ignore command
        ignore items
        ignore first
        ignore queryable

type RenameShelf = { ShelfId: Guid; Name: string }

/// [FromEfCore] asking for a no-tracking load with an Include, which queries Set<T>() instead of calling FindAsync
type RenameShelfHandler =
    [<Transactional>]
    static member Handle(command: RenameShelf, [<FromEfCore("ShelfId", AsNoTracking = true, Include = "Items")>] shelf: Shelf) : unit =
        ignore command
        ignore shelf

type PurgeItems = { Name: string }

/// An EfCoreOp side effect returned from the handler
type PurgeItemsHandler =
    static member Handle(command: PurgeItems) : EfCoreOp =
        EfCoreOps.ExecuteDelete<Item>(fun item -> item.Name = command.Name) :> EfCoreOp

// begin-snippet: sample_fsharp_efcore_query_plans
/// A query plan for one item
type ItemNamed(name: string) =
    inherit QueryPlan<ItemsDbContext, Item>()
    override this.Query(db: ItemsDbContext) = db.Items.Where(fun item -> item.Name = name)

/// A query plan for a list of items
type ItemsNamed(name: string) =
    inherit QueryListPlan<ItemsDbContext, Item>()
    override this.Query(db: ItemsDbContext) = db.Items.Where(fun item -> item.Name = name)

type CompareItems = { First: string; Second: string }

/// Two batch-capable query plans returned from a Load method, which Wolverine runs in one batched query
type CompareItemsHandler =
    static member Load(command: CompareItems) = ItemNamed(command.First), ItemsNamed(command.Second)

    [<Transactional>]
    static member Handle(command: CompareItems, first: Item, second: IReadOnlyList<Item>) : unit =
        ignore command
        ignore first
        ignore second
// end-snippet

type LookupItem = { Name: string }

/// One query plan returned from a Load method, which Wolverine runs on its own
type LookupItemHandler =
    static member Load(command: LookupItem) = ItemNamed(command.Name)

    [<Transactional>]
    static member Handle(command: LookupItem, item: Item) : unit =
        ignore command
        ignore item

type AddTenantItem = { Name: string }

/// A transactional handler on a DbContext whose database Wolverine picks per tenant. The F# compile gate renders
/// it under AddDbContextWithWolverineManagedMultiTenancy, where the transaction is begun and committed by the
/// tenanted frames
type AddTenantItemHandler =
    [<Transactional>]
    static member Handle(command: AddTenantItem, db: ItemsDbContext) : unit =
        db.Items.Add({ Id = Guid.NewGuid(); Name = command.Name }) |> ignore
