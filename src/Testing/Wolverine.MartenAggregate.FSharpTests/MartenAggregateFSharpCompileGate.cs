using System.Diagnostics;
using Shouldly;
using Xunit;
namespace Wolverine.MartenAggregate.FSharpTests;

/// <summary>
///     The Marten aggregate acceptance gate (issue GH-2969): regenerates the fixture's
///     <c>Generated.fs</c> from the sample's event-sourced aggregate handler chain, then shells
///     <c>dotnet build</c> on the checked-in F# fixture and asserts a clean build. Mirrors the
///     Core/Http/EfCore/Marten surface gates.
/// </summary>
[Collection("MartenAggregateFSharp")]
public class MartenAggregateFSharpCompileGate
{
    private readonly ITestOutputHelper _output;

    public MartenAggregateFSharpCompileGate(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public async Task generated_fsharp_compiles_via_dotnet_build()
    {
        var code = MartenAggregateFSharpCodegenSample.GenerateCode();
        var generatedFile = MartenAggregateFSharpCodegenSample.DefaultGeneratedFilePath();
        File.WriteAllText(generatedFile, code);

        File.Exists(generatedFile).ShouldBeTrue();
        _output.WriteLine(code);

        var fixtureProject = MartenAggregateFSharpCodegenSample.FixtureProjectPath();
        var (exitCode, output) = await RunDotnetAsync($"build \"{fixtureProject}\" -c Debug --nologo");

        // Retry once on the transient FS0193 internal-compiler crash or a concurrent-build file lock.
        if (exitCode != 0 && (output.Contains("FS0193") || output.Contains("internal error")
                                                        || output.Contains("being used by another process")
                                                        || output.Contains("MSB3883")))
        {
            (exitCode, output) = await RunDotnetAsync($"build \"{fixtureProject}\" -c Debug --nologo");
        }

        _output.WriteLine(output);
        exitCode.ShouldBe(0);
    }

    // GH-6404: a handler with two batchable reads renders one F# batched query, and each read awaits its batch item
    [Fact]
    public void two_reads_in_one_handler_render_one_fsharp_batched_query()
    {
        var code = MartenAggregateFSharpCodegenSample.GenerateCode();

        // DepositAndReadCounter, AuditLedgerAndCounter and DepositBesideEveryLedger (GH-6411) batch their two reads;
        // every other chain has one
        code.Split("let batchedQuery = documentSession.CreateBatchQuery()").Length.ShouldBe(4);
        code.Split("do! batchedQuery.Execute(cancellation)").Length.ShouldBe(4);
        code.ShouldContain("let ledgers_BatchItem = batchedQuery.Query<WolverineMartenAggregateFSharpSample.Ledger>().ToList()");
        code.ShouldContain("let! ledgers = ledgers_BatchItem");

        code.ShouldContain("let stream_ledger_BatchItem = batchedQuery.Events.FetchForWriting<WolverineMartenAggregateFSharpSample.Ledger, WolverineMartenAggregateFSharpSample.LedgerCode>(");
        code.ShouldContain("let! stream_ledger = stream_ledger_BatchItem");
        code.ShouldContain("let counter_BatchItem = batchedQuery.Events.FetchLatest<WolverineMartenAggregateFSharpSample.Counter>(");
        code.ShouldContain("let! counter = counter_BatchItem");
        code.ShouldContain("then System.Threading.Tasks.Task.FromResult<WolverineMartenAggregateFSharpSample.Ledger>(Unchecked.defaultof<WolverineMartenAggregateFSharpSample.Ledger>) else batchedQuery.Events.FetchLatest<");
    }

    // GH-6887: the events of an IAsyncEnumerable<obj> return are appended one at a time, the enumerator walked by hand
    // because F#'s task { } has no for loop over an IAsyncEnumerable
    [Fact]
    public void an_async_enumerable_of_events_renders_as_fsharp()
    {
        var code = MartenAggregateFSharpCodegenSample.GenerateCode();

        code.ShouldContain("use counterEventEnumerator = outgoing1.GetAsyncEnumerator()");
        code.ShouldContain("let! counterEventNext = counterEventEnumerator.MoveNextAsync()");
        code.ShouldContain("if counterEventNext then eventStreamOfCounter.AppendOne(counterEventEnumerator.Current) else counterEventMore <- false");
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
