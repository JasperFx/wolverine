using Alba;
using IntegrationTests;
using JasperFx;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;
using Shouldly;
using Swashbuckle.AspNetCore.Swagger;
using Wolverine.Http.Marten;
using Wolverine.Marten;
using Wolverine.Persistence;

namespace Wolverine.Http.Tests.Marten;

/// <summary>
/// GH-6620. <c>[Entity]</c> (and <c>[Document]</c>, which is the same attribute) infers <c>Required</c> from the
/// parameter's nullability on an HTTP endpoint, against Marten: a nullable entity that is missing reaches the endpoint
/// as null, with no 404 and no 404 in the OpenAPI document; a non-nullable one is still a 404. An explicit
/// <c>Required</c> wins, and an attribute that says what a miss should do reads as required.
/// </summary>
public class entity_required_from_nullability_6620 : IAsyncLifetime
{
    private IAlbaHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.MediatorOnly;
            opts.ApplicationAssembly = typeof(EntityNullability6620Endpoints).Assembly;
            opts.Discovery.DisableConventionalDiscovery();

            opts.Services.AddMarten(m =>
            {
                m.Connection(Servers.PostgresConnectionString);
                m.DatabaseSchemaName = "gh6620";
                m.DisableNpgsqlLogging = true;
            }).IntegrateWithWolverine();
        });

        builder.Services.AddWolverineHttp();
        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddSwaggerGen(x =>
            x.SwaggerDoc("default", new OpenApiInfo { Title = "GH-6620", Version = "default" }));

        theHost = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
            opts.CustomizeHttpEndpointDiscovery(q =>
            {
                q.Excludes.WithCondition("Not the GH-6620 endpoints", type => type != typeof(EntityNullability6620Endpoints));
                q.Includes.WithCondition("The GH-6620 endpoints", type => type == typeof(EntityNullability6620Endpoints));
            })));
    }

    async ValueTask IAsyncDisposable.DisposeAsync()
    {
        if (theHost != null)
        {
            await theHost.StopAsync();
            theHost.Dispose();
        }
    }

    private async Task<Guid> storeGadgetAsync(string name)
    {
        var gadget = new Gadget6620 { Id = Guid.NewGuid(), Name = name };
        await using var session = theHost.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        session.Store(gadget);
        await session.SaveChangesAsync();
        return gadget.Id;
    }

    private async Task<(int Status, string Body)> getAsync(string url)
    {
        var result = await theHost.Scenario(x =>
        {
            x.Get.Url(url);
            x.IgnoreStatusCode();
        });

        return (result.Context.Response.StatusCode, await result.ReadAsTextAsync());
    }

    private int[] producesStatusCodes(string route)
        => theHost.Services.GetRequiredService<WolverineHttpOptions>().Endpoints!.ChainFor("GET", route)!
            .BuildEndpoint(RouteWarmup.Lazy).Metadata.OfType<IProducesResponseTypeMetadata>()
            .Select(x => x.StatusCode).ToArray();

    private IDictionary<string, IOpenApiResponse> swaggerResponsesFor(string route)
    {
        var document = theHost.Services.GetRequiredService<ISwaggerProvider>().GetSwagger("default");
        document.Paths.TryGetValue(route, out var item).ShouldBeTrue($"No path {route} in the OpenAPI document");
        return item!.Operations![HttpMethod.Get].Responses!;
    }

    [Fact]
    public async Task a_missing_nullable_entity_reaches_the_endpoint_as_null()
    {
        var (status, body) = await getAsync($"/entity-6620/nullable/{Guid.NewGuid()}");

        status.ShouldBe(200);
        body.ShouldBe("missing");
    }

    [Fact]
    public async Task a_nullable_entity_that_exists_reaches_the_endpoint()
    {
        var id = await storeGadgetAsync("Sprocket");

        var (status, body) = await getAsync($"/entity-6620/nullable/{id}");

        status.ShouldBe(200);
        body.ShouldBe("Sprocket");
    }

    [Fact]
    public async Task a_missing_nullable_document_reaches_the_endpoint_as_null()
    {
        // [Document] is [Entity] under Wolverine.Http.Marten's name
        var (status, body) = await getAsync($"/entity-6620/document/{Guid.NewGuid()}");

        status.ShouldBe(200);
        body.ShouldBe("missing");
    }

    [Fact]
    public async Task a_missing_non_nullable_entity_is_still_a_404()
    {
        (await getAsync($"/entity-6620/required/{Guid.NewGuid()}")).Status.ShouldBe(404);
    }

    [Fact]
    public async Task an_explicit_required_true_on_a_nullable_entity_wins()
    {
        (await getAsync($"/entity-6620/explicitly-required/{Guid.NewGuid()}")).Status.ShouldBe(404);
    }

    [Fact]
    public async Task an_explicit_required_false_on_a_non_nullable_entity_wins()
    {
        var (status, body) = await getAsync($"/entity-6620/explicitly-optional/{Guid.NewGuid()}");

        status.ShouldBe(200);
        body.ShouldBe("missing");
    }

    [Fact]
    public async Task saying_what_a_miss_does_on_a_nullable_entity_reads_as_required()
    {
        (await getAsync($"/entity-6620/on-missing/{Guid.NewGuid()}")).Status.ShouldBe(400);
    }

    [Theory]
    [InlineData("/entity-6620/nullable/{id}")]
    [InlineData("/entity-6620/document/{id}")]
    [InlineData("/entity-6620/explicitly-optional/{id}")]
    public void an_entity_that_is_not_required_describes_no_404(string route)
    {
        producesStatusCodes(route).ShouldNotContain(404);
        swaggerResponsesFor(route).ContainsKey("404").ShouldBeFalse();
    }

    [Theory]
    [InlineData("/entity-6620/required/{id}")]
    [InlineData("/entity-6620/explicitly-required/{id}")]
    public void a_required_entity_describes_the_404(string route)
    {
        producesStatusCodes(route).ShouldContain(404);
        swaggerResponsesFor(route).ContainsKey("404").ShouldBeTrue();
    }

    [Fact]
    public void saying_what_a_miss_does_describes_that_status()
    {
        var responses = swaggerResponsesFor("/entity-6620/on-missing/{id}");
        responses.ContainsKey("400").ShouldBeTrue();
        responses.ContainsKey("404").ShouldBeFalse();
    }
}

public class Gadget6620
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
}

public static class EntityNullability6620Endpoints
{
    [WolverineGet("/entity-6620/nullable/{id}")]
    public static string Nullable([Entity] Gadget6620? gadget) => gadget?.Name ?? "missing";

    [WolverineGet("/entity-6620/document/{id}")]
    public static string Document([Document] Gadget6620? gadget) => gadget?.Name ?? "missing";

    [WolverineGet("/entity-6620/required/{id}")]
    public static string Required([Entity] Gadget6620 gadget) => gadget.Name;

    [WolverineGet("/entity-6620/explicitly-required/{id}")]
    public static string ExplicitlyRequired([Entity(Required = true)] Gadget6620? gadget) => gadget?.Name ?? "missing";

    [WolverineGet("/entity-6620/explicitly-optional/{id}")]
    public static string ExplicitlyOptional([Entity(Required = false)] Gadget6620 gadget) => gadget?.Name ?? "missing";

    [WolverineGet("/entity-6620/on-missing/{id}")]
    public static string OnMissing([Entity(OnMissing = Wolverine.Persistence.OnMissing.ProblemDetailsWith400)] Gadget6620? gadget)
        => gadget?.Name ?? "missing";
}
