module WolverineMartenAggregateFSharpSample.Program

open System
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.DependencyInjection
open Marten
open Marten.Events.Projections
open JasperFx.Events.Projections
open JasperFx.Resources
open Wolverine
open Wolverine.Marten
open WolverineMartenAggregateFSharpSample

[<Literal>]
let connectionString =
    "Host=localhost;Port=5433;Database=postgres;Username=postgres;password=postgres"

[<EntryPoint>]
let main args =
    let host =
        Host
            .CreateDefaultBuilder(args)
            .UseWolverine(fun opts ->
                opts.Services
                    .AddMarten(fun (m: StoreOptions) ->
                        m.Connection(connectionString)
                        m.DatabaseSchemaName <- "wolverine_fsharp_aggregate"
                        // Inline single-stream projection so FetchForWriting can rebuild the Counter.
                        m.Projections.Add(CounterProjection(), ProjectionLifecycle.Inline)
                        // GH-6842: the F# event-sourced saga's own projection, which replaces Wolverine's snapshot
                        m.Projections.Add(ReturnRequestProjection(), ProjectionLifecycle.Inline))
                    .IntegrateWithWolverine()
                |> ignore

                opts.Policies.AutoApplyTransactions() |> ignore
                opts.Discovery.IncludeType<IncrementHandler>() |> ignore
                opts.Discovery.IncludeType<ReturnRequest>() |> ignore
                opts.UseRuntimeCompilation() |> ignore)
            .UseResourceSetupOnStartup()
            .Build()

    host.Start()

    // Seed a Counter stream so the aggregate handler has something to load + append to.
    let counterId = Guid.NewGuid()

    (use scope = host.Services.CreateScope()
     let store = scope.ServiceProvider.GetRequiredService<IDocumentStore>()
     use session = store.LightweightSession()
     session.Events.StartStream<Counter>(counterId, [| box ({ Id = counterId }: CounterStarted) |]) |> ignore
     session.SaveChangesAsync().GetAwaiter().GetResult())

    // Demonstrate the F# Marten aggregate handler end-to-end (dynamic codegen): load the stream,
    // run Handle, append the returned Incremented event.
    let bus = host.MessageBus()
    bus.InvokeAsync({ CounterId = counterId; By = 5 }).GetAwaiter().GetResult()
    printfn "Incremented the Counter through the F# Wolverine + Marten aggregate handler."

    // GH-6842: start the F# event-sourced saga, move it along, and complete it
    let returnId = Guid.NewGuid()
    bus.InvokeAsync({ RequestReturn.Id = returnId; Amount = 42m }).GetAwaiter().GetResult()
    bus.InvokeAsync({ ReceiveReturnedItems.Id = returnId }).GetAwaiter().GetResult()
    bus.InvokeAsync({ CloseReturn.Id = returnId }).GetAwaiter().GetResult()
    printfn "Ran the F# event-sourced ReturnRequest saga to completion."

    host.StopAsync().GetAwaiter().GetResult()
    0
