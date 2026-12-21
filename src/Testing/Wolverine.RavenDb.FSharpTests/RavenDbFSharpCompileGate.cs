using System.Diagnostics;
using Shouldly;
using Xunit;

namespace Wolverine.RavenDb.FSharpTests;

/// <summary>
///     GH-6841. The RavenDB F# acceptance gate: regenerates the fixture's <c>Generated.fs</c> from the F# handler
///     chains, then shells <c>dotnet build</c> on the checked-in F# fixture and asserts a clean build. Before this,
///     generating any RavenDB chain as F# threw <c>NotSupportedException</c> from the RavenDB <c>TransactionalFrame</c>.
/// </summary>
public class RavenDbFSharpCompileGate
{
    private readonly ITestOutputHelper _output;

    public RavenDbFSharpCompileGate(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public void every_ravendb_frame_renders_fsharp()
    {
        var code = RavenDbFSharpCodegenSample.GenerateCode();

        // The session, opened with `use` and enlisted in the outbox where it is opened (GH-5678)
        code.ShouldContain("use asyncDocumentSession = _documentStore.OpenAsyncSession()");
        code.ShouldContain("Wolverine.RavenDb.Internals.RavenDbEnvelopeTransaction(asyncDocumentSession, context)");

        // GH-6824 / GH-6829: the inbox mark rides the save, through the handled-elsewhere fence
        code.ShouldContain("Wolverine.RavenDb.Internals.RavenDbInboxMarking.QueueInboxMark(context, asyncDocumentSession)");
        code.ShouldContain(
            "do! Wolverine.RavenDb.Internals.RavenDbInboxMarking.SaveChangesAsync(asyncDocumentSession, context, cancellation)");

        // The saga and [Entity] loads, the reads, and optimistic concurrency for the saga
        code.ShouldContain(".LoadAsync<Wolverine.RavenDb.FSharpContracts.DocSaga>(");
        code.ShouldContain(".LoadAsync<Wolverine.RavenDb.FSharpContracts.FakeDoc>(");
        code.ShouldContain("asyncDocumentSession.Advanced.UseOptimisticConcurrency <- true");
        code.ShouldContain("Raven.Client.Documents.LinqExtensions.ToListAsync(");
        code.ShouldContain("Raven.Client.Documents.LinqExtensions.FirstOrDefaultAsync(");
        code.ShouldContain(".Query<Wolverine.RavenDb.FSharpContracts.FakeDoc>() :> ");
        code.ShouldContain("do! Wolverine.RavenDb.FSharpContracts.AuditDocHandler.Before(auditDoc, asyncDocumentSession)");

        // F# has no await
        code.ShouldNotContain("await ");
    }

    [Fact]
    public async Task generated_fsharp_compiles_via_dotnet_build()
    {
        var code = RavenDbFSharpCodegenSample.GenerateCode();
        var generatedFile = RavenDbFSharpCodegenSample.DefaultGeneratedFilePath();
        File.WriteAllText(generatedFile, code);
        _output.WriteLine(code);

        var fixtureProject = RavenDbFSharpCodegenSample.FixtureProjectPath();
        var (exitCode, output) = await RunDotnetAsync($"build \"{fixtureProject}\" -c Debug --nologo");

        // Retry once on the transient FS0193 internal-compiler crash or a concurrent-build file lock
        if (exitCode != 0 && (output.Contains("FS0193") || output.Contains("internal error")
                                                        || output.Contains("being used by another process")
                                                        || output.Contains("MSB3883")))
        {
            (exitCode, output) = await RunDotnetAsync($"build \"{fixtureProject}\" -c Debug --nologo");
        }

        _output.WriteLine(output);
        exitCode.ShouldBe(0);
    }

    private static async Task<(int ExitCode, string Output)> RunDotnetAsync(string arguments)
    {
        var info = new ProcessStartInfo("dotnet", arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        info.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        info.Environment["MSBUILDDISABLENODEREUSE"] = "1";

        using var process = Process.Start(info)!;
        var stdout = await process.StandardOutput.ReadToEndAsync();
        var stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();

        return (process.ExitCode, stdout + stderr);
    }
}
