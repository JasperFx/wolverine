using IntegrationTests;
using JasperFx;
using Marten;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Marten;
using Wolverine.Persistence.EventSourcing;
using Wolverine.Tracking;

namespace MartenTests.AggregateHandlerWorkflow.AggregateIdMember6520;

// GH-6520: [AggregateHandler] reads the stream id by [WriteModel]'s rule. {Aggregate}Id comes ahead of Id whatever order
// the command declares them in, a member named either way counts only when its type is the stream id's, and a member of
// the wrong type falls through to the one member of the aggregate's strong-typed id.

public readonly record struct DynamoCode(Guid Value);

public record DynamoSpun(int Turns);

public class Dynamo
{
    public Guid Id { get; set; }
    public int Turns { get; set; }
    public void Apply(DynamoSpun e) => Turns += e.Turns;
}

public class StrongDynamo
{
    public DynamoCode Id { get; set; }
    public int Turns { get; set; }
    public void Apply(DynamoSpun e) => Turns += e.Turns;
}

public record SpinIdFirst(Guid Id, Guid DynamoId, int Turns);

public record SpinDynamoIdFirst(Guid DynamoId, Guid Id, int Turns);

public record SpinMismatched(string DynamoId, Guid Id, int Turns);

public record SpinStrongMismatched(string StrongDynamoId, DynamoCode Code, int Turns);

public record SpinWriteModelIdFirst(Guid Id, Guid DynamoId, int Turns);

public static class DynamoHandlers
{
    [AggregateHandler]
    public static DynamoSpun Handle(SpinIdFirst command, Dynamo dynamo) => new(command.Turns);

    [AggregateHandler]
    public static DynamoSpun Handle(SpinDynamoIdFirst command, Dynamo dynamo) => new(command.Turns);

    [AggregateHandler]
    public static DynamoSpun Handle(SpinMismatched command, Dynamo dynamo) => new(command.Turns);

    [AggregateHandler]
    public static DynamoSpun Handle(SpinStrongMismatched command, StrongDynamo dynamo) => new(command.Turns);

    // The rule this follows, for comparison
    public static DynamoSpun Handle(SpinWriteModelIdFirst command, [WriteModel] Dynamo dynamo) => new(command.Turns);
}

public class aggregate_id_member_rule_6520 : IAsyncLifetime
{
    private IHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(DynamoHandlers));
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Services.AddMarten(m =>
                {
                    m.Connection(Servers.PostgresConnectionString);
                    m.DatabaseSchemaName = "aggregate_id_member_6520";
                    m.DisableNpgsqlLogging = true;
                }).IntegrateWithWolverine();
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
    }

    private async Task<Guid> aDynamo<T>() where T : class
    {
        var id = Guid.NewGuid();
        await using var session = theHost.DocumentStore().LightweightSession();
        session.Events.StartStream<T>(id, new DynamoSpun(1));
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        return id;
    }

    private async Task<int> turnsOn(Guid id)
    {
        await using var session = theHost.DocumentStore().QuerySession();
        var events = await session.Events.FetchStreamAsync(id, token: TestContext.Current.CancellationToken);
        return events.Select(x => x.Data).OfType<DynamoSpun>().Sum(x => x.Turns);
    }

    [Fact]
    public async Task aggregate_id_wins_over_an_id_declared_ahead_of_it()
    {
        var id = await aDynamo<Dynamo>();

        await theHost.InvokeMessageAndWaitAsync(new SpinIdFirst(Guid.NewGuid(), id, 2));

        (await turnsOn(id)).ShouldBe(3);
    }

    [Fact]
    public async Task aggregate_id_wins_over_an_id_declared_after_it()
    {
        var id = await aDynamo<Dynamo>();

        await theHost.InvokeMessageAndWaitAsync(new SpinDynamoIdFirst(id, Guid.NewGuid(), 4));

        (await turnsOn(id)).ShouldBe(5);
    }

    [Fact]
    public async Task an_aggregate_id_of_the_wrong_type_is_passed_over_for_id()
    {
        var id = await aDynamo<Dynamo>();

        await theHost.InvokeMessageAndWaitAsync(new SpinMismatched("not-the-stream", id, 6));

        (await turnsOn(id)).ShouldBe(7);
    }

    [Fact]
    public async Task an_aggregate_id_of_the_wrong_type_falls_through_to_the_strong_typed_id()
    {
        var id = await aDynamo<StrongDynamo>();

        await theHost.InvokeMessageAndWaitAsync(new SpinStrongMismatched("not-the-stream", new DynamoCode(id), 8));

        (await turnsOn(id)).ShouldBe(9);
    }

    [Fact]
    public async Task write_model_reads_the_same_member()
    {
        var id = await aDynamo<Dynamo>();

        await theHost.InvokeMessageAndWaitAsync(new SpinWriteModelIdFirst(Guid.NewGuid(), id, 2));

        (await turnsOn(id)).ShouldBe(3);
    }
}
