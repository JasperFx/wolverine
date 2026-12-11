namespace WolverineMartenFSharpSample

open System
open System.Collections.Generic
open Marten
open Wolverine
open Wolverine.Attributes
open Wolverine.Persistence

// GH-6414: [Deduplicated] handlers written in F#. The F# compile gate (src/Testing/Wolverine.Marten.FSharpTests)
// renders these chains to F# and builds them.

/// Claimed inside the Marten transaction, with its own window
type ReserveSeat = { RequestId: string; Seat: string }

/// Claimed inside the Marten transaction; the claim check shares a batched query with an [<All>] read
type ReserveSeatBesideSuppliers = { RequestId: string; Seat: string }

/// No session, so no transaction for the claim to ride: claimed up front and released if the handler fails
type LogVisit = { RequestId: string }

/// The id comes from the envelope, as a publisher's DeliveryOptions.DeduplicationId sets it
type LogVisitFromEnvelope = { Page: string }

// begin-snippet: sample_fsharp_deduplicated_handler
type ReserveSeatHandler =
    [<Deduplicated(ValueSource.InputMember, "RequestId", WindowInSeconds = 600)>]
    static member Handle(command: ReserveSeat, session: IDocumentSession) : unit =
        session.Store<Product>({ Product.Id = Guid.NewGuid(); Name = command.Seat })
// end-snippet

type ReserveSeatBesideSuppliersHandler =
    [<Deduplicated(ValueSource.InputMember, "RequestId")>]
    static member Handle(command: ReserveSeatBesideSuppliers, session: IDocumentSession,
                         [<All>] suppliers: IReadOnlyList<Supplier>) : unit =
        ignore suppliers
        session.Store<Product>({ Product.Id = Guid.NewGuid(); Name = command.Seat })

type LogVisitHandler =
    [<Deduplicated(ValueSource.InputMember, "RequestId", Required = false)>]
    static member Handle(_command: LogVisit) : unit = ()

type LogVisitFromEnvelopeHandler =
    [<Deduplicated>]
    static member Handle(_command: LogVisitFromEnvelope) : unit = ()

/// A second handler of the same message, so each chain scopes the envelope's id to itself
type CountVisitFromEnvelopeHandler =
    [<Deduplicated>]
    static member Handle(_command: LogVisitFromEnvelope) : unit = ()
