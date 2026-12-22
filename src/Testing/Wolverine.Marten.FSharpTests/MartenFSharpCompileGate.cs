using System.Diagnostics;
using Shouldly;
using Xunit;
namespace Wolverine.Marten.FSharpTests;

/// <summary>
///     The Marten document acceptance gate (issue GH-2969): regenerates the fixture's
///     <c>Generated.fs</c> from the sample's Marten document handler chain, then shells
///     <c>dotnet build</c> on the checked-in F# fixture and asserts a clean build. Mirrors the
///     Core/Http/EfCore surface gates.
/// </summary>
[Collection("MartenFSharp")]
public class MartenFSharpCompileGate
{
    private readonly ITestOutputHelper _output;

    public MartenFSharpCompileGate(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public async Task generated_fsharp_compiles_via_dotnet_build()
    {
        var code = MartenFSharpCodegenSample.GenerateCode();
        var generatedFile = MartenFSharpCodegenSample.DefaultGeneratedFilePath();
        File.WriteAllText(generatedFile, code);

        File.Exists(generatedFile).ShouldBeTrue();
        _output.WriteLine(code);

        var fixtureProject = MartenFSharpCodegenSample.FixtureProjectPath();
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

    // GH-6411: [All], query plans, data requirements and a revisioned saga render as F#, alone and batched
    [Fact]
    public void the_reads_render_as_fsharp_alone_and_batched()
    {
        var code = MartenFSharpCodegenSample.GenerateCode();

        // [All] alone, and two of them in one batch
        code.ShouldContain("let! products = Marten.QueryableExtensions.ToListAsync(");
        code.ShouldContain("let products_BatchItem = batchedQuery.Query<WolverineMartenFSharpSample.Product>().ToList()");
        code.ShouldContain("let! suppliers = suppliers_BatchItem");

        // A query plan from Load, alone and batched; one built by [FromQuerySpecification]
        code.ShouldContain(".QueryByPlanAsync<System.Collections.Generic.IReadOnlyList<WolverineMartenFSharpSample.Product>>(allProductsPlan, cancellation)");
        code.ShouldContain("batchedQuery.QueryByPlan<System.Collections.Generic.IReadOnlyList<WolverineMartenFSharpSample.Product>>((allProductsPlan :> Marten.IBatchQueryPlan<");
        code.ShouldContain("let products_spec = new WolverineMartenFSharpSample.ProductsNamedPlan()");
        code.ShouldContain("products_spec.Name <- ");

        // Data requirements alone, batched, and several of them batched
        code.ShouldContain("do! martenDataRequirement.CheckAsync(documentSession, ");
        code.ShouldContain("martenDataRequirement.RegisterInBatch(batchedQuery)");
        code.ShouldContain("do! martenDataRequirement.CheckFromBatch(");
        code.ShouldMatch(@"for dataReqCheck\d+ in materializedDataReqs\d+ do");

        // A revisioned saga: loaded, inserted, deleted when completed, otherwise updated at the next revision
        code.ShouldContain("documentSession.LoadAsync<WolverineMartenFSharpSample.ShipmentSaga>(sagaId, cancellation)");
        code.ShouldContain("documentSession.Insert<WolverineMartenFSharpSample.ShipmentSaga>(");
        code.ShouldContain("documentSession.Delete<WolverineMartenFSharpSample.ShipmentSaga>(");
        code.ShouldContain("documentSession.UpdateRevision(shipmentSaga_sagaId, expectedSagaRevision)");
    }

    // GH-6753: the F# sample applies [<DocumentExists(typeof<Product>)>] itself, rather than a policy doing it for
    // it, and returns a UnitOfWork<Product>, whose storage actions are applied in a loop. Marten's Insert takes an
    // array in F#: the single document Insert<T>(T) F# would otherwise bind is a JasperFx default member that throws
    [Fact]
    public void the_fsharp_document_exists_attribute_and_a_unit_of_work_render()
    {
        var code = MartenFSharpCodegenSample.GenerateCode();

        code.ShouldContain("documentSession.CheckExistsAsync<WolverineMartenFSharpSample.Product>(");
        code.ShouldContain("raise (Wolverine.Persistence.RequiredDataMissingException(\"No Product with the specified identity exists\"))");

        code.ShouldMatch(@"for \w+ in \w+ do");
        code.ShouldContain("WolverineMartenFSharpSample.ImportProductsHandler.Handle(");

        // A saga insert passes an array, binding Marten's own Insert<T>(params T[])
        code.ShouldContain("documentSession.Insert<WolverineMartenFSharpSample.ShipmentSaga>([| ");
    }

    // GH-6438: a required [Entity] guards the handler in F#, stopping it or throwing when the document is missing
    [Fact]
    public void a_required_entity_guards_the_handler_in_fsharp()
    {
        var code = MartenFSharpCodegenSample.GenerateCode();

        code.ShouldContain("Wolverine.Runtime.Handlers.EntityIsNotNullGuard<WolverineMartenFSharpSample.Product>.Assert(product, ");
        code.ShouldContain("if result_of_Assert = Wolverine.HandlerContinuation.Stop then");

        code.ShouldContain("if isNull (box product) then");
        code.ShouldContain("raise (Wolverine.Persistence.RequiredDataMissingException(\"Unknown Product with identity {Id}\".Replace(\"{Id}\", ");

        // The handler call follows the guard, inside its else branch
        var guard = code.IndexOf("EntityIsNotNullGuard<WolverineMartenFSharpSample.Product>.Assert(", StringComparison.Ordinal);
        code.IndexOf("ShowProductHandler.Handle(", StringComparison.Ordinal).ShouldBeGreaterThan(guard);
    }

    // GH-6414: [Deduplicated] chains render as F#: claimed in the Marten transaction (alone and batched), or claimed up
    // front and released by a try/with, with the id from a message member or from the envelope
    [Fact]
    public void deduplicated_chains_render_as_fsharp()
    {
        var code = MartenFSharpCodegenSample.GenerateCode();

        // The transactional path: the check, the refusal, the claim queued with its window, the commit race
        code.ShouldContain("let! isDuplicateMessage = if System.String.IsNullOrWhiteSpace(");
        code.ShouldContain(".HasClaimAsync(documentSession, ");
        code.ShouldContain(".QueueClaim(documentSession, ");
        code.ShouldContain("System.Nullable<System.TimeSpan>(System.TimeSpan.FromTicks(6000000000L))");
        code.ShouldContain("let deduplicationCommit = Wolverine.Marten.DatabaseCommitMarker.Enlist(documentSession)");
        code.ShouldContain("| duplicateClaimException when Wolverine.Marten.MartenDeduplicationFailures.IsDuplicateDeduplicationClaim(duplicateClaimException) ->");
        code.ShouldContain("let! duplicateClaimWonElsewhere = Wolverine.Marten.MartenDeduplicationFailures.IsClaimedAfterFailedCommitAsync(");

        // The check batched with an [All] read
        code.ShouldContain("let isDuplicateMessage_BatchItem = batchedQuery.AddItem(");
        code.ShouldContain("let! isDuplicateMessage = isDuplicateMessage_BatchItem");

        // The claim-and-release path, with the id required and missing, and released when the handler throws
        code.ShouldContain("Wolverine.Persistence.MessageDeduplicatorExtensions.TryClaimForEnvelopeAsync(");
        code.ShouldContain("with deduplicatedExecutionException ->");
        code.ShouldContain(".ReleaseAsync(");
        code.ShouldContain("raise (Wolverine.Persistence.MissingDeduplicationIdException(");

        // The envelope's id, scoped to each of the message type's two chains
        code.ShouldContain("let deduplicationId = if isNull context.Envelope then null else context.Envelope.DeduplicationId");
        code.ShouldContain("let chainDeduplicationId = if System.String.IsNullOrWhiteSpace(deduplicationId) then deduplicationId else deduplicationId + \"|h:");
    }

    // GH-6887: a soft deleted document is shadowed with null, since F# cannot assign to the load's binding
    [Fact]
    public void a_soft_deleted_entity_is_shadowed_with_null()
    {
        var code = MartenFSharpCodegenSample.GenerateCode();

        code.ShouldContain("let! supplierMetadata = if isNull (box supplier) then System.Threading.Tasks.Task.FromResult<Marten.Storage.Metadata.DocumentMetadata>(null) else documentSession.MetadataForAsync(supplier)");
        code.ShouldContain("let supplier = if not (isNull supplierMetadata) && supplierMetadata.Deleted then Unchecked.defaultof<WolverineMartenFSharpSample.Supplier> else supplier");
    }

    // GH-6887: F# compiled queries returned from HTTP endpoints, written straight to the response
    [Fact]
    public void compiled_query_endpoints_render_as_fsharp()
    {
        var code = MartenFSharpCodegenSample.GenerateCode();

        code.ShouldContain("Marten.AspNetCore.QueryableExtensions.WriteArray");
        code.ShouldContain("Marten.AspNetCore.QueryableExtensions.WriteOne");
        code.ShouldContain(".QueryAsync");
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
