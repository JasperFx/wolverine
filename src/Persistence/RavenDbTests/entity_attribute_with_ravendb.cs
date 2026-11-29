using System.Collections.Concurrent;
using Alba;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Raven.Client.Documents;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Http;
using Wolverine.Persistence;
using Wolverine.RavenDb;
using Wolverine.Tracking;

namespace RavenDbTests;

/// <summary>
///     GH-5932: <c>[Entity]</c> loading a RavenDB document into a message handler and into an HTTP endpoint.
///     The cases mirror the Amazon S3 and Azure Blob Storage suites: a required document that is missing stops
///     the handler (or 404s the request), a present one lets it run, and an optional one arrives as null.
///     RavenDB's <c>[Entity]</c> load has no tenant dimension, so there is no tenanted case here.
/// </summary>
[Collection("raven")]
public class entity_attribute_with_ravendb : IAsyncLifetime
{
    private readonly DatabaseFixture _fixture;
    private IAlbaHost theHost = null!;
    private IDocumentStore theStore = null!;

    public entity_attribute_with_ravendb(DatabaseFixture fixture)
    {
        _fixture = fixture;
    }

    public async ValueTask InitializeAsync()
    {
        theStore = _fixture.StartRavenStore();

        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(RavenInvoiceHandler));

            // You *must* register the store after the RavenDb envelope storage
            opts.UseRavenDbPersistence();
            opts.Services.AddSingleton(theStore);
            opts.Durability.Mode = DurabilityMode.Solo;
        });

        builder.Services.AddWolverineHttp();

        theHost = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
            opts.CustomizeHttpEndpointDiscovery(q =>
                q.Excludes.WithCondition("Not a GH-5932 endpoint", type => type != typeof(RavenInvoiceEndpoints)))));
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.DisposeAsync();
        theStore.Dispose();
    }

    private async Task<string> storeInvoice(string body)
    {
        var id = Guid.NewGuid().ToString("N");
        using var session = theStore.OpenAsyncSession();
        await session.StoreAsync(new RavenInvoice { Id = id, Body = body });
        await session.SaveChangesAsync();
        return id;
    }

    [Fact]
    public async Task a_handler_loads_a_document_written_outside_wolverine()
    {
        var id = await storeInvoice("one hundred euro");

        var body = await theHost.MessageBus().InvokeAsync<string>(new ReadRavenInvoice(id), TestContext.Current.CancellationToken);

        body.ShouldBe("one hundred euro");
    }

    [Fact]
    public async Task a_missing_required_document_stops_the_handler()
    {
        var id = Guid.NewGuid().ToString("N");

        await theHost.InvokeMessageAndWaitAsync(new TouchRavenInvoice(id));

        RavenInvoiceHandler.Touched.ContainsKey(id).ShouldBeFalse();
    }

    [Fact]
    public async Task a_present_required_document_lets_the_handler_run()
    {
        var id = await storeInvoice("it is here");

        await theHost.InvokeMessageAndWaitAsync(new TouchRavenInvoice(id));

        RavenInvoiceHandler.Touched[id].ShouldBe("it is here");
    }

    [Fact]
    public async Task an_optional_document_arrives_in_a_handler_as_null_when_it_is_not_there()
    {
        var body = await theHost.MessageBus()
            .InvokeAsync<string>(new ReadOptionalRavenInvoice(Guid.NewGuid().ToString("N")), TestContext.Current.CancellationToken);

        body.ShouldBe("none");
    }

    [Fact]
    public async Task an_endpoint_loads_a_document_by_its_route_value()
    {
        var id = await storeInvoice("billed over http");

        var result = await theHost.Scenario(x =>
        {
            x.Get.Url($"/raven/invoices/{id}");
            x.StatusCodeShouldBeOk();
        });

        (await result.ReadAsTextAsync()).ShouldBe("billed over http");
    }

    [Fact]
    public async Task an_endpoint_404s_when_a_required_document_is_missing()
    {
        await theHost.Scenario(x =>
        {
            x.Get.Url($"/raven/invoices/{Guid.NewGuid():N}");
            x.StatusCodeShouldBe(404);
        });
    }

    [Fact]
    public async Task an_optional_document_arrives_in_an_endpoint_as_null_when_it_is_not_there()
    {
        var result = await theHost.Scenario(x =>
        {
            x.Get.Url($"/raven/optional-invoices/{Guid.NewGuid():N}");
            x.StatusCodeShouldBeOk();
        });

        (await result.ReadAsTextAsync()).ShouldBe("none");
    }
}

public class RavenInvoice
{
    public string Id { get; set; } = null!;
    public string Body { get; set; } = null!;
}

public record ReadRavenInvoice(string Id);

public record ReadOptionalRavenInvoice(string Id);

public record TouchRavenInvoice(string Id);

[WolverineIgnore]
public static class RavenInvoiceHandler
{
    public static readonly ConcurrentDictionary<string, string> Touched = new();

    public static string Handle(ReadRavenInvoice command, [Entity] RavenInvoice invoice) => invoice.Body;

    public static string Handle(ReadOptionalRavenInvoice command, [Entity(Required = false)] RavenInvoice? invoice)
        => invoice?.Body ?? "none";

    // This would blow up on a null invoice, so it only runs when the document is there
    public static void Handle(TouchRavenInvoice command, [Entity] RavenInvoice invoice)
        => Touched[invoice.Id] = invoice.Body;
}

public static class RavenInvoiceEndpoints
{
    [WolverineGet("/raven/invoices/{id}")]
    public static string Get([Entity] RavenInvoice invoice) => invoice.Body;

    [WolverineGet("/raven/optional-invoices/{id}")]
    public static string GetOptional([Entity(Required = false)] RavenInvoice? invoice) => invoice?.Body ?? "none";
}
