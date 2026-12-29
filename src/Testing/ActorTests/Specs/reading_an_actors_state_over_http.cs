using System.Globalization;
using Alba;
using Bobcat;
using Bobcat.Xunit;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Http;
using Wolverine.RDBMS;
using ActorTests.Backends;

namespace ActorTests.Specs;

/// <summary>GH-6941. An HTTP GET that answers with a device's saved state, read through [ActorState]</summary>
// Ignored by conventional discovery; only HttpActorSpecHost maps it
[WolverineIgnore]
public static class DeviceStateEndpoints
{
    [WolverineGet("/devices/{id}")]
    public static Device Get([ActorState] Device device) => device;
}

/// <summary>
///     The actors of <see cref="ActorSpecHost" />, on one node, behind Wolverine.Http with <see cref="DeviceStateEndpoints" />
///     and the ask endpoints of <see cref="asking_an_actor_over_http" />
/// </summary>
public class HttpActorSpecHost : IAsyncLifetime
{
    private const string Schema = "actor_specs_http";
    private static readonly PostgresqlActors Backend = new();

    public IAlbaHost Host { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder([]);
        builder.Host.UseWolverine(opts =>
        {
            opts.ApplicationAssembly = typeof(Device).Assembly;
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Discovery.DisableConventionalDiscovery();

            Backend.PersistMessages(opts, Schema);
            foreach (var actorType in ActorSpecHost.SpecActorTypes)
            {
                opts.Discovery.IncludeType(actorType);
                opts.AddSagaType(actorType);
            }

            opts.UseActors(actors =>
            {
                actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "http-specs", 2));
                actors.ReminderPollingTime = 1.Hours();
            });

            opts.Services.AddResourceSetupOnStartup();
        });

        builder.Services.AddWolverineHttp();

        Host = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
        {
            opts.CustomizeHttpEndpointDiscovery(q =>
            {
                q.Excludes.WithCondition("Not the device state endpoint", t => t != typeof(DeviceStateEndpoints));
                q.Includes.WithCondition("The device state endpoint", t => t == typeof(DeviceStateEndpoints));
            });

            // GH-7047. The generated endpoints of asking_an_actor_over_http
            opts.AskActor<TakeTemperature, ThermostatReadings>("/thermostats/temperatures");
            opts.AskActor<ThinkHardAboutIt, ThermostatReadings>("/thermostats/questions", timeout: 1.Seconds());
        }));

        await Host.ResetResourceState();
    }

    public async ValueTask DisposeAsync() => await Host.DisposeAsync();
}

// GH-6941, tier 1 over HTTP. [ActorState] on an endpoint's parameter reads the actor through IActorRegistry.StateAsync()
[BobcatFeature("Reading an actor's state")]
// GH-7069. Bobcat 1.6: every specification here illustrates the one rule, stated once for the class
[BobcatRule("Over HTTP, a GET with an [ActorState] parameter answers with the actor's saved state, or 404")]
public class reading_an_actors_state_over_http(HttpActorSpecHost app)
    : ActorVocabulary(app.Host), IClassFixture<HttpActorSpecHost>
{
    private readonly Guid theDevice = Guid.NewGuid();
    private IScenarioResult? _response;

    [BobcatSpec]
    public async Task an_http_get_reads_an_actors_saved_state()
    {
        await GivenReceived(new RegisterDevice(theDevice));
        await GivenReceived(new DeviceReading(theDevice, 20.5));
        await GivenReceived(new DeviceReading(theDevice, 21.0));

        await WhenGetDevice(theDevice);

        ThenTheStatusIs(200);
        await ThenTheBodyHasTheReadings("20.5, 21");
    }

    [BobcatSpec]
    public async Task an_http_get_for_an_actor_that_does_not_exist_answers_404()
    {
        await WhenGetDevice(theDevice);

        ThenTheStatusIs(404);
        await ThenNotRegistered(typeof(Device), theDevice);
    }

    [When("GET /devices/{id} is called")]
    public async Task WhenGetDevice(Guid id)
    {
        _response = await app.Host.Scenario(x =>
        {
            x.Get.Url($"/devices/{id}");
            x.IgnoreStatusCode();
        });
    }

    [Then("the response status is {status}")]
    public void ThenTheStatusIs(int status) =>
        SpecAssert.Check("status", _response?.Context.Response.StatusCode ?? -1, status);

    [Then("the response body is the device, with the readings {readings}")]
    public async Task ThenTheBodyHasTheReadings(string readings)
    {
        var device = await _response!.ReadAsJsonAsync<Device>();
        SpecAssert.Check("readings",
            string.Join(", ", (device?.Readings ?? []).Select(x => x.ToString(CultureInfo.InvariantCulture))), readings);
    }
}
