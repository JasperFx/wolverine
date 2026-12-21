using System.Runtime.CompilerServices;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Model;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Raven.Client.Documents;
using Shouldly;
using Wolverine.RavenDb.FSharpContracts;
using Wolverine.Runtime.Handlers;

namespace Wolverine.RavenDb.FSharpTests;

/// <summary>
///     GH-6841. Renders every handler chain of <c>Wolverine.RavenDb.FSharpContracts</c> as F#: the
///     <c>[Transactional]</c> session handler, <c>IRavenDbOp</c> returns, an <c>[Entity]</c> load, the
///     <c>[All]</c> / <c>[FirstOrDefault]</c> / <c>[Queryable]</c> reads and a saga. The host is built but never
///     started, so nothing connects to RavenDB and nothing is compiled by Roslyn.
/// </summary>
public static class RavenDbFSharpCodegenSample
{
    public static string GenerateCode()
    {
        DynamicCodeBuilder.WithinCodegenCommand = true;
        try
        {
            using var host = Host.CreateDefaultBuilder()
                .UseWolverine(opts =>
                {
                    // Never initialized, so it never connects
                    opts.Services.AddSingleton<IDocumentStore>(new DocumentStore
                    {
                        Urls = ["http://localhost:8080"],
                        Database = "wolverine_fsharp_ravendb"
                    });

                    opts.UseRavenDbPersistence();
                    opts.Policies.AutoApplyTransactions();

                    opts.Discovery.DisableConventionalDiscovery();
                    opts.Discovery.IncludeType<SweepHandler>();
                    opts.Discovery.IncludeType<ReadingHandler>();
                    opts.Discovery.IncludeType<AuditDocHandler>();
                    opts.Discovery.IncludeType<DocSaga>();
                })
                .Build();

            // Compiles the handler graph without starting the host
            _ = host.Services.GetServices<ICodeFileCollection>().ToArray();

            var handlerGraph = host.Services.GetRequiredService<HandlerGraph>();
            var contracts = typeof(SweepHandler).Assembly;
            var chains = handlerGraph.AllChains()
                .Where(x => x.MessageType.Assembly == contracts)
                .OrderBy(x => x.MessageType.Name)
                .ToArray();

            // Eight handler messages and three saga messages. A wrong count means a chain stopped being discovered
            // and would silently drop out of the gate
            chains.Length.ShouldBe(11);

            var generatedAssembly = handlerGraph.StartAssembly(handlerGraph.Rules);
            generatedAssembly.TargetLanguage = CodegenLanguage.fsharp;

            foreach (var chain in chains)
            {
                ((ICodeFile)chain).AssembleTypes(generatedAssembly);
            }

            return generatedAssembly.GenerateFSharpCode(host.Services.GetService<IServiceVariableSource>());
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
        return Path.Combine(srcTestingDir, "Wolverine.RavenDb.FSharpFixture", "Generated.fs");
    }

    public static string FixtureProjectPath([CallerFilePath] string thisFile = "")
    {
        var testProjectDir = Path.GetDirectoryName(thisFile)!;
        var srcTestingDir = Path.GetDirectoryName(testProjectDir)!;
        return Path.Combine(srcTestingDir, "Wolverine.RavenDb.FSharpFixture", "Wolverine.RavenDb.FSharpFixture.fsproj");
    }
}
