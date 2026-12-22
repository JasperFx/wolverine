module WolverineBehaviouralFSharpHttpApp.Program

open System
open System.Reflection
open JasperFx
open Microsoft.AspNetCore.Builder
open Microsoft.Extensions.DependencyInjection
open ProtoBuf.Grpc.Server
open Wolverine
open Wolverine.Grpc
open Wolverine.Http

/// Shared by the generation step and the behavioural test, so both see the same chains and generated type names
let configure (opts: WolverineOptions) =
    opts.ApplicationAssembly <- typeof<GateEndpoint>.Assembly
    opts.Discovery.DisableConventionalDiscovery() |> ignore

    // GH-6887: message handlers returning or taking an IAsyncEnumerable<T>
    opts.Discovery.IncludeType<CountToHandler>() |> ignore
    opts.Discovery.IncludeType<StartCountdownHandler>() |> ignore
    opts.Discovery.IncludeType<ReadingSummaryHandler>() |> ignore
    opts.Discovery.IncludeType<CountdownTickHandler>() |> ignore

    // GH-6887: the handlers behind the F# code-first gRPC service
    opts.Discovery.IncludeType<GreetHandler>() |> ignore
    opts.Discovery.IncludeType<GreetManyHandler>() |> ignore
    opts.Discovery.IncludeType<CollectGreetingsHandler>() |> ignore
    opts.Discovery.IncludeType<WhoAmIHandler>() |> ignore
    opts.Discovery.IncludeType<ReserveSeatHandler>() |> ignore

    // GH-6895: the handlers behind the F# proto-first services
    opts.Discovery.IncludeType<CheckStockHandler>() |> ignore
    opts.Discovery.IncludeType<WatchStockHandler>() |> ignore
    opts.Discovery.IncludeType<CountItemsHandler>() |> ignore
    opts.Discovery.IncludeType<ExchangeHandler>() |> ignore
    opts.Discovery.IncludeType<PostEntryHandler>() |> ignore

    // GH-6893: a batched handler taking IBatchContext, and a MassTransit-style consumer
    opts.BatchMessagesOf<Tally>(fun batching ->
        batching.BatchSize <- 10
        batching.TriggerTime <- TimeSpan.FromMilliseconds 250.0)
    |> ignore
    opts.Discovery.IncludeType<TallyBatchHandler>() |> ignore
    opts.Discovery.IncludeType<PlaceOrderConsumer>() |> ignore
    opts.Discovery.IncludeType<OrderPlacedHandler>() |> ignore

/// The services the app's HTTP endpoints and gRPC service need
let addServices (services: IServiceCollection) =
    services.AddWolverineHttp() |> ignore
    // GH-6893: resolved from HttpContext.RequestServices, see mapEndpoints
    services.AddScoped<IRequestGreeting, RequestGreeting>() |> ignore
    services.AddCodeFirstGrpc() |> ignore
    // GH-6893: the gRPC services detect the tenant from the x-tenant metadata header
    services.AddWolverineGrpc(fun grpc -> grpc.TenantId.IsRequestHeaderValue("x-tenant")) |> ignore
    // GH-6893: the deduplicator behind the [Deduplicated] gRPC call
    services.AddSingleton<Wolverine.Persistence.IMessageDeduplicator, InMemoryDeduplicator>() |> ignore

/// Maps the HTTP endpoints and the gRPC services
let mapEndpoints (app: WebApplication) =
    app.MapWolverineEndpoints(fun opts -> opts.SourceServiceFromHttpContext<IRequestGreeting>())
    app.MapWolverineGrpcServices() |> ignore

/// Answers the JasperFx CLI too: `dotnet run -- codegen write --language fsharp` writes Internal/Generated
[<EntryPoint>]
let main args =
    let builder = WebApplication.CreateBuilder(args)
    builder.Host.UseWolverine(fun opts -> configure opts) |> ignore
    addServices builder.Services
    let app = builder.Build()
    mapEndpoints app
    app.RunJasperFxCommands(args).GetAwaiter().GetResult()
