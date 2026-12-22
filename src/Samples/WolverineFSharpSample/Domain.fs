namespace WolverineFSharpSample

open System
open Microsoft.EntityFrameworkCore

/// The EF Core entity persisted by the sample.
[<CLIMutable>]
type Item = { Id: Guid; Name: string }

/// GH-6753: an entity with a navigation, for the [FromEfCore(Include = ...)] sample
[<CLIMutable>]
type Shelf = { Id: Guid; Name: string; Items: System.Collections.Generic.List<Item> }

/// The command handled by CreateItemHandler.
type CreateItemCommand = { Name: string }

/// The event cascaded out after the item is created.
type ItemCreated = { Id: Guid }

// begin-snippet: sample_fsharp_efcore_item_store
/// GH-6893: an abstraction the DbContext implements, registered with WithDbContextAbstraction, so a handler can take
/// it in place of the DbContext and still get Wolverine's EF Core transaction
type IItemStore =
    abstract AddItem: item: Item -> unit
// end-snippet

/// The sample's EF Core DbContext. Wolverine's EF Core integration enrolls this in its
/// transactional outbox; the generated handler adapter constructs/commits an EfCoreEnvelopeTransaction
/// around it.
type ItemsDbContext(options: DbContextOptions<ItemsDbContext>) =
    inherit DbContext(options)

    [<DefaultValue>]
    val mutable private items: DbSet<Item>

    member this.Items
        with get () = this.items
        and set v = this.items <- v

    [<DefaultValue>]
    val mutable private shelves: DbSet<Shelf>

    member this.Shelves
        with get () = this.shelves
        and set v = this.shelves <- v

    interface IItemStore with
        member this.AddItem(item: Item) = this.Items.Add(item) |> ignore
