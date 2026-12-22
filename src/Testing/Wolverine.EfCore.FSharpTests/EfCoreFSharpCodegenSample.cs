using System.Runtime.CompilerServices;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Model;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.EntityFrameworkCore;
using Wolverine.Runtime.Handlers;
using WolverineFSharpSample;

namespace Wolverine.EfCore.FSharpTests;

/// <summary>
///     Renders the sample's EF Core handler chain (issue GH-2969) as F#. Builds a minimal in-memory
///     host that discovers <see cref="CreateItemHandler" /> with EF Core transactional middleware
///     enabled, compiles the handler graph without starting it, and emits the adapter as F# via
///     <see cref="GeneratedAssembly.GenerateFSharpCode" /> — exercising the EF Core transactional
///     frames (enroll-in-outbox, SaveChanges, commit).
/// </summary>
public static class EfCoreFSharpCodegenSample
{
    public static string GenerateCode()
    {
        DynamicCodeBuilder.WithinCodegenCommand = true;
        try
        {
            using var host = Host.CreateDefaultBuilder()
                .UseWolverine(opts =>
                {
                    opts.Services.AddDbContextWithWolverineIntegration<ItemsDbContext>(o =>
                        o.UseInMemoryDatabase("items").ConfigureWarnings(w =>
                            w.Ignore(InMemoryEventId.TransactionIgnoredWarning)));

                    opts.UseEntityFrameworkCoreTransactions();
                    opts.Policies.AutoApplyTransactions();

                    opts.Discovery.DisableConventionalDiscovery();
                    opts.Discovery.IncludeType<CreateItemHandler>();
                    // GH-6414: a [Deduplicated] handler, claimed inside the EF Core transaction
                    opts.Discovery.IncludeType<CreateItemOnceHandler>();

                    // GH-6753: the EF Core reads, query plans and side effects the persistence docs show
                    foreach (var type in DocumentedUsageHandlers) opts.Discovery.IncludeType(type);
                })
                .Build();

            // Force HandlerGraph.Compile() without starting the host (no Roslyn, no real DB).
            _ = host.Services.GetServices<ICodeFileCollection>().ToArray();

            var handlerGraph = host.Services.GetRequiredService<HandlerGraph>();
            var chain = handlerGraph.ChainFor(typeof(CreateItemCommand))
                        ?? throw new InvalidOperationException("No handler chain was built for CreateItemCommand.");

            var onceChain = handlerGraph.ChainFor(typeof(CreateItemOnceCommand))
                            ?? throw new InvalidOperationException("No handler chain was built for CreateItemOnceCommand.");

            var serviceVariableSource = host.Services.GetService<IServiceVariableSource>();
            var generatedAssembly = handlerGraph.StartAssembly(handlerGraph.Rules);
            ((ICodeFile)chain).AssembleTypes(generatedAssembly);
            ((ICodeFile)onceChain).AssembleTypes(generatedAssembly);

            foreach (var messageType in DocumentedUsageMessages)
            {
                var documented = handlerGraph.ChainFor(messageType)
                                 ?? throw new InvalidOperationException($"No handler chain was built for {messageType.Name}.");
                ((ICodeFile)documented).AssembleTypes(generatedAssembly);
            }

            return generatedAssembly.GenerateFSharpCode(serviceVariableSource);
        }
        finally
        {
            DynamicCodeBuilder.WithinCodegenCommand = false;
        }
    }

    /// <summary>
    ///     GH-6753. Renders a transactional handler on a DbContext under Wolverine-managed multi-tenancy, whose
    ///     transaction the tenanted frames begin and commit, into its own file of the fixture
    /// </summary>
    public static string GenerateTenantedCode()
    {
        DynamicCodeBuilder.WithinCodegenCommand = true;
        try
        {
            using var host = Host.CreateDefaultBuilder()
                .UseWolverine(opts =>
                {
                    opts.Services.AddDbContextWithWolverineManagedMultiTenancy<ItemsDbContext>(
                        (builder, _, _) => builder.UseInMemoryDatabase("tenant-items"), JasperFx.AutoCreate.None);

                    opts.UseEntityFrameworkCoreTransactions();
                    opts.Policies.AutoApplyTransactions();

                    opts.Discovery.DisableConventionalDiscovery();
                    opts.Discovery.IncludeType<AddTenantItemHandler>();
                })
                .Build();

            _ = host.Services.GetServices<ICodeFileCollection>().ToArray();

            var handlerGraph = host.Services.GetRequiredService<HandlerGraph>();
            var chain = handlerGraph.ChainFor(typeof(AddTenantItem))
                        ?? throw new InvalidOperationException("No handler chain was built for AddTenantItem.");

            var generatedAssembly = handlerGraph.StartAssembly(handlerGraph.Rules);
            ((ICodeFile)chain).AssembleTypes(generatedAssembly);

            return generatedAssembly.GenerateFSharpCode(host.Services.GetService<IServiceVariableSource>());
        }
        finally
        {
            DynamicCodeBuilder.WithinCodegenCommand = false;
        }
    }

    public static string TenantedGeneratedFilePath([CallerFilePath] string thisFile = "")
    {
        var testProjectDir = Path.GetDirectoryName(thisFile)!;
        var srcTestingDir = Path.GetDirectoryName(testProjectDir)!;
        return Path.Combine(srcTestingDir, "Wolverine.EfCore.FSharpFixture", "TenantedGenerated.fs");
    }

    /// <summary>GH-6753. The F# handlers for the EF Core usages in Wolverine's persistence documentation</summary>
    public static readonly Type[] DocumentedUsageHandlers =
    [
        typeof(CountItemsHandler),
        typeof(RenameShelfHandler),
        typeof(PurgeItemsHandler),
        typeof(CompareItemsHandler),
        typeof(LookupItemHandler)
    ];

    public static readonly Type[] DocumentedUsageMessages =
    [
        typeof(CountItems),
        typeof(RenameShelf),
        typeof(PurgeItems),
        typeof(CompareItems),
        typeof(LookupItem)
    ];

    public static string DefaultGeneratedFilePath([CallerFilePath] string thisFile = "")
    {
        var testProjectDir = Path.GetDirectoryName(thisFile)!;
        var srcTestingDir = Path.GetDirectoryName(testProjectDir)!;
        return Path.Combine(srcTestingDir, "Wolverine.EfCore.FSharpFixture", "Generated.fs");
    }

    public static string FixtureProjectPath([CallerFilePath] string thisFile = "")
    {
        var testProjectDir = Path.GetDirectoryName(thisFile)!;
        var srcTestingDir = Path.GetDirectoryName(testProjectDir)!;
        return Path.Combine(srcTestingDir, "Wolverine.EfCore.FSharpFixture", "Wolverine.EfCore.FSharpFixture.fsproj");
    }
}
