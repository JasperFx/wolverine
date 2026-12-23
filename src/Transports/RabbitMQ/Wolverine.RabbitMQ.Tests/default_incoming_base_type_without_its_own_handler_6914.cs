using System.Text.Json.Serialization;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Configuration;
using Wolverine.Tracking;
using Xunit;

namespace Wolverine.RabbitMQ.Tests;

// GH-6914. A listener's DefaultIncomingMessage() names a polymorphic base type, and only its subtypes have handlers.
// The handler pipeline reads the body as the declared type, which it finds by name among the message types the handler
// graph knows, then dispatches on the runtime type. The base type had no handler of its own, so it was unknown and the
// message was completed as "no handler". The host stubs its transports, so no broker is needed

[JsonPolymorphic]
[JsonDerivedType(typeof(RabbitRawCat), "cat")]
public abstract record RabbitRawPet;

public record RabbitRawCat(string Name) : RabbitRawPet;

public static class RabbitRawCatHandler
{
    public static void Handle(RabbitRawCat cat)
    {
    }
}

public class default_incoming_base_type_without_its_own_handler_6914
{
    [Fact]
    public async Task reads_the_declared_base_type_as_the_subtype_that_has_a_handler()
    {
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseRabbitMq();
                opts.ListenToRabbitQueue("raw-pets").DefaultIncomingMessage<RabbitRawPet>();

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(RabbitRawCatHandler));
                opts.StubAllExternalTransports();
            }).StartAsync(TestContext.Current.CancellationToken);

        var runtime = host.GetRuntime();
        var configured = runtime.Options.Transports.AllEndpoints().Single(x => x.IsListener && x.EndpointName == "raw-pets");
        Endpoint endpoint = runtime.Endpoints.EndpointFor(configured.Uri)!;

        var pet = await endpoint.ReadRawMessageAsync<RabbitRawPet>("""{"$type":"cat","name":"Tom"}""");
        pet.ShouldBe(new RabbitRawCat("Tom"));

        await host.StopAsync(TestContext.Current.CancellationToken);
    }
}
