using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Model;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Fisher;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Persistence;
using Wolverine.Fisher;
using Wolverine.Fisher.Requirements;
using Wolverine.Runtime.Handlers;

namespace FisherTests;

/// <summary>
///     GH-6411. The Fisher reads that had no F# rendering render as F#, alone and in a batched query: <c>[All]</c>,
///     data requirements, and a saga's document load and revisioned update.
/// </summary>
public class fsharp_reads_6411
{
    private static string generateFSharp(Type messageType)
    {
        using var host = Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Services.AddFisher(m =>
                {
                    // Codegen only -- the file is never opened
                    m.Connection($"Data Source={Path.Combine(Path.GetTempPath(), "wolverine_fsharp_6411_codegen.db")}");
                    m.AutoCreateSchemaObjects = AutoCreate.None;
                }).IntegrateWithWolverine();

                opts.Policies.AutoApplyTransactions();

                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(FsCountDocsHandler))
                    .IncludeType(typeof(FsCountCatalogHandler))
                    .IncludeType(typeof(FsViewCounterHandler))
                    .IncludeType(typeof(FsRequireDocHandler))
                    .IncludeType(typeof(FsRequireDocBesideOthersHandler))
                    .IncludeType(typeof(FsRequireDocsBesideOthersHandler))
                    .IncludeType(typeof(FsShowDocHandler))
                    .IncludeType(typeof(FsShipment));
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
    public void a_lone_all_read()
    {
        var code = generateFSharp(typeof(CountFsDocs));

        code.ShouldNotContain("CreateBatchQuery");
        code.ShouldContain("let! all = Fisher.Linq.QueryableExtensions.ToListAsync(");
        code.ShouldContain(".Query<FisherTests.FsDoc>(), cancellation)");
    }

    [Fact]
    public void two_all_reads_in_one_batch()
    {
        var code = generateFSharp(typeof(CountFsCatalog));

        code.ShouldContain("let batchedQuery = documentSession.Events.CreateBatchQuery()");
        code.ShouldContain("let docs_BatchItem = batchedQuery.Query<FisherTests.FsDoc>(fun q -> q.Query<FisherTests.FsDoc>() :> System.Linq.IQueryable<FisherTests.FsDoc>)");
        code.ShouldContain("let others_BatchItem = batchedQuery.Query<FisherTests.FsOtherDoc>(fun q -> q.Query<FisherTests.FsOtherDoc>() :> System.Linq.IQueryable<FisherTests.FsOtherDoc>)");
        code.ShouldContain("do! batchedQuery.Execute(cancellation)");
        code.ShouldContain("let! docs = docs_BatchItem");
        code.ShouldContain("let! others = others_BatchItem");
    }

    [Fact]
    public void an_aggregate_read_beside_an_all_read_in_one_batch()
    {
        var code = generateFSharp(typeof(ViewFsCounterBesideDocs));

        code.ShouldContain("let batchedQuery = documentSession.Events.CreateBatchQuery()");
        code.ShouldContain("batchedQuery.Events.FetchLatest<FisherTests.FsCounter>(");
        code.ShouldContain("let docs_BatchItem = batchedQuery.Query<FisherTests.FsDoc>(fun q -> q.Query<FisherTests.FsDoc>() :> System.Linq.IQueryable<FisherTests.FsDoc>)");
    }

    [Fact]
    public void a_lone_data_requirement()
    {
        var code = generateFSharp(typeof(RequireFsDoc));

        code.ShouldNotContain("CreateBatchQuery");
        code.ShouldContain("do! fisherDataRequirement.CheckAsync(documentSession, ");
    }

    [Fact]
    public void a_data_requirement_beside_an_all_read_in_one_batch()
    {
        var code = generateFSharp(typeof(RequireFsDocBesideOthers));

        code.ShouldContain("fisherDataRequirement.RegisterInBatch(batchedQuery)");
        code.ShouldContain("do! fisherDataRequirement.CheckFromBatch(");
    }

    [Fact]
    public void several_data_requirements_beside_an_all_read_in_one_batch()
    {
        var code = generateFSharp(typeof(RequireFsDocsBesideOthers));

        code.ShouldContain("System.Collections.Generic.List<Wolverine.Fisher.Requirements.IFisherDataRequirement>()");
        code.ShouldContain(".RegisterInBatch(batchedQuery)");
        code.ShouldContain(".CheckFromBatch(");
        code.ShouldMatch(@"for dataReqCheck\d+ in materializedFisherDataReqs\d+ do");
    }

