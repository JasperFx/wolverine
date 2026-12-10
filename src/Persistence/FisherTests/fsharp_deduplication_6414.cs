using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Model;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Fisher;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Fisher;
using Wolverine.Runtime.Handlers;

namespace FisherTests;

/// <summary>
///     GH-6414. A <c>[Deduplicated]</c> chain on Fisher renders as F#: the claim check, the claim enlisted in the
///     Fisher transaction with its commit hook, and the refusal of a claim lost at commit.
/// </summary>
public class fsharp_deduplication_6414
{
    private static string generateFSharp(Type messageType)
    {
        using var host = Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Services.AddFisher(m =>
                {
                    // Codegen only -- the file is never opened
                    m.Connection($"Data Source={Path.Combine(Path.GetTempPath(), "wolverine_fsharp_6414_codegen.db")}");
                    m.AutoCreateSchemaObjects = AutoCreate.None;
                }).IntegrateWithWolverine();

                opts.Policies.AutoApplyTransactions();

                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(FsReserveSeatHandler));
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
    public void a_claim_in_the_fisher_transaction_renders_as_fsharp()
    {
        var code = generateFSharp(typeof(FsReserveSeat));

        code.ShouldContain("let! isDuplicateMessage = if System.String.IsNullOrWhiteSpace(");
        code.ShouldContain(".HasClaimAsync(documentSession, ");
        code.ShouldContain(".QueueClaim(documentSession, ");
        code.ShouldContain("System.Nullable<System.TimeSpan>(System.TimeSpan.FromTicks(6000000000L))");
        code.ShouldContain("let deduplicationClaimKept () =");
        code.ShouldContain("documentSession.AddTransactionParticipant(");
        code.ShouldContain("(fun () -> deduplicationClaimKept ())");
        code.ShouldContain("with duplicateClaimException when ");
        code.ShouldContain("let duplicateClaimLostTheRace = true");
    }
}

public record FsReserveSeat(string RequestId);

[WolverineIgnore]
public static class FsReserveSeatHandler
{
    [Deduplicated(ValueSource.InputMember, nameof(FsReserveSeat.RequestId), WindowInSeconds = 600)]
    public static void Handle(FsReserveSeat command, IDocumentSession session)
    {
        session.Store(new FsDoc { Id = Guid.NewGuid() });
    }
}
