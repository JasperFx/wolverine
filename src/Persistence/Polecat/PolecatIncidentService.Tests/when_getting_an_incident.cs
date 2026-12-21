using Alba;
using Shouldly;
using Wolverine.Http;
using Xunit;

namespace PolecatIncidentService.Tests;

public class when_getting_an_incident : IntegrationContext
{
    public when_getting_an_incident(AppFixture fixture) : base(fixture)
    {
    }

    [Fact]
    public async Task can_get_incident_by_id()
    {
        var contact = new Contact(ContactChannel.Email);
        var logCommand = new LogIncident(Guid.NewGuid(), contact, "Disk full", Guid.NewGuid());

        var initial = await Scenario(x =>
        {
            x.Post.Json(logCommand).ToUrl("/api/incidents");
            x.StatusCodeShouldBe(201);
        });

        var incidentId = (await initial.ReadAsJsonAsync<CreationResponse<Guid>>()).Value;

        var result = await Scenario(x =>
        {
            x.Get.Url($"/api/incidents/{incidentId}");
            x.StatusCodeShouldBe(200);
        });

        var incident = await result.ReadAsJsonAsync<Incident>();
        incident.ShouldNotBeNull();
        incident!.Status.ShouldBe(IncidentStatus.Pending);
    }

    [Fact]
    public async Task the_stored_json_is_streamed_with_an_etag()
    {
        var contact = new Contact(ContactChannel.Email);
        var initial = await Scenario(x =>
        {
            x.Post.Json(new LogIncident(Guid.NewGuid(), contact, "Disk full", Guid.NewGuid())).ToUrl("/api/incidents");
            x.StatusCodeShouldBe(201);
        });

        var incidentId = (await initial.ReadAsJsonAsync<CreationResponse<Guid>>()).Value;

        var result = await Scenario(x =>
        {
            x.Get.Url($"/api/incidents/{incidentId}");
            x.StatusCodeShouldBe(200);
            x.ContentTypeShouldBe("application/json");
        });

        // StreamAggregate<T> answers with the stream version as the ETag
        var etag = result.Context.Response.Headers.ETag.ToString();
        etag.ShouldNotBeNullOrEmpty();

        // And a client that already has that version gets a 304
        await Scenario(x =>
        {
            x.Get.Url($"/api/incidents/{incidentId}");
            x.WithRequestHeader("If-None-Match", etag);
            x.StatusCodeShouldBe(304);
        });
    }

    [Fact]
    public async Task read_aggregate_gives_the_endpoint_the_incident_object()
    {
        var contact = new Contact(ContactChannel.Email);
        var initial = await Scenario(x =>
        {
            x.Post.Json(new LogIncident(Guid.NewGuid(), contact, "Disk full", Guid.NewGuid())).ToUrl("/api/incidents");
            x.StatusCodeShouldBe(201);
        });

        var incidentId = (await initial.ReadAsJsonAsync<CreationResponse<Guid>>()).Value;

        var result = await Scenario(x =>
        {
            x.Get.Url($"/api/incidents/{incidentId}/summary");
            x.StatusCodeShouldBe(200);
        });

        var summary = await result.ReadAsJsonAsync<IncidentSummary>();
        summary!.Id.ShouldBe(incidentId);
        summary.Status.ShouldBe(IncidentStatus.Pending);
    }

    [Fact]
    public async Task summary_returns_404_for_nonexistent_incident()
    {
        await Scenario(x =>
        {
            x.Get.Url($"/api/incidents/{Guid.NewGuid()}/summary");
            x.StatusCodeShouldBe(404);
        });
    }

    [Fact]
    public async Task returns_404_for_nonexistent_incident()
    {
        await Scenario(x =>
        {
            x.Get.Url($"/api/incidents/{Guid.NewGuid()}");
            x.StatusCodeShouldBe(404);
        });
    }
}
