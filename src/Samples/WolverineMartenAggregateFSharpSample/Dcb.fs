namespace WolverineMartenAggregateFSharpSample

open System
open System.Collections.Generic
open System.Linq
open JasperFx.Events
open JasperFx.Events.Aggregation
open JasperFx.Events.Tags
open Marten.Events.Aggregation
open Wolverine.Persistence.EventSourcing

// GH-6893: Dynamic Consistency Boundary (DCB) handlers written in F#. A rule spanning every event tagged with one
// garage, whatever stream each event is in: a space can only be taken while the garage has one free

/// The tag type. A [<DcbTag>] member of an event tags it with the garage
type GarageId = { Value: Guid }

type GarageOpened = { [<DcbTag>] Garage: GarageId; Spaces: int }
type SpaceTaken = { [<DcbTag>] Garage: GarageId; Driver: string }

// begin-snippet: sample_fsharp_dcb_boundary_model
/// The boundary model the handlers decide on. The JasperFx.Events source generator, which would infer it a boundary
/// aggregate from its [DcbModel] use and write its evolver, is C# only, so F# marks it [<BoundaryAggregate>] and folds
/// the events in a projection that overrides Evolve, registered Live. Registering the projection asks Marten for an
/// identity matching the store's stream identity, so the model carries a Guid Id it never uses: a boundary's events
/// come from many streams
[<BoundaryAggregate>]
[<CLIMutable>]
type GarageSpaces = { Id: Guid; Spaces: int; Taken: int }

type GarageSpacesProjection() =
    inherit SingleStreamProjection<GarageSpaces, Guid>()

    override _.Evolve(snapshot: GarageSpaces, id: Guid, e: IEvent) : GarageSpaces =
        let current = if isNull (box snapshot) then { Id = id; Spaces = 0; Taken = 0 } else snapshot
        match e.Data with
        | :? GarageOpened as opened -> { current with Spaces = opened.Spaces }
        | :? SpaceTaken -> { current with Taken = current.Taken + 1 }
        | _ -> current
// end-snippet

module GarageRules =
    let assertFree (garage: GarageSpaces) (wanted: int) =
        if isNull (box garage) || garage.Taken + wanted > garage.Spaces then
            invalidOp "The garage is full"

    let query (garage: GarageId) =
        EventTagQuery.For(garage).AndEventsOfType<GarageOpened, SpaceTaken>()

type TakeSpace = { Garage: GarageId; Driver: string }

// begin-snippet: sample_fsharp_dcb_handler
/// The boundary's events come from the EventTagQuery Load returns. The one event returned is appended to the boundary
type TakeSpaceHandler =
    static member Load(command: TakeSpace) = GarageRules.query command.Garage

    static member Handle(command: TakeSpace, [<DcbModel>] garage: GarageSpaces) : SpaceTaken =
        GarageRules.assertFree garage 1
        { SpaceTaken.Garage = command.Garage; Driver = command.Driver }
// end-snippet

type TakeSpaces = { Garage: GarageId; Drivers: string[] }

/// Several events returned as a seq<obj>, appended to the boundary together. Name the record type when boxing an event:
/// TakeSpace has the same fields as SpaceTaken, and F# would otherwise infer the type declared last
type TakeSpacesHandler =
    static member Load(command: TakeSpaces) = GarageRules.query command.Garage

    static member Handle(command: TakeSpaces, [<DcbModel>] garage: GarageSpaces) : IEnumerable<obj> =
        GarageRules.assertFree garage command.Drivers.Length
        seq { for driver in command.Drivers -> box { SpaceTaken.Garage = command.Garage; Driver = driver } }

type TakeSpacesInTurn = { Garage: GarageId; Drivers: string[] }

// begin-snippet: sample_fsharp_dcb_async_enumerable
/// Events returned as an IAsyncEnumerable<obj>, each one appended to the boundary as it is read
type TakeSpacesInTurnHandler =
    static member Load(command: TakeSpacesInTurn) = GarageRules.query command.Garage

    static member Handle(command: TakeSpacesInTurn, [<DcbModel>] garage: GarageSpaces) : IAsyncEnumerable<obj> =
        GarageRules.assertFree garage command.Drivers.Length
        AsyncEnumerable.ToAsyncEnumerable(seq { for driver in command.Drivers -> box { SpaceTaken.Garage = command.Garage; Driver = driver } })
// end-snippet

type OpenGarage = { Garage: GarageId; Spaces: int }

/// The boundary itself, IEventBoundary<T>, taken as the [DcbModel] parameter and appended to directly
type OpenGarageHandler =
    static member Load(command: OpenGarage) = GarageRules.query command.Garage

    static member Handle(command: OpenGarage, [<DcbModel>] boundary: IEventBoundary<GarageSpaces>) : unit =
        if not (isNull (box boundary.Aggregate)) && boundary.Aggregate.Spaces > 0 then
            invalidOp "The garage is already open"

        boundary.AppendOne({ GarageOpened.Garage = command.Garage; Spaces = command.Spaces })
