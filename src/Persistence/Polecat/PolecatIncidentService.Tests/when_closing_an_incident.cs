using Alba;
using JasperFx.Core;
using Polecat;
using Wolverine;
using Shouldly;
using Wolverine.Http;
using Xunit;

namespace PolecatIncidentService.Tests;

public class when_closing_an_incident : IntegrationContext
{
    public when_closing_an_incident(AppFixture fixture) : base(fixture)
    {
    }

    #region sample_polecat_unit_test_close_incident
    [Fact]
    public void closing_an_incident()
    {
        var incident = new Incident { Id = Guid.NewGuid() };
        var command = new CloseIncident(Guid.NewGuid(), 1);

        var (_, events, messages) = CloseIncidentEndpoint.Handle(command, incident);

        // One event for the stream
        events.Single().ShouldBe(new IncidentClosed(command.ClosedBy));

        // And one message, scheduled for three days from now
        var archive = messages.Single().ShouldBeOfType<DeliveryMessage<ArchiveIncident>>();
        archive.Message.IncidentId.ShouldBe(incident.Id);
        archive.Options.ScheduleDelay.ShouldBe(3.Days());
    }

    [Fact]
    public void closing_an_incident_that_is_already_closed()
    {
        var incident = new Incident { Id = Guid.NewGuid(), Status = IncidentStatus.Closed };

        var (_, events, messages) = CloseIncidentEndpoint.Handle(new CloseIncident(Guid.NewGuid(), 1), incident);

        events.ShouldBeEmpty();
        messages.ShouldBeEmpty();
    }
    #endregion

    [Fact]
    public async Task can_close_an_incident()
    {
        var contact = new Contact(ContactChannel.Email);
        var logCommand = new LogIncident(Guid.NewGuid(), contact, "Server crash", Guid.NewGuid());

        var initial = await Scenario(x =>
        {
            x.Post.Json(logCommand).ToUrl("/api/incidents");
            x.StatusCodeShouldBe(201);
        });

        var incidentId = (await initial.ReadAsJsonAsync<CreationResponse<Guid>>()).Value;

        var close = new CloseIncident(Guid.NewGuid(), 1);
        var (tracked, result) = await TrackedHttpCall(x =>
        {
            x.Post.Json(close).ToUrl($"/api/incidents/close/{incidentId}");
            x.StatusCodeShouldBe(200);
        });

        var incident = await result.ReadAsJsonAsync<Incident>();
        incident.ShouldNotBeNull();
        incident!.Status.ShouldBe(IncidentStatus.Closed);

        // The event is in the stream
        await using var session = Store.LightweightSession();
        var events = await session.Events.FetchStreamAsync(incidentId, token: TestContext.Current.CancellationToken);
        events.Select(x => x.Data.GetType()).ShouldBe([typeof(IncidentLogged), typeof(IncidentClosed)]);

        // Should have scheduled an ArchiveIncident message
        tracked.Sent.SingleMessage<ArchiveIncident>()
            .IncidentId.ShouldBe(incidentId);
    }

    [Fact]
    public async Task closing_is_idempotent()
    {
        var contact = new Contact(ContactChannel.Email);
        var logCommand = new LogIncident(Guid.NewGuid(), contact, "Already fixed", Guid.NewGuid());

        var initial = await Scenario(x =>
        {
            x.Post.Json(logCommand).ToUrl("/api/incidents");
            x.StatusCodeShouldBe(201);
        });

        var incidentId = (await initial.ReadAsJsonAsync<CreationResponse<Guid>>()).Value;

        // Close once
        var close = new CloseIncident(Guid.NewGuid(), 1);
        await Scenario(x =>
        {
            x.Post.Json(close).ToUrl($"/api/incidents/close/{incidentId}");
            x.StatusCodeShouldBe(200);
        });

        // Close again — should succeed (idempotent)
        var closeAgain = new CloseIncident(Guid.NewGuid(), 2);
        await Scenario(x =>
        {
            x.Post.Json(closeAgain).ToUrl($"/api/incidents/close/{incidentId}");
            x.StatusCodeShouldBe(200);
        });
    }
}
