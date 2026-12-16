using Alba;
using IntegrationTests;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Polecat;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Http;
using Wolverine.Persistence;
using Wolverine.Polecat;

namespace PolecatTests.Http.StreamAppend6648;

// GH-6648. An HTTP endpoint returning Storage.AppendEvents<T>() appends to T's stream without loading T. The
// append is a side effect, not a response body: [EmptyResponse] here, so this does not lean on the empty-response
// inference GH-6647 adds for side effects.
public class stream_append_without_loading_from_http_6648 : IAsyncLifetime
{
    private IAlbaHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder([]);
        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Discovery.DisableConventionalDiscovery();
            opts.Policies.AutoApplyTransactions();
            opts.Discovery.IncludeAssembly(typeof(stream_append_without_loading_from_http_6648).Assembly);
        });

        builder.Services.AddPolecat(m =>
        {
            m.ConnectionString = Servers.SqlServerConnectionString;
            m.DatabaseSchemaName = "http_stream_append_6648";
            m.Projections.Snapshot<PcHttpSaProduct>(SnapshotLifecycle.Inline);
        }).IntegrateWithWolverine();

        builder.Services.AddWolverineHttp();

        theHost = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
            opts.CustomizeHttpEndpointDiscovery(q =>
            {
                q.Includes.WithCondition("The GH-6648 endpoint", type => type == typeof(PcHttpSaRecordInventoryEndpoint));
                q.Excludes.WithCondition("Not the GH-6648 endpoint", type => type != typeof(PcHttpSaRecordInventoryEndpoint));
            })));

        await ((DocumentStore)theHost.Services.GetRequiredService<IDocumentStore>()).Database
            .ApplyAllConfiguredChangesToDatabaseAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.DisposeAsync();
    }

    [Fact]
    public async Task an_endpoint_appends_to_a_new_stream_then_an_existing_one_and_answers_204()
    {
        var id = Guid.NewGuid();

        await theHost.Scenario(x =>
        {
            x.Post.Json(new PcHttpSaRecordInventory(5)).ToUrl($"/api/pc-stream-append-6648/{id}/inventory");
            x.StatusCodeShouldBe(204);
        });

        await theHost.Scenario(x =>
        {
            x.Post.Json(new PcHttpSaRecordInventory(-2)).ToUrl($"/api/pc-stream-append-6648/{id}/inventory");
            x.StatusCodeShouldBe(204);
        });

        await using var session = theHost.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        var events = await session.Events.FetchStreamAsync(id, token: TestContext.Current.CancellationToken);
        events.Select(x => x.Data).Cast<PcHttpSaInventoryChanged>().Select(x => x.Delta).ShouldBe([5, -2]);

        var state = await session.Events.FetchStreamStateAsync(id, TestContext.Current.CancellationToken);
        state.ShouldNotBeNull().AggregateType.ShouldBe(typeof(PcHttpSaProduct));
    }
}

public record PcHttpSaRecordInventory(int Delta);

public record PcHttpSaInventoryChanged(int Delta);

public class PcHttpSaProduct
{
    public Guid Id { get; set; }
    public int Quantity { get; set; }

    public void Apply(PcHttpSaInventoryChanged e) => Quantity += e.Delta;
}

[WolverineIgnore]
public static class PcHttpSaRecordInventoryEndpoint
{
    [WolverinePost("/api/pc-stream-append-6648/{productId}/inventory")]
    [EmptyResponse]
    public static AppendEvents<PcHttpSaProduct> Post(Guid productId, PcHttpSaRecordInventory command)
        => Storage.AppendEvents<PcHttpSaProduct>(productId, new PcHttpSaInventoryChanged(command.Delta));
}
