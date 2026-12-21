module WolverineBehaviouralFSharpHttpApp.Program

open System.Reflection
open JasperFx
open Microsoft.AspNetCore.Builder
open Microsoft.Extensions.DependencyInjection
open Wolverine
open Wolverine.Http

/// Shared by the generation step and the behavioural test, so both see the same chains and generated type names
let configure (opts: WolverineOptions) =
    opts.ApplicationAssembly <- typeof<GateEndpoint>.Assembly
    opts.Discovery.DisableConventionalDiscovery() |> ignore

/// Answers the JasperFx CLI too: `dotnet run -- codegen write --language fsharp` writes Internal/Generated
[<EntryPoint>]
let main args =
    let builder = WebApplication.CreateBuilder(args)
    builder.Host.UseWolverine(fun opts -> configure opts) |> ignore
    builder.Services.AddWolverineHttp() |> ignore
    let app = builder.Build()
    app.MapWolverineEndpoints()
    app.RunJasperFxCommands(args).GetAwaiter().GetResult()
