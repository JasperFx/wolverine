namespace WolverineFSharpSample

open System
open Wolverine
open Wolverine.Attributes

/// An EF Core transactional message handler written in F#. Mirrors the C# EFCoreSample handler:
/// [<Transactional>], the command + injected DbContext, add an entity, and return an event that
/// Wolverine sends as a cascading message. Wolverine's EF Core middleware wraps this in the outbox
/// transaction (enroll -> SaveChanges -> commit), all of which the F# codegen now emits.
// begin-snippet: sample_fsharp_efcore_handler
type CreateItemHandler =
    [<Transactional>]
    static member Handle(command: CreateItemCommand, db: ItemsDbContext) : ItemCreated =
        let item = { Id = Guid.NewGuid(); Name = command.Name }
        db.Items.Add(item) |> ignore
        { Id = item.Id }
// end-snippet

/// GH-6414: the command for a [Deduplicated] EF Core handler
type CreateItemOnceCommand = { RequestId: string; Name: string }

/// GH-6414: a [Deduplicated] EF Core handler, whose claim rides the EF Core transaction. The F# compile gate
/// (src/Testing/Wolverine.EfCore.FSharpTests) renders it to F# and builds it.
type CreateItemOnceHandler =
    [<Transactional>]
    [<Deduplicated(ValueSource.InputMember, "RequestId", WindowInSeconds = 600)>]
    static member Handle(command: CreateItemOnceCommand, db: ItemsDbContext) : unit =
        db.Items.Add({ Id = Guid.NewGuid(); Name = command.Name }) |> ignore

/// GH-6893: the command for a handler taking the DbContext through an abstraction
type StoreItemCommand = { Name: string }

// begin-snippet: sample_fsharp_efcore_dbcontext_abstraction
/// GH-6893: a transactional handler taking IItemStore, which ItemsDbContext implements. Wolverine resolves the
/// abstraction, casts it to the DbContext, and runs the EF Core transaction around that
type StoreItemHandler =
    [<Transactional>]
    static member Handle(command: StoreItemCommand, store: IItemStore) : unit =
        store.AddItem({ Id = Guid.NewGuid(); Name = command.Name })
// end-snippet
