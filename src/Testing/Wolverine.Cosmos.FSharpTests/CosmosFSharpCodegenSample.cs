using System.Runtime.CompilerServices;
using FluentValidation;
using Shouldly;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Model;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.CosmosDb;
using Wolverine.FluentValidation;
using Wolverine.Runtime.Handlers;
using WolverineCosmosFSharpSample;

namespace Wolverine.Cosmos.FSharpTests;

/// <summary>
///     Renders the sample's combined FluentValidation + CosmosDB handler chain (issue GH-2969) as F#.
///     Builds a minimal host that discovers <see cref="CreateThingHandler" /> with the FluentValidation
///     policy + CosmosDB persistence + auto-applied transactions, compiles the handler graph without
///     starting it (no Cosmos connection, no Roslyn), and emits the adapter as F# via
///     <see cref="GeneratedAssembly.GenerateFSharpCode" /> — exercising the FluentValidation ExecuteOne
///     MethodCall + the CosmosDB TransactionalFrame + the ICosmosDbOp storage-action applier.
/// </summary>
public static class CosmosFSharpCodegenSample
{
    // The emulator endpoint/key; CosmosClient is constructed lazily and never connects during codegen.
    private const string ConnectionString =
        "AccountEndpoint=https://localhost:8081/;AccountKey=C2y6yDjf5/R+ob0N8A7Cgv30VRDJIWEHLM+4QDU5DE2nQ9nDuVTqobD4b8mGGyPMbIZnqyMsEcaGQy67XIw/Jw==";

    /// <param name="partitionSagasById">
    ///     Render the saga frames as they are emitted for an application that opted into
    ///     <see cref="CosmosDbConfiguration.PartitionSagasById" /> (GH-3415), which reads and deletes the saga in
    ///     the partition keyed by its id and writes it through <c>CosmosSagaStorage</c> rather than the typed
    ///     <c>UpsertItemAsync&lt;T&gt;</c>. Different F#, so it needs the same compile gate as the default.
    /// </param>
    public static string GenerateCode(bool partitionSagasById = false)
    {
        DynamicCodeBuilder.WithinCodegenCommand = true;
        try
        {
            using var host = Host.CreateDefaultBuilder()
                .UseWolverine(opts =>
                {
                    opts.Services.AddSingleton(_ => new CosmosClient(ConnectionString));
                    opts.Services.AddScoped<IValidator<CreateThing>, CreateThingValidator>();

                    opts.UseFluentValidation();
                    opts.UseCosmosDbPersistence("wolverine_fsharp_cosmos", cosmos =>
                    {
                        if (partitionSagasById)
                        {
                            cosmos.PartitionSagasById();
                        }
                    });
                    opts.Policies.AutoApplyTransactions();

                    opts.Discovery.DisableConventionalDiscovery();
                    opts.Discovery.IncludeType<CreateThingHandler>();
                    // ThingSaga exercises LoadDocumentFrame.GenerateFSharpCode (GH-2969):
                    // its Handle chain loads the saga document from CosmosDB before calling the method.
                    opts.Discovery.IncludeType<ThingSaga>();
                    // TallySaga's StartOrHandle renders CreateMissingSagaFrame with the Cosmos saga frames
                    opts.Discovery.IncludeType<TallySaga>();
                    // GH-6753: [Queryable] on CosmosDB
                    opts.Discovery.IncludeType<BrowseThingsHandler>();
                })
                .Build();

            // Force HandlerGraph.Compile() without starting the host (no Roslyn, no Cosmos connection).
            _ = host.Services.GetServices<ICodeFileCollection>().ToArray();

            var handlerGraph = host.Services.GetRequiredService<HandlerGraph>();
            var serviceVariableSource = host.Services.GetService<IServiceVariableSource>();
            var generatedAssembly = handlerGraph.StartAssembly(handlerGraph.Rules);

            // Render all chains from the sample assembly so the compile gate covers both the
            // FluentValidation+CosmosDB handler and the saga (which exercises LoadDocumentFrame).
            var sampleAssembly = typeof(CreateThingHandler).Assembly;
            var chains = handlerGraph.AllChains()
                .Where(c => c.MessageType.Assembly == sampleAssembly)
                .OrderBy(c => c.MessageType.Name)
                .ToArray();

            // Expect exactly 5 chains: CreateThing + ContinueThing + StartThingSaga + AddToTally + BrowseThings.
            // A wrong count means saga discovery for F# types broke (or IncludeType<ThingSaga>()
            // stopped resolving), which would silently drop LoadDocumentFrame coverage.
            chains.Length.ShouldBe(5);
            handlerGraph.ChainFor(typeof(CreateThing)).ShouldNotBeNull();
            handlerGraph.ChainFor(typeof(ContinueThing)).ShouldNotBeNull();
            handlerGraph.ChainFor(typeof(StartThingSaga)).ShouldNotBeNull();
            handlerGraph.ChainFor(typeof(AddToTally)).ShouldNotBeNull();
            handlerGraph.ChainFor(typeof(BrowseThings)).ShouldNotBeNull();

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

    public static string DefaultGeneratedFilePath([CallerFilePath] string thisFile = "")
    {
        var testProjectDir = Path.GetDirectoryName(thisFile)!;
        var srcTestingDir = Path.GetDirectoryName(testProjectDir)!;
        return Path.Combine(srcTestingDir, "Wolverine.Cosmos.FSharpFixture", "Generated.fs");
    }

    public static string FixtureProjectPath([CallerFilePath] string thisFile = "")
    {
        var testProjectDir = Path.GetDirectoryName(thisFile)!;
        var srcTestingDir = Path.GetDirectoryName(testProjectDir)!;
        return Path.Combine(srcTestingDir, "Wolverine.Cosmos.FSharpFixture", "Wolverine.Cosmos.FSharpFixture.fsproj");
    }
}
