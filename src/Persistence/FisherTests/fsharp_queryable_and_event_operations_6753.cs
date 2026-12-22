using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Model;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Fisher;
using Fisher.Events;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Persistence;
using Wolverine.Fisher;
using Wolverine.Runtime.Handlers;

namespace FisherTests;

/// <summary>
///     GH-6753. The Fisher usages from the persistence docs that had no F# rendering: a <c>[Queryable]</c> parameter
///     and the injected <c>EventOperations</c>.
/// </summary>
public class fsharp_queryable_and_event_operations_6753
{
    private static string generateFSharp(Type messageType)
    {
        DynamicCodeBuilder.WithinCodegenCommand = true;
        try
        {
            using var host = Host.CreateDefaultBuilder()
                .UseWolverine(opts =>
                {
                    opts.Services.AddFisher(m =>
                    {
                        // Codegen only -- the file is never opened
                        m.Connection($"Data Source={Path.Combine(Path.GetTempPath(), "wolverine_fsharp_6753_codegen.db")}");
                        m.AutoCreateSchemaObjects = AutoCreate.None;
                    }).IntegrateWithWolverine();

                    opts.Policies.AutoApplyTransactions();

                    opts.Discovery.DisableConventionalDiscovery()
                        .IncludeType(typeof(BrowseFsDocsHandler))
                        .IncludeType(typeof(NoteFsDocHandler));
                })
                .Build();

            // Compiles the handler graph without starting the host: no database, no Roslyn
            _ = host.Services.GetServices<ICodeFileCollection>().ToArray();

            var handlerGraph = host.Services.GetRequiredService<HandlerGraph>();
            var chain = handlerGraph.ChainFor(messageType)
                        ?? throw new InvalidOperationException($"No handler chain was built for {messageType.Name}");

            var generatedAssembly = handlerGraph.StartAssembly(handlerGraph.Rules);
            ((ICodeFile)chain).AssembleTypes(generatedAssembly);

            return generatedAssembly.GenerateFSharpCode(host.Services.GetService<IServiceVariableSource>());
        }
        finally
        {
            DynamicCodeBuilder.WithinCodegenCommand = false;
        }
    }

    [Fact]
    public void a_queryable_parameter()
    {
        var code = generateFSharp(typeof(BrowseFsDocs));

        code.ShouldContain("let docs : System.Linq.IQueryable<FisherTests.FsBrowsedDoc> = ");
        code.ShouldContain(".Query<FisherTests.FsBrowsedDoc>() :> System.Linq.IQueryable<FisherTests.FsBrowsedDoc>");
    }

    [Fact]
    public void the_event_operations()
    {
        var code = generateFSharp(typeof(NoteFsDoc));

        code.ShouldMatch(@"let \w+ = documentSession\.Events");
    }
}

public class FsBrowsedDoc
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
}

public record BrowseFsDocs(string Prefix);

public static class BrowseFsDocsHandler
{
    public static void Handle(BrowseFsDocs command, [Queryable] IQueryable<FsBrowsedDoc> docs)
    {
    }
}

public record NoteFsDoc(Guid Id, string Note);

public record FsDocNoted(string Note);

public static class NoteFsDocHandler
{
    public static void Handle(NoteFsDoc command, EventOperations events)
    {
        events.Append(command.Id, new FsDocNoted(command.Note));
    }
}
