using System.Collections.Concurrent;
using Alba;
using Microsoft.AspNetCore.Builder;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.CosmosDb;
using Wolverine.Http;
using Wolverine.Persistence;
using Wolverine.Tracking;

namespace CosmosDbTests;

/// <summary>
///     GH-5932: <c>[Entity]</c> loading a CosmosDB document into a message handler and into an HTTP endpoint.
///     The cases mirror the Amazon S3 and Azure Blob Storage suites: a required document that is missing stops
///     the handler (or 404s the request), a present one lets it run, and an optional one arrives as null.
///     CosmosDB's <c>[Entity]</c> load has no tenant dimension, so there is no tenanted case here.
/// </summary>
/// <remarks>
///     The documents are written straight to the container with no partition key value, which lands them in the
///     "undefined" partition the <c>[Entity]</c> load reads from.
/// </remarks>
[Collection("cosmosdb")]
public class entity_attribute_with_cosmosdb : IAsyncLifetime
{
    private readonly AppFixture _fixture;
    private IAlbaHost theHost = null!;

    public entity_attribute_with_cosmosdb(AppFixture fixture)
    {
        _fixture = fixture;
    }

    public async ValueTask InitializeAsync()
    {
        await _fixture.ClearAll();

        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(CosmosInvoiceHandler));
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.UseCosmosDbPersistence(AppFixture.DatabaseName);
            opts.Services.AddSingleton(_fixture.Client);
        });

        builder.Services.AddWolverineHttp();

        theHost = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
            opts.CustomizeHttpEndpointDiscovery(q =>
                q.Excludes.WithCondition("Not a GH-5932 endpoint", type => type != typeof(CosmosInvoiceEndpoints)))));
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.DisposeAsync();
    }

    private async Task<string> storeInvoice(string body)
    {
        var id = Guid.NewGuid().ToString("N");
        var container = theHost.Services.GetRequiredService<Container>();
        await container.UpsertItemAsync(new CosmosInvoice { id = id, body = body },
            cancellationToken: TestContext.Current.CancellationToken);
        return id;
    }

    [Fact]
    public async Task a_handler_loads_a_document_written_outside_wolverine()
    {
        var id = await storeInvoice("one hundred euro");

        var body = await theHost.MessageBus()
            .InvokeAsync<string>(new ReadCosmosInvoice(id), TestContext.Current.CancellationToken);

        body.ShouldBe("one hundred euro");
    }

    [Fact]
    public async Task a_missing_required_document_stops_the_handler()
    {
        var id = Guid.NewGuid().ToString("N");

        await theHost.InvokeMessageAndWaitAsync(new TouchCosmosInvoice(id));

        CosmosInvoiceHandler.Touched.ContainsKey(id).ShouldBeFalse();
    }

    [Fact]
    public async Task a_present_required_document_lets_the_handler_run()
    {
        var id = await storeInvoice("it is here");

        await theHost.InvokeMessageAndWaitAsync(new TouchCosmosInvoice(id));

        CosmosInvoiceHandler.Touched[id].ShouldBe("it is here");
    }

    [Fact]
    public async Task an_optional_document_arrives_in_a_handler_as_null_when_it_is_not_there()
    {
        var body = await theHost.MessageBus()
            .InvokeAsync<string>(new ReadOptionalCosmosInvoice(Guid.NewGuid().ToString("N")),
                TestContext.Current.CancellationToken);

        body.ShouldBe("none");
    }

    [Fact]
    public async Task an_endpoint_loads_a_document_by_its_route_value()
    {
        var id = await storeInvoice("billed over http");

        var result = await theHost.Scenario(x =>
        {
            x.Get.Url($"/cosmos/invoices/{id}");
            x.StatusCodeShouldBeOk();
        });

        (await result.ReadAsTextAsync()).ShouldBe("billed over http");
    }

    [Fact]
    public async Task an_endpoint_404s_when_a_required_document_is_missing()
    {
        await theHost.Scenario(x =>
        {
            x.Get.Url($"/cosmos/invoices/{Guid.NewGuid():N}");
            x.StatusCodeShouldBe(404);
        });
    }

    [Fact]
    public async Task an_optional_document_arrives_in_an_endpoint_as_null_when_it_is_not_there()
    {
        var result = await theHost.Scenario(x =>
        {
            x.Get.Url($"/cosmos/optional-invoices/{Guid.NewGuid():N}");
            x.StatusCodeShouldBeOk();
        });

        (await result.ReadAsTextAsync()).ShouldBe("none");
    }
}

public class CosmosInvoice
{
    public string id { get; set; } = null!;
    public string body { get; set; } = null!;
}

public record ReadCosmosInvoice(string Id);

public record ReadOptionalCosmosInvoice(string Id);

public record TouchCosmosInvoice(string Id);

[WolverineIgnore]
public static class CosmosInvoiceHandler
{
    public static readonly ConcurrentDictionary<string, string> Touched = new();

    public static string Handle(ReadCosmosInvoice command, [Entity] CosmosInvoice invoice) => invoice.body;

    public static string Handle(ReadOptionalCosmosInvoice command, [Entity(Required = false)] CosmosInvoice? invoice)
        => invoice?.body ?? "none";

    // This would blow up on a null invoice, so it only runs when the document is there
    public static void Handle(TouchCosmosInvoice command, [Entity] CosmosInvoice invoice)
        => Touched[invoice.id] = invoice.body;
}

public static class CosmosInvoiceEndpoints
{
    [WolverineGet("/cosmos/invoices/{id}")]
    public static string Get([Entity] CosmosInvoice invoice) => invoice.body;

    [WolverineGet("/cosmos/optional-invoices/{id}")]
    public static string GetOptional([Entity(Required = false)] CosmosInvoice? invoice) => invoice?.body ?? "none";
}
