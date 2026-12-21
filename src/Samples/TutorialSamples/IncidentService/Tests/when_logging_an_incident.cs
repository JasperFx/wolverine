using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Xunit;
using Alba;
using Marten;
using Wolverine.Http;
using TutorialSamples;
using Marten.Events.Projections;
using JasperFx.Events.Projections;

namespace IncidentService.Tests;

public class IncidentHost : IAsyncLifetime
{
    public IAlbaHost Host { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        Host = await TutorialHost.StartWithMartenAsync("tutorial_incidents", ["IncidentService"], builder =>
            builder.Services.ConfigureMarten(opts =>
            {
                opts.Projections.Snapshot<Incident>(SnapshotLifecycle.Inline);
                opts.Events.UseArchivedStreamPartitioning = true;
                opts.Projections.UseIdentityMapForAggregates = true;
            }));
    }

    public async ValueTask DisposeAsync() => await Host.DisposeAsync();
}

public class when_logging_an_incident(IncidentHost fixture) : IClassFixture<IncidentHost>
{
    private IAlbaHost Host => fixture.Host;
    private IDocumentStore Store => fixture.Host.DocumentStore();
    private Task<IScenarioResult> Scenario(Action<Scenario> configure) => Host.Scenario(configure);

    #region sample_unit_test_log_incident
    [Fact]
    public void unit_test()
    {
        var contact = new Contact(ContactChannel.Email);
        var command = new LogIncident(Guid.NewGuid(), contact, "It's broken", Guid.NewGuid());

        // Pure function FTW!
        var (response, startStream) = LogIncidentEndpoint.Post(command);

        // Should only have the one event
        startStream.Events.ShouldBe([
            new IncidentLogged(command.CustomerId, command.Contact, command.Description, command.LoggedBy)
        ]);

        // And the response points at the new stream
        response.Value.ShouldBe(startStream.StreamId);
    }

    #endregion

    #region sample_end_to_end_on_log_incident
    [Fact]
    public async Task happy_path_end_to_end()
    {
        var contact = new Contact(ContactChannel.Email);
        var command = new LogIncident(Guid.NewGuid(), contact, "It's broken", Guid.NewGuid());

        // Log a new incident first
        var initial = await Scenario(x =>
        {
            x.Post.Json(command).ToUrl("/api/incidents");
            x.StatusCodeShouldBe(201);
        });

        // Read the response body by deserialization
        var response = await initial.ReadAsJsonAsync<CreationResponse<Guid>>();

        // Reaching into Marten to build the current state of the new Incident
        // just to check the expected outcome
        await using var session = Store.LightweightSession();

        // This wallpapers over the exact projection lifecycle....
        var incident = await session.Events.FetchLatest<Incident>(response!.Value, TestContext.Current.CancellationToken);

        incident!.Status.ShouldBe(IncidentStatus.Pending);
    }

    #endregion

    [Fact]
    public async Task read_the_incident_back_over_http()
    {
        var command = new LogIncident(Guid.NewGuid(), new Contact(ContactChannel.Phone), "No dial tone", Guid.NewGuid());

        var initial = await Scenario(x => x.Post.Json(command).ToUrl("/api/incidents"));
        var created = await initial.ReadAsJsonAsync<CreationResponse<Guid>>();

        // The CreationResponse's Url is the GET endpoint for the new incident
        var incident = await Host.GetAsJson<Incident>(created!.Url);
        incident!.Id.ShouldBe(created.Value);
        incident.Status.ShouldBe(IncidentStatus.Pending);
    }

    [Fact]
    public async Task an_unknown_incident_is_a_404()
    {
        await Scenario(x =>
        {
            x.Get.Url($"/api/incidents/{Guid.NewGuid()}");
            x.StatusCodeShouldBe(404);
        });
    }

    private async Task<Guid> logIncident()
    {
        var command = new LogIncident(Guid.NewGuid(), new Contact(ContactChannel.Email), "It's broken", Guid.NewGuid());
        var result = await Scenario(x =>
        {
            x.Post.Json(command).ToUrl("/api/incidents");
            x.StatusCodeShouldBe(201);
        });
        return (await result.ReadAsJsonAsync<CreationResponse<Guid>>())!.Value;
    }

    [Fact]
    public async Task categorise_an_incident()
    {
        var id = await logIncident();
        await Scenario(x =>
        {
            x.Post.Json(new CategoriseIncident(IncidentCategory.Database, Guid.NewGuid(), 1)).ToUrl($"/api/incidents/{id}/category");
            x.StatusCodeShouldBe(204);
        });

        (await Host.LoadAsync<Incident>(id))!.Category.ShouldBe(IncidentCategory.Database);

        // The version the client saw is not the current one anymore
        await Scenario(x =>
        {
            x.Post.Json(new CategoriseIncident(IncidentCategory.Network, Guid.NewGuid(), 1)).ToUrl($"/api/incidents/{id}/category");
            x.StatusCodeShouldBe(409);
        });
    }

    [Fact]
    public async Task a_closed_incident_can_not_be_categorised()
    {
        var id = await logIncident();
        await Scenario(x => x.Post.Json(new CloseIncident(Guid.NewGuid(), 1)).ToUrl($"/api/incidents/{id}/close"));
        await Scenario(x =>
        {
            x.Post.Json(new CategoriseIncident(IncidentCategory.Network, Guid.NewGuid(), 2)).ToUrl($"/api/incidents/{id}/category");
            x.StatusCodeShouldBe(400);
        });
    }
}
