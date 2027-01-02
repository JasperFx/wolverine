using System.Runtime.CompilerServices;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Model;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.Core.FSharpContracts;
using Wolverine.Runtime.Handlers;
using Wolverine.Sqlite;

namespace Wolverine.Core.FSharpTests;

/// <summary>
///     Renders the Phase A handler chain (issue GH-2969) as F#. Builds a minimal in-memory Wolverine
///     host that discovers <see cref="NameHandler" />, compiles its real handler chain (message
///     extraction → simple validation abort → handler call → cascaded message), and emits the adapter
///     as F# via <see cref="GeneratedAssembly.GenerateFSharpCode" /> — the same path
///     <c>WolverineDiagnosticsCommand.GenerateSingleFileCode</c> uses for C#, swapping
///     <c>GenerateCode</c> for <c>GenerateFSharpCode</c>.
/// </summary>
public static class FSharpCodegenSample
{
    /// <summary>Builds the real handler chain for <see cref="CreateName" /> and renders it as F# source.</summary>
    public static string GenerateCode()
    {
        // Apply lightweight codegen mode so the host stands up without transports / persistence and so
        // resolving the code-file collections compiles the handler graph without starting it.
        DynamicCodeBuilder.WithinCodegenCommand = true;
        try
        {
            using var host = Host.CreateDefaultBuilder()
                .UseWolverine(opts =>
                {
                    opts.Discovery.DisableConventionalDiscovery();
                    opts.Discovery.IncludeType<NameHandler>();
                    opts.Discovery.IncludeType<CheckThingHandler>();
                    opts.Discovery.IncludeType<GateHandler>();
                    opts.Discovery.IncludeType<CountingSaga>();
                    opts.Discovery.IncludeType<StockSaga>();
                    opts.Discovery.IncludeType<HistoryRecordingSaga>(); // GH-5665
                    // StartOrHandle: CreateMissingSagaFrame in the saga-missing branch
                    opts.Discovery.IncludeType<TallySaga>();
                    opts.Discovery.IncludeType<TickHandler>();
                    // GH-6323: a generic saga, whose FullName holds a backtick
                    opts.Discovery.IncludeType<GenericCountingSaga<StartGenericCount>>();

                    // GH-6753: documented middleware with no F# rendering before 7.4
                    opts.Discovery.IncludeType<AskForAnswerHandler>();
                    opts.Discovery.IncludeType<VerboseCommandHandler>();
                    opts.Discovery.IncludeType<FilesAttachedHandler>();
                    opts.Discovery.IncludeType<CheckedOperationHandler>();
                    opts.UseResultType<OperationResult>(r => !r.Succeeded, r => r.Value, r => r.Errors);

                    // TickMiddleware has both Before() and Finally() methods. When applied to
                    // the TickHandler chain it triggers TryFinallyWrapperFrame code generation.
                    opts.Policies.AddMiddleware<TickMiddleware>(c => c.MessageType == typeof(Tick));

                    // Inserts ApplyExecutionDiagnosticTagsFrame at the head of every chain.
                    opts.Tracking.HandlerExecutionDiagnosticsEnabled = true;

                    // Inserts RecordMessageCausationFrame after the handler call (a `this.`-qualified
                    // inherited instance call, now resolvable per JasperFx 2.2.4 / jasperfx#393).
                    opts.Tracking.EnableMessageCausationTracking = true;
                })
                .Build();

            // Force HandlerGraph.Compile() to run *without starting the host* (no Roslyn, no
            // transport/persistence connections) — exactly as the describe-handlers command does.
            _ = host.Services.GetServices<ICodeFileCollection>().ToArray();

            var handlerGraph = host.Services.GetRequiredService<HandlerGraph>();
            var serviceVariableSource = host.Services.GetService<IServiceVariableSource>();
            var generatedAssembly = handlerGraph.StartAssembly(handlerGraph.Rules);

            // Render every handler chain defined in the contracts assembly into one Generated.fs so the
            // compile gate exercises the whole Phase A frame set (validation, requirement-result, the
            // HandlerContinuation gate, OTel/audit tags, cascading) in one build.
            var contractsAssembly = typeof(CreateName).Assembly;
            // A Fault<T> chain (GH-5556: a saga's Compensate methods) has a Wolverine message type, so it is
            // matched by its contracts-assembly type argument.
            var chains = handlerGraph.AllChains()
                .Where(c => c.MessageType.Assembly == contractsAssembly ||
                            (c.MessageType.IsGenericType &&
                             c.MessageType.GetGenericArguments().Any(a => a.Assembly == contractsAssembly)))
                .OrderBy(c => c.MessageType.Name)
                .ThenBy(c => c.MessageType.ToString())
                .ToArray();

            if (chains.Length == 0)
            {
                throw new InvalidOperationException("No handler chains were built for the contracts assembly.");
            }

            foreach (var chain in chains)
            {
                ((ICodeFile)chain).AssembleTypes(generatedAssembly);
            }

            return generatedAssembly.GenerateFSharpCode(serviceVariableSource);
        }
        finally
        {
            DynamicCodeBuilder.WithinCodegenCommand = false;
        }
    }

