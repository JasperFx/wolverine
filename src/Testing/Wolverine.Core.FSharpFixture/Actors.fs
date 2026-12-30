namespace Wolverine.Core.FSharpFixture.Actors

open System
open System.Collections.Concurrent
open System.Threading
open System.Threading.Tasks
open Wolverine
open Wolverine.Actors

// GH-7093: F# actors with the lifecycle methods of GH-6957, OnActivated and OnPassivating. The actor compile gate
// (Wolverine.Core.FSharpTests) renders their handlers and the code that calls their lifecycle methods to F# into
// ActorsGenerated.fs, builds this project, and runs them on that F# under TypeLoadMode.Static

/// What the lamps' and buzzers' lifecycle methods and handlers did, in order. A service, so the generated code has
/// something to inject
type HouseLog() =
    let entries = ConcurrentQueue<string>()
    member _.Note(what: string) = entries.Enqueue what
    member _.Entries = entries.ToArray()

type InstallLamp = { Id: Guid }
type SwitchLamp = { Id: Guid }

/// Asynchronous lifecycle methods that take services and a cancellation token
[<Actor("fsharp-lamp")>]
type LampActor() =
    inherit Actor()

    // Not saved: OnActivated puts it in each time the lamp comes into memory
    let mutable bulb: string = null

    member val Id = Guid.Empty with get, set
    member val Switched = 0 with get, set

    static member Start(command: InstallLamp) : LampActor = LampActor(Id = command.Id)

    member this.OnActivatedAsync(log: HouseLog, cancellation: CancellationToken) : Task =
        task {
            do! Task.Delay(1, cancellation)
            bulb <- "a bulb"
            log.Note "lamp activated"
        }

    member this.OnPassivatingAsync(log: HouseLog) : Task =
        log.Note "lamp passivating"
        Task.CompletedTask

    member this.Handle(_command: SwitchLamp, log: HouseLog) : unit =
        this.Switched <- this.Switched + 1
        let found = if isNull bulb then "nothing" else bulb
        log.Note $"lamp switched {this.Switched} with {found}"

type InstallBuzzer = { Id: Guid }
type PressBuzzer = { Id: Guid }

/// Synchronous lifecycle methods
[<Actor("fsharp-buzzer")>]
type BuzzerActor() =
    inherit Actor()

    let mutable tone: string = null

    member val Id = Guid.Empty with get, set
    member val Pressed = 0 with get, set

    static member Start(command: InstallBuzzer) : BuzzerActor = BuzzerActor(Id = command.Id)

    member this.OnActivated(log: HouseLog) : unit =
        tone <- "a tone"
        log.Note "buzzer activated"

    member this.OnPassivating(log: HouseLog) : unit = log.Note "buzzer passivating"

    member this.Handle(_command: PressBuzzer, log: HouseLog) : unit =
        this.Pressed <- this.Pressed + 1
        let found = if isNull tone then "nothing" else tone
        log.Note $"buzzer pressed {this.Pressed} with {found}"
