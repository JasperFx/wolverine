using System.Runtime.CompilerServices;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Model;
using Marten;
using Microsoft.AspNetCore.Builder;
using Wolverine.Http;
using Wolverine.Http.Marten;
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
        typeof(NoteProductHandler),

        // GH-6887: [Entity(MaybeSoftDeleted = false)]
        typeof(ShowLiveSupplierHandler)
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
        typeof(NoteProduct),
        typeof(ShowLiveSupplier)
    ];

    /// <summary>
    ///     GH-6887. The configuration shared by the code generation and by the sample run on that pre-generated F#
    ///     (<see cref="fsharp_sample_runs_on_pre_generated_code" />), so both build the same chains under the same type
    ///     names
    /// </summary>
    public static void Configure(WolverineOptions opts, string connectionString, string? schemaName = null)
    {
        // Where the HTTP endpoints are found
        opts.Discovery.IncludeAssembly(typeof(Product).Assembly);

        opts.Services.AddMarten(m =>
        {
            m.Connection(connectionString);
            if (schemaName != null) m.DatabaseSchemaName = schemaName;

            // GH-6887: a deleted Supplier is kept, marked deleted, for [Entity(MaybeSoftDeleted = false)]
            m.Schema.For<Supplier>().SoftDeleted();
        }).IntegrateWithWolverine();

        opts.Policies.AutoApplyTransactions();

        opts.Discovery.DisableConventionalDiscovery();
        opts.Discovery.IncludeType<CreateProductHandler>();
        opts.Discovery.IncludeType<RenameProductHandler>();
        opts.Discovery.IncludeType<ImportProductsHandler>();

        // GH-6411: the reads that had no F# rendering, alone and batched
        foreach (var handlerType in ReadHandlerTypes) opts.Discovery.IncludeType(handlerType);
    }

    /// <summary>
    ///     GH-6887. The sample's HTTP endpoints: F# compiled queries streamed to the response
    /// </summary>
    public static void MapEndpoints(WebApplication app)
    {
        app.MapWolverineEndpoints(opts => opts.UseMartenCompiledQueryResultPolicy());
    }

    public static string GenerateCode()
    {
        DynamicCodeBuilder.WithinCodegenCommand = true;
        try
        {
            var builder = WebApplication.CreateBuilder([]);
            builder.Host.UseWolverine(opts => Configure(opts, ConnectionString));
            builder.Services.AddWolverineHttp();

            using var app = builder.Build();
            MapEndpoints(app);

            // Force HandlerGraph.Compile() without starting the host (no Roslyn, no DB connection).
            _ = app.Services.GetServices<ICodeFileCollection>().ToArray();

            var handlerGraph = app.Services.GetRequiredService<HandlerGraph>();
            var serviceVariableSource = app.Services.GetService<IServiceVariableSource>();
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

            // GH-6887: every HTTP endpoint of the sample, the compiled query endpoints
            var httpGraph = app.Services.GetRequiredService<WolverineSupplementalCodeFiles>().Collections
                .OfType<HttpGraph>().Single();
            foreach (var chain in httpGraph.Chains.OrderBy(x => x.Description))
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
        return Path.Combine(srcTestingDir, "Wolverine.Marten.FSharpFixture", "Generated.fs");
    }

    public static string FixtureProjectPath([CallerFilePath] string thisFile = "")
    {
        var testProjectDir = Path.GetDirectoryName(thisFile)!;
        var srcTestingDir = Path.GetDirectoryName(testProjectDir)!;
        return Path.Combine(srcTestingDir, "Wolverine.Marten.FSharpFixture", "Wolverine.Marten.FSharpFixture.fsproj");
    }
}
