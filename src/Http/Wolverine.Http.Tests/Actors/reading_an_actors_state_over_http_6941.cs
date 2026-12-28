using System.Net;
using Alba;
using IntegrationTests;
using JasperFx.Resources;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Persistence.Sagas;
using Wolverine.Postgresql;
using Wolverine.RDBMS;
using Wolverine.Tracking;

namespace Wolverine.Http.Tests.Actors;

public record RegisterThermometer([property: SagaIdentity] Guid ThermometerId);

public record RecordTemperature([property: SagaIdentity] Guid ThermometerId, double Value);

/// <summary>One thermometer, which keeps every temperature it was sent</summary>
// Ignored by conventional discovery: only the host below has actors turned on
[WolverineIgnore]
[Actor("thermometer")]
public class Thermometer : Actor
{
    public Guid Id { get; set; }
    public List<double> Temperatures { get; set; } = [];

    public static Thermometer Start(RegisterThermometer command) => new() { Id = command.ThermometerId };

    public void Handle(RecordTemperature command) => Temperatures.Add(command.Value);
}

#region sample_reading_an_actors_state_over_http

// [ActorState] loads the actor's last saved state through IActorRegistry.StateAsync(): a copy of its own, read from
// storage on whichever node takes the request, without going through the actor's mailbox. No thermometer, no 404
[WolverineIgnore]
public static class ThermometerEndpoints
{
    [WolverineGet("/thermometers/{id}")]
    public static Thermometer Get([ActorState] Thermometer thermometer) => thermometer;

    // The identity under a name of its own
    [WolverineGet("/sites/{site}/thermometers/{thermometerId}/latest")]
    public static double Latest(string site, [ActorState("thermometerId")] Thermometer thermometer) =>
        thermometer.Temperatures.LastOrDefault();
}

#endregion

// GH-6941, tier 1 over HTTP: a GET answers with an actor's saved state, read through IActorRegistry.StateAsync()
public class reading_an_actors_state_over_http_6941 : IAsyncLifetime
{
    private const string Schema = "http_actor_state";
    private IAlbaHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder([]);
        builder.Host.UseWolverine(opts =>
        {
            opts.ApplicationAssembly = typeof(Thermometer).Assembly;
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Discovery.DisableConventionalDiscovery().IncludeType<Thermometer>();
            opts.AddSagaType<Thermometer>();

            opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, Schema)
                .EnableMessageTransport(x => x.TransportSchemaName($"{Schema}_queues").AutoProvision().AutoPurgeOnStartup());

            opts.UseActors(actors =>
            {
                actors.GlobalPartitioned(t => t.UseShardedPostgresqlQueues("thermometers", 2));
                actors.ReminderPollingTime = TimeSpan.FromHours(1);
            });

            opts.Services.AddResourceSetupOnStartup();
        });

        builder.Services.AddWolverineHttp();

        _host = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
            opts.CustomizeHttpEndpointDiscovery(q =>
            {
                q.Excludes.WithCondition("Not the actor endpoints", t => t != typeof(ThermometerEndpoints));
                q.Includes.WithCondition("The actor endpoints", t => t == typeof(ThermometerEndpoints));
            })));

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    private async Task<Guid> thermometerWithAsync(params double[] temperatures)
    {
        var id = Guid.NewGuid();
        await _host.SendMessageAndWaitAsync(new RegisterThermometer(id));
        foreach (var temperature in temperatures)
        {
            await _host.SendMessageAndWaitAsync(new RecordTemperature(id, temperature));
        }

        return id;
    }

    [Fact]
    public async Task a_get_answers_with_the_actors_saved_state()
    {
        var id = await thermometerWithAsync(20.5, 21.0);

        var result = await _host.Scenario(x =>
        {
            x.Get.Url($"/thermometers/{id}");
            x.StatusCodeShouldBe(200);
        });

        var thermometer = (await result.ReadAsJsonAsync<Thermometer>())!;
        thermometer.Id.ShouldBe(id);
        thermometer.Temperatures.ShouldBe([20.5, 21.0]);
    }

    [Fact]
    public async Task a_get_for_an_actor_that_does_not_exist_answers_404_and_registers_nothing()
    {
        var id = Guid.NewGuid();

        await _host.Scenario(x =>
        {
            x.Get.Url($"/thermometers/{id}");
            x.StatusCodeShouldBe(404);
        });

        var registry = _host.Services.GetRequiredService<IActorRegistry>();
        (await registry.FindAsync(ActorIdentity.UriFor("thermometer", id), TestContext.Current.CancellationToken)).ShouldBeNull();
    }

    [Fact]
    public async Task the_identity_can_come_from_a_route_value_of_another_name()
    {
        var id = await thermometerWithAsync(18.0, 19.5);

        var result = await _host.Scenario(x =>
        {
            x.Get.Url($"/sites/north/thermometers/{id}/latest");
            x.StatusCodeShouldBe(200);
        });

        (await result.ReadAsJsonAsync<double>()).ShouldBe(19.5);
    }

    [Fact]
    public async Task what_the_get_answers_is_a_copy_that_does_not_change_the_actor()
    {
        var id = await thermometerWithAsync(20.5);

        var first = (await _host.GetAsJson<Thermometer>($"/thermometers/{id}"))!;
        first.Temperatures.Add(99.0);

        await _host.SendMessageAndWaitAsync(new RecordTemperature(id, 21.0));

        var second = (await _host.GetAsJson<Thermometer>($"/thermometers/{id}"))!;
        second.Temperatures.ShouldBe([20.5, 21.0]);
    }

    [Fact]
    public void openapi_describes_the_actor_as_the_200_and_a_404()
    {
        var endpoint = _host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Single(x => x.RoutePattern.RawText == "/thermometers/{id}");

        var responses = endpoint.Metadata.GetOrderedMetadata<IProducesResponseTypeMetadata>();
        responses.ShouldContain(x => x.StatusCode == 200 && x.Type == typeof(Thermometer));
        responses.ShouldContain(x => x.StatusCode == 404);
    }
}
