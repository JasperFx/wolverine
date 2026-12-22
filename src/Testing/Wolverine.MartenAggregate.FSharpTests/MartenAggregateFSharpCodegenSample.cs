using System.Runtime.CompilerServices;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Model;
using JasperFx.Events.Projections;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using JasperFx;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.Persistence.EventSourcing;
using Wolverine.Marten;
using Wolverine.Runtime.Handlers;
using WolverineMartenAggregateFSharpSample;

namespace Wolverine.MartenAggregate.FSharpTests;

/// <summary>
///     Renders the sample's Marten event-sourced aggregate handler chain (issue GH-2969) as F#. Builds
///     a minimal host that discovers <see cref="IncrementHandler" /> with Marten integration + the
///     Counter projection + auto-applied transactions, compiles the handler graph without starting it
///     (no DB connection, no Roslyn), and emits the adapter as F# via
///     <see cref="GeneratedAssembly.GenerateFSharpCode" /> — exercising the aggregate frames
///     (FetchForWriting load, missing-aggregate guard, otel tagging, RegisterEvents, SaveChanges).
/// </summary>
public static class MartenAggregateFSharpCodegenSample
{
    private const string ConnectionString =
        "Host=localhost;Port=5433;Database=postgres;Username=postgres;password=postgres";

    /// <summary>
    ///     The stream id load, then every natural key load: at a version, exclusive, and from a key that can be
    ///     null, for a write and for a read. Then two handlers with two reads each, which share a batched query.
    /// </summary>
    private static readonly Type[] MessageTypes =
    [
        typeof(IncrementCounter),
        typeof(DepositByCode),
        typeof(DepositExclusively),
        typeof(DepositByOptionalCode),
        typeof(AuditLedger),
        typeof(AuditLedgerByOptionalCode),

        // GH-6404: two batchable reads in one handler, rendered as one F# batched query
        typeof(DepositAndReadCounter),
        typeof(AuditLedgerAndCounter),

        // GH-6411: an aggregate load beside an [All] read
        typeof(DepositBesideEveryLedger),

        // GH-6842: an F# event-sourced saga, started, moved along and completed
        typeof(RequestReturn),
        typeof(ReceiveReturnedItems),
        typeof(CloseReturn),

        // The undo reply chain every compensating saga gets, which an F# application pre-generates too
        typeof(Wolverine.Persistence.Sagas.UndoReply<ReturnRequest>),

        // GH-6887: an aggregate handler returning its events as an IAsyncEnumerable<obj>
        typeof(IncrementInSteps),

        // GH-6893: DCB handlers deciding on a boundary model, returning one event, a seq<obj> and an
        // IAsyncEnumerable<obj>, and taking IEventBoundary<T> itself
        typeof(OpenGarage),
        typeof(TakeSpace),
        typeof(TakeSpaces),
        typeof(TakeSpacesInTurn),

        // GH-6887: the aggregate handler behind an F# projection that overrides RaiseSideEffects, and the handler for
        // the message the projection publishes
        typeof(AddToTally),
        typeof(TallyReachedTen)
    ];

