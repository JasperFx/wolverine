using System.Runtime.CompilerServices;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Model;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.Marten;
using Wolverine.Persistence.Requirements;
using Wolverine.Runtime.Handlers;
using WolverineMartenFSharpSample;

namespace Wolverine.Marten.FSharpTests;

/// <summary>
///     Renders the sample's Marten document handler chain (issue GH-2969) as F#. Builds a minimal host
///     that discovers <see cref="CreateProductHandler" /> with Marten integration + auto-applied
///     transactions, compiles the handler graph without starting it (no DB connection, no Roslyn), and
///     emits the adapter as F# via <see cref="GeneratedAssembly.GenerateFSharpCode" /> — exercising the
///     Marten document frames (open outbox session, SaveChanges). It also renders
///     <see cref="RenameProductHandler" />, whose F# carries the non-generic <see cref="DocumentExistsAttribute" />
///     (GH-6753), which exercises the existence check's F# emitter, and <see cref="ImportProductsHandler" />,
///     which returns a <see cref="Wolverine.Persistence.UnitOfWork{T}" />.
/// </summary>
public static class MartenFSharpCodegenSample
{
    // Codegen never opens a connection; the string only has to be well-formed for AddMarten bootstrap.
    private const string ConnectionString =
        "Host=localhost;Port=5433;Database=postgres;Username=postgres;password=postgres";

    /// <summary>
    ///     GH-6411. Handlers for <c>[All]</c>, query plans (returned from <c>Load</c> and built by
    ///     <c>[FromQuerySpecification]</c>), data requirements and a Marten saga, each alone and in a batched query
    /// </summary>
    private static readonly Type[] ReadHandlerTypes =
    [
        typeof(CountProductsHandler),
        typeof(CountCatalogHandler),
        typeof(ListAllProductsHandler),
        typeof(ListProductsAndSuppliersHandler),
        typeof(FindProductsNamedHandler),
        typeof(RequireProductHandler),
        typeof(RequireProductBesideSuppliersHandler),
        typeof(RequireProductsBesideSuppliersHandler),
        typeof(ShipmentSaga),

        // GH-6438: a required [Entity], stopping the handler or throwing when the document is missing
        typeof(ShowProductHandler),
        typeof(ShowProductOrFailHandler),

        // GH-6414: [Deduplicated] chains, on the transactional path (alone and batched) and the claim-and-release one
        typeof(ReserveSeatHandler),
        typeof(ReserveSeatBesideSuppliersHandler),
        typeof(LogVisitHandler),
        typeof(LogVisitFromEnvelopeHandler),
        typeof(CountVisitFromEnvelopeHandler),

        // GH-6753: [Queryable] and IEventStoreOperations
        typeof(BrowseProductsHandler),
        typeof(NoteProductHandler)
    ];

    private static readonly Type[] ReadMessageTypes =
    [
        typeof(CountProducts),
        typeof(CountCatalog),
        typeof(ListAllProducts),
        typeof(ListProductsAndSuppliers),
        typeof(FindProductsNamed),
        typeof(RequireProduct),
        typeof(RequireProductBesideSuppliers),
        typeof(RequireProductsBesideSuppliers),
        typeof(ShowProduct),
        typeof(ShowProductOrFail),
        typeof(StartShipment),
        typeof(ShipShipment),
        typeof(AuditShipment),
        typeof(ReserveSeat),
        typeof(ReserveSeatBesideSuppliers),
        typeof(LogVisit),
        typeof(LogVisitFromEnvelope),
        typeof(BrowseProducts),
        typeof(NoteProduct)
    ];

    public static string GenerateCode()
    {
        DynamicCodeBuilder.WithinCodegenCommand = true;
        try
        {
            using var host = Host.CreateDefaultBuilder()
                .UseWolverine(opts =>
                {
                    opts.Services.AddMarten(m => m.Connection(ConnectionString)).IntegrateWithWolverine();

                    opts.Policies.AutoApplyTransactions();

                    opts.Discovery.DisableConventionalDiscovery();
                    opts.Discovery.IncludeType<CreateProductHandler>();
                    opts.Discovery.IncludeType<RenameProductHandler>();
                    opts.Discovery.IncludeType<ImportProductsHandler>();

                    // GH-6411: the reads that had no F# rendering, alone and batched
                    foreach (var handlerType in ReadHandlerTypes) opts.Discovery.IncludeType(handlerType);

                })
                .Build();

            // Force HandlerGraph.Compile() without starting the host (no Roslyn, no DB connection).
            _ = host.Services.GetServices<ICodeFileCollection>().ToArray();

            var handlerGraph = host.Services.GetRequiredService<HandlerGraph>();
            var serviceVariableSource = host.Services.GetService<IServiceVariableSource>();
            var generatedAssembly = handlerGraph.StartAssembly(handlerGraph.Rules);

            foreach (var messageType in new[] { typeof(CreateProductCommand), typeof(RenameProductCommand), typeof(ImportProducts) }.Concat(ReadMessageTypes))
            {
                // Every chain of the message type: GH-6414's LogVisitFromEnvelope has one per handler type
                var chains = handlerGraph.ChainsFor(messageType);
                if (chains.Count == 0)
                {
                    throw new InvalidOperationException($"No handler chain was built for {messageType.Name}.");
                }

                foreach (var chain in chains)
                {
                    ((ICodeFile)chain).AssembleTypes(generatedAssembly);
                }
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
        return Path.Combine(srcTestingDir, "Wolverine.Marten.FSharpFixture", "Generated.fs");
    }

    public static string FixtureProjectPath([CallerFilePath] string thisFile = "")
    {
        var testProjectDir = Path.GetDirectoryName(thisFile)!;
        var srcTestingDir = Path.GetDirectoryName(testProjectDir)!;
        return Path.Combine(srcTestingDir, "Wolverine.Marten.FSharpFixture", "Wolverine.Marten.FSharpFixture.fsproj");
    }
}
