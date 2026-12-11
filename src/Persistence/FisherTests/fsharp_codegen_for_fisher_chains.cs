using JasperFx;
using Xunit;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Model;
using JasperFx.Events.Documents;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Fisher;
using Shouldly;
using Wolverine;
using Wolverine.Runtime.Handlers;
using Wolverine.Fisher;

namespace FisherTests;

// GH-5141: the aggregate handler workflow's frames and the session sources moved into Wolverine core, written once
// with the F# rendering only Marten's copies had. A Fisher chain renders as F# now; before, its aggregate load,
// session and session-contract frames had no F# override at all.
public class fsharp_codegen_for_fisher_chains
{
    private static string generateFSharp(Type messageType)
    {
        using var host = Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Services.AddFisher(m =>
                {
                    // Codegen only -- the file is never opened
                    m.Connection($"Data Source={Path.Combine(Path.GetTempPath(), "wolverine_fsharp_5141_codegen.db")}");
                    m.AutoCreateSchemaObjects = AutoCreate.None;
                }).IntegrateWithWolverine();

                opts.Policies.AutoApplyTransactions();

                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(FsCounterHandler))
                    .IncludeType(typeof(FsCounterToucher))
                    .IncludeType(typeof(FsCounterDepositor));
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

    [Fact]
    public void the_aggregate_load_and_the_session_render_as_fsharp()
    {
        var code = generateFSharp(typeof(IncrementFsCounter));

        code.ShouldContain("// Building the Fisher session");
        code.ShouldContain("// Loading Fisher aggregate as part of the aggregate handler workflow");
        code.ShouldContain(".Events.FetchForWriting<FisherTests.FsCounter>(");
        code.ShouldContain("let! ");
    }

    [Fact]
    public void a_required_parameter_level_aggregate_load_guards_the_handler_in_fsharp()
    {
        // GH-6438
        var code = generateFSharp(typeof(DepositFsCounter));

        code.ShouldContain(".Events.FetchForWriting<FisherTests.FsCounter>(");
        code.ShouldContain("Wolverine.Runtime.Handlers.EntityIsNotNullGuard<FisherTests.FsCounter>.Assert(");
        code.ShouldContain("if result_of_Assert = Wolverine.HandlerContinuation.Stop then");
        code.IndexOf("FsCounterDepositor.Handle(", StringComparison.Ordinal)
            .ShouldBeGreaterThan(code.IndexOf("EntityIsNotNullGuard<", StringComparison.Ordinal));
    }

    [Fact]
    public void the_session_contracts_render_as_fsharp()
    {
        var code = generateFSharp(typeof(TouchFsCounter));

        code.ShouldContain("// Building the Fisher session");
        code.ShouldContain(":> JasperFx.Events.Documents.IDocumentWriteOperations");
        code.ShouldContain(".Events :> JasperFx.Events.IEventStoreOperations");
    }
}

public class FsCounter
{
    public Guid Id { get; set; }
    public int Count { get; set; }

    public void Apply(FsCounterIncremented _) => Count++;
}

public record FsCounterIncremented;

public record IncrementFsCounter(Guid FsCounterId);

public record TouchFsCounter(Guid Id);

// The [AggregateHandler] shape, as Marten's F# aggregate sample uses
[AggregateHandler]
public static class FsCounterHandler
{
    public static FsCounterIncremented Handle(IncrementFsCounter command, FsCounter counter) => new();
}

public record DepositFsCounter(Guid FsCounterId);

// GH-6438: the parameter-level shape. Its required load goes through core's LoadEntityFrameBlock and the
// missing-aggregate guard, which render F# since GH-6438
public static class FsCounterDepositor
{
    public static FsCounterIncremented Handle(DepositFsCounter command, [WriteAggregate] FsCounter counter) => new();
}

public static class FsCounterToucher
{
    public static void Handle(TouchFsCounter command, IDocumentWriteOperations operations,
        JasperFx.Events.IEventStoreOperations events)
    {
    }
}
