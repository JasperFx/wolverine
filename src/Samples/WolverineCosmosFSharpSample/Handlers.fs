namespace WolverineCosmosFSharpSample

open Wolverine.Attributes
open Wolverine.CosmosDb

/// A message handler written in F# that combines two middleware surfaces:
///  * FluentValidation — the CreateThingValidator runs before this method (validation middleware).
///  * CosmosDB persistence — [<Transactional>] enlists the CosmosDB outbox, and the returned
///    ICosmosDbOp side effect (CosmosDbOps.Store) is applied within that transaction.
// begin-snippet: sample_fsharp_cosmos_handler
type CreateThingHandler =
    [<Transactional>]
    static member Handle(command: CreateThing) : ICosmosDbOp =
        CosmosDbOps.Store<Thing>({ id = command.Id; Name = command.Name })
// end-snippet

/// GH-6753: the command for a handler reading CosmosDB's raw IQueryable
type BrowseThings = { Prefix: string }

/// GH-6753: [Queryable] hands the handler the container's raw IQueryable, shared by every document type
type BrowseThingsHandler =
    static member Handle(command: BrowseThings, [<Wolverine.Persistence.Queryable>] things: System.Linq.IQueryable<Thing>) : unit =
        ignore command
        ignore things