    [Fact]
    public void a_revisioned_saga_is_loaded_and_updated_at_the_next_revision()
    {
        var code = generateFSharp(typeof(ShipFsShipment));

        code.ShouldContain("// Try to load the existing saga document");
        code.ShouldContain("documentSession.LoadAsync<FisherTests.FsShipment>(");
        code.ShouldContain("let expectedSagaRevision = if isNull (box ");
        code.ShouldContain("documentSession.UpdateRevision(");
        code.ShouldContain("documentSession.Delete<FisherTests.FsShipment>(");
    }

    // GH-6572. The same load frame reads an [Entity], and the comment says so rather than calling it a saga
    [Fact]
    public void an_entity_load_is_not_commented_as_a_saga()
    {
        var code = generateFSharp(typeof(ShowFsDoc));

        code.ShouldContain("// Try to load the entity document");
        code.ShouldNotContain("saga document");
        code.ShouldContain("documentSession.LoadAsync<FisherTests.FsDoc>(");
    }

    [Fact]
    public void a_new_saga_is_inserted()
    {
        var code = generateFSharp(typeof(StartFsShipment));

        code.ShouldContain("documentSession.Insert<FisherTests.FsShipment>(");
    }
}

public class FsDoc
{
    public Guid Id { get; set; }
}

public class FsOtherDoc
{
    public Guid Id { get; set; }
}

public record CountFsDocs;
public record CountFsCatalog;
public record ViewFsCounterBesideDocs(Guid FsCounterId);
public record RequireFsDoc(Guid DocId);
public record RequireFsDocBesideOthers(Guid DocId);
public record RequireFsDocsBesideOthers(Guid DocId, Guid OtherId);

// One class per message: a Before method applies to every handler in its class
[WolverineIgnore]
public static class FsCountDocsHandler
{
    public static void Handle(CountFsDocs command, [All] IReadOnlyList<FsDoc> all)
    {
    }
}

[WolverineIgnore]
public static class FsCountCatalogHandler
{
    public static void Handle(CountFsCatalog command, [All] IReadOnlyList<FsDoc> docs,
        [All] IReadOnlyList<FsOtherDoc> others)
    {
    }
}

[WolverineIgnore]
public static class FsViewCounterHandler
{
    // Not required: the missing-aggregate guard has no F# rendering
    public static void Handle(ViewFsCounterBesideDocs query, [ReadAggregate(Required = false)] FsCounter? counter,
        [All] IReadOnlyList<FsDoc> docs)
    {
    }
}

[WolverineIgnore]
public static class FsRequireDocHandler
{
    public static IFisherDataRequirement Before(RequireFsDoc command)
        => FisherOps.Document<FsDoc>().MustExist(command.DocId);

    public static void Handle(RequireFsDoc command)
    {
    }
}

[WolverineIgnore]
public static class FsRequireDocBesideOthersHandler
{
    public static IFisherDataRequirement Before(RequireFsDocBesideOthers command)
        => FisherOps.Document<FsDoc>().MustExist(command.DocId);

    public static void Handle(RequireFsDocBesideOthers command, [All] IReadOnlyList<FsOtherDoc> others)
    {
    }
}

[WolverineIgnore]
public static class FsRequireDocsBesideOthersHandler
{
    public static IEnumerable<IFisherDataRequirement> Before(RequireFsDocsBesideOthers command)
    {
        yield return FisherOps.Document<FsDoc>().MustExist(command.DocId);
        yield return FisherOps.Document<FsOtherDoc>().MustNotExist(command.OtherId);
    }

    public static void Handle(RequireFsDocsBesideOthers command, [All] IReadOnlyList<FsOtherDoc> others)
    {
    }
}

public record ShowFsDoc(Guid FsDocId);

[WolverineIgnore]
public static class FsShowDocHandler
{
    public static void Handle(ShowFsDoc query, [Entity] FsDoc doc)
    {
    }
}

public record StartFsShipment(Guid FsShipmentId);
public record ShipFsShipment(Guid FsShipmentId);

[WolverineIgnore]
public class FsShipment : Saga, IRevisioned
{
    public Guid Id { get; set; }

    public static FsShipment Start(StartFsShipment command) => new() { Id = command.FsShipmentId };

    public void Handle(ShipFsShipment command) => MarkCompleted();
}