    /// <summary>
    ///     GH-6753. Renders the sagas kept in the lightweight saga tables of a relational message store. SQLite
    ///     stands in for every relational store: it needs no server, and the saga frames are the same on
    ///     PostgreSQL, SQL Server, MySQL and Oracle apart from the store's own schema type. The lightweight
    ///     provider claims every saga, so these render from a host of their own.
    /// </summary>
    public static string GenerateLightweightSagaCode()
    {
        DynamicCodeBuilder.WithinCodegenCommand = true;
        try
        {
            using var host = Host.CreateDefaultBuilder()
                .UseWolverine(opts =>
                {
                    opts.PersistMessagesWithSqlite("Data Source=fsharp-lightweight-sagas.db");

                    opts.Discovery.DisableConventionalDiscovery();
                    opts.Discovery.IncludeType<LightweightOrderSaga>();
                    opts.Discovery.IncludeType<LightweightResequencer>();
                })
                .Build();

            _ = host.Services.GetServices<ICodeFileCollection>().ToArray();

            var handlerGraph = host.Services.GetRequiredService<HandlerGraph>();
            var generatedAssembly = handlerGraph.StartAssembly(handlerGraph.Rules);

            var messageTypes = new[]
            {
                typeof(StartLightweightOrder), typeof(PackLightweightOrder), typeof(ShipLightweightOrder),
                typeof(StartLightweightResequencer), typeof(LightweightStep)
            };

            foreach (var messageType in messageTypes)
            {
                var chain = handlerGraph.ChainFor(messageType)
                            ?? throw new InvalidOperationException($"No handler chain was built for {messageType.Name}.");
                ((ICodeFile)chain).AssembleTypes(generatedAssembly);
            }

            return generatedAssembly.GenerateFSharpCode(host.Services.GetService<IServiceVariableSource>());
        }
        finally
        {
            DynamicCodeBuilder.WithinCodegenCommand = false;
        }
    }

    public static string LightweightSagaGeneratedFilePath([CallerFilePath] string thisFile = "")
    {
        var testProjectDir = Path.GetDirectoryName(thisFile)!;
        var srcTestingDir = Path.GetDirectoryName(testProjectDir)!;
        return Path.Combine(srcTestingDir, "Wolverine.Core.FSharpFixture", "LightweightSagas.fs");
    }

    /// <summary>
    ///     The checked-in fixture's <c>Generated.fs</c>, located relative to this source file so it
    ///     resolves regardless of the test runner's working directory or bin layout.
    /// </summary>
    public static string DefaultGeneratedFilePath([CallerFilePath] string thisFile = "")
    {
        var testProjectDir = Path.GetDirectoryName(thisFile)!;
        var srcTestingDir = Path.GetDirectoryName(testProjectDir)!;
        return Path.Combine(srcTestingDir, "Wolverine.Core.FSharpFixture", "Generated.fs");
    }

    public static string FixtureProjectPath([CallerFilePath] string thisFile = "")
    {
        var testProjectDir = Path.GetDirectoryName(thisFile)!;
        var srcTestingDir = Path.GetDirectoryName(testProjectDir)!;
        return Path.Combine(srcTestingDir, "Wolverine.Core.FSharpFixture", "Wolverine.Core.FSharpFixture.fsproj");
    }
}
