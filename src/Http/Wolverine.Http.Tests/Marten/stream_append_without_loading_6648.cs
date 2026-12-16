using Alba;
using IntegrationTests;
using JasperFx.Events;
using JasperFx.Events.Projections;
using JasperFx.Resources;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Wolverine.Attributes;
using Wolverine.Marten;
using Wolverine.Persistence;
using Xunit;

namespace Wolverine.Http.Tests.Marten.StreamAppend6648;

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

        builder.Services.AddMarten(m =>
        {
            m.Connection(Servers.PostgresConnectionString);
            m.DatabaseSchemaName = "http_stream_append_6648";
            m.Projections.Snapshot<HttpSaProduct>(SnapshotLifecycle.Inline);
            m.DisableNpgsqlLogging = true;
        }).IntegrateWithWolverine().UseLightweightSessions();

        builder.Services.AddWolverineHttp();

        // Set up, never reset: a reset clears resources other hosts in this test run share
        builder.Services.AddResourceSetupOnStartup();

        theHost = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
            opts.CustomizeHttpEndpointDiscovery(q =>
            {
                // [WolverineIgnore]d so no other host scanning this assembly, most of them without an event store,
                // tries to compile it; a user include brings it back here
                q.Includes.WithCondition("The GH-6648 endpoint", type => type == typeof(HttpSaRecordInventoryEndpoint));
                q.Excludes.WithCondition("Not the GH-6648 endpoint", type => type != typeof(HttpSaRecordInventoryEndpoint));
            })));
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.DisposeAsync();
    }

    private async Task<IReadOnlyList<IEvent>> streamOf(Guid id)
    {
        await using var session = theHost.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        return await session.Events.FetchStreamAsync(id, token: TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task an_endpoint_appends_to_a_new_stream_then_an_existing_one_and_answers_204()
    {
        var id = Guid.NewGuid();

        await theHost.Scenario(x =>
        {
            x.Post.Json(new HttpSaRecordInventory(5)).ToUrl($"/api/stream-append-6648/{id}/inventory");
            x.StatusCodeShouldBe(204);
        });

        await theHost.Scenario(x =>
        {
            x.Post.Json(new HttpSaRecordInventory(-2)).ToUrl($"/api/stream-append-6648/{id}/inventory");
            x.StatusCodeShouldBe(204);
        });

        var events = await streamOf(id);
        events.Select(x => x.Data).Cast<HttpSaInventoryChanged>().Select(x => x.Delta).ShouldBe([5, -2]);

        await using var session = theHost.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        var state = await session.Events.FetchStreamStateAsync(id, TestContext.Current.CancellationToken);
        state.ShouldNotBeNull().AggregateType.ShouldBe(typeof(HttpSaProduct));
    }
}

public record HttpSaRecordInventory(int Delta);

public record HttpSaInventoryChanged(int Delta);

public class HttpSaProduct
{
    public Guid Id { get; set; }
    public int Quantity { get; set; }

    public void Apply(HttpSaInventoryChanged e) => Quantity += e.Delta;
}

[WolverineIgnore]
public static class HttpSaRecordInventoryEndpoint
{
    #region sample_stream_append_without_loading_from_http

    // The append is a side effect, not the response body
    [WolverinePost("/api/stream-append-6648/{productId}/inventory")]
    [EmptyResponse]
    public static AppendEvents<HttpSaProduct> Post(Guid productId, HttpSaRecordInventory command)
        => Storage.AppendEvents<HttpSaProduct>(productId, new HttpSaInventoryChanged(command.Delta));

    #endregion
}