    /// <summary>
    ///     GH-6887. The configuration shared by the code generation and by the sample run on that pre-generated F#
    ///     (<see cref="fsharp_sample_runs_on_pre_generated_code" />), so both build the same chains under the same type
    ///     names
    /// </summary>
    public static void Configure(WolverineOptions opts, string connectionString, string? schemaName = null)
    {
        // The projections are registered: a load by natural key asks the store for the aggregate's key types, and the
        // sample run folds the aggregates with them
        opts.Services.AddMarten(m =>
            {
                m.Connection(connectionString);
                if (schemaName != null) m.DatabaseSchemaName = schemaName;

                m.Projections.Add(new CounterProjection(), ProjectionLifecycle.Inline);
                m.Projections.Add(new LedgerProjection(), ProjectionLifecycle.Inline);

                // GH-6842: the F# saga's own Evolve projection replaces Wolverine's snapshot of it
                m.Projections.Add(new ReturnRequestProjection(), ProjectionLifecycle.Inline);

                // GH-6887: an F# projection overriding RaiseSideEffects
                m.Projections.Add(new TallyProjection(), ProjectionLifecycle.Inline);

                // GH-6893: the DCB boundary model, its events tagged by garage and folded by an F# projection
                m.Events.RegisterTagType<GarageId>("garage");
                m.Events.AddEventType<GarageOpened>();
                m.Events.AddEventType<SpaceTaken>();
                m.Projections.Add(new GarageSpacesProjection(), ProjectionLifecycle.Live);
            })
            .IntegrateWithWolverine();

        opts.Policies.AutoApplyTransactions();

        opts.Discovery.DisableConventionalDiscovery();
        opts.Discovery.IncludeType<IncrementHandler>();
        opts.Discovery.IncludeType<LedgerHandler>();
        opts.Discovery.IncludeType<ReturnRequest>();
        opts.Discovery.IncludeType<IncrementInStepsHandler>();
        opts.Discovery.IncludeType<AddToTallyHandler>();
        opts.Discovery.IncludeType<TallyReachedTenHandler>();
        opts.Discovery.IncludeType<OpenGarageHandler>();
        opts.Discovery.IncludeType<TakeSpaceHandler>();
        opts.Discovery.IncludeType<TakeSpacesHandler>();
        opts.Discovery.IncludeType<TakeSpacesInTurnHandler>();

        // GH-5401: read-your-writes on the aggregate handler
        opts.Policies.Add(new WaitForTheCounterProjection());
    }

    public static string GenerateCode()
    {
        DynamicCodeBuilder.WithinCodegenCommand = true;
        try
        {
            using var host = Host.CreateDefaultBuilder()
                .UseWolverine(opts => Configure(opts, ConnectionString))
                .Build();

            // Force HandlerGraph.Compile() without starting the host (no Roslyn, no DB connection).
            _ = host.Services.GetServices<ICodeFileCollection>().ToArray();

            var handlerGraph = host.Services.GetRequiredService<HandlerGraph>();
            var serviceVariableSource = host.Services.GetService<IServiceVariableSource>();
            var generatedAssembly = handlerGraph.StartAssembly(handlerGraph.Rules);

            foreach (var messageType in MessageTypes)
            {
                var chain = handlerGraph.ChainFor(messageType)
                            ?? throw new InvalidOperationException($"No handler chain was built for {messageType.Name}.");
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
    ///     Puts <c>[WaitForProjection&lt;Counter&gt;]</c> on the F# IncrementHandler chain, the way the attribute would
    ///     if F# could apply a generic attribute. Exercises both read-your-writes frames in their message handler
    ///     form: the envelope's consistency token before the handler, and the wait after the commit.
    /// </summary>
    private class WaitForTheCounterProjection : IHandlerPolicy
    {
        public void Apply(IReadOnlyList<HandlerChain> chains, GenerationRules rules, IServiceContainer container)
        {
            foreach (var chain in chains.Where(x => x.MessageType == typeof(IncrementCounter)))
            {
                new WaitForProjectionAttribute<Counter>().Modify(chain, rules, container);
            }
        }
    }

    public static string DefaultGeneratedFilePath([CallerFilePath] string thisFile = "")
    {
        var testProjectDir = Path.GetDirectoryName(thisFile)!;
        var srcTestingDir = Path.GetDirectoryName(testProjectDir)!;
        return Path.Combine(srcTestingDir, "Wolverine.MartenAggregate.FSharpFixture", "Generated.fs");
    }

    public static string FixtureProjectPath([CallerFilePath] string thisFile = "")
    {
        var testProjectDir = Path.GetDirectoryName(thisFile)!;
        var srcTestingDir = Path.GetDirectoryName(testProjectDir)!;
        return Path.Combine(srcTestingDir, "Wolverine.MartenAggregate.FSharpFixture",
            "Wolverine.MartenAggregate.FSharpFixture.fsproj");
    }
}
