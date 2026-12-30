using Alba;
using IntegrationTests;
using JasperFx;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;
using Npgsql;
using Shouldly;
using Swashbuckle.AspNetCore.Swagger;
using Weasel.Core;
using Weasel.Postgresql;
using Weasel.Postgresql.Tables;
using Wolverine.Attributes;
using Wolverine.EntityFrameworkCore;
using Wolverine.Marten;
using WolverineWebApi;

namespace Wolverine.Http.Tests;

/// <summary>
/// GH-6571. Under <c>AutoApplyTransactions()</c>, a GET (or QUERY) that only reads used to get a
/// <c>SaveChangesAsync</c>, the outbox flush, the conflict catch blocks and a 409 in its OpenAPI description, all for
/// a request with nothing to commit. A read with no cascades, side effects, storage actions or message bus is now left
/// out of the transaction; anything that writes keeps it. The host uses the 7.0 default conflict mapping.
/// </summary>
public class read_only_endpoints_skip_auto_applied_transactions_6571 : IAsyncLifetime
{
    private IAlbaHost theHost = null!;
    private OpenApiDocument theDocument = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Services.AddMarten(opts =>
        {
            opts.Connection(Servers.PostgresConnectionString);
            opts.DatabaseSchemaName = "read_only_6571";
        }).IntegrateWithWolverine().UseLightweightSessions();

        builder.Services.AddDbContextWithWolverineIntegration<ItemsDbContext>(x =>
            x.UseNpgsql(Servers.PostgresConnectionString));

        builder.Host.UseWolverine(opts =>
        {
            opts.ApplicationAssembly = typeof(ReadOnlyEndpoints6571).Assembly;
            opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(ReadOnlyDocumentRead6571Handler));
            opts.Policies.AutoApplyTransactions();
        });

        builder.Services.AddWolverineHttp();
        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddSwaggerGen(x =>
            x.SwaggerDoc("default", new OpenApiInfo { Title = "GH-6571", Version = "default" }));

        theHost = await AlbaHost.For(builder, app =>
        {
            app.MapWolverineEndpoints(opts =>
                opts.CustomizeHttpEndpointDiscovery(q =>
                {
                    q.Excludes.WithCondition("Not the GH-6571 endpoints", type => type != typeof(ReadOnlyEndpoints6571));
                    q.Includes.WithCondition("The GH-6571 endpoints", type => type == typeof(ReadOnlyEndpoints6571));
                }));
        });

        theDocument = theHost.Services.GetRequiredService<ISwaggerProvider>().GetSwagger("default");

        // The EF Core endpoint really runs its query, and nothing else in this host creates the table
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        var table = new Table("items");
        table.AddColumn<Guid>("Id").AsPrimaryKey();
        table.AddColumn<string>("Name");
        await table.ApplyChangesAsync(conn);
    }

    async ValueTask IAsyncDisposable.DisposeAsync()
    {
        if (theHost != null)
        {
            await theHost.StopAsync();
            theHost.Dispose();
        }
    }

    private HttpChain chainFor(string method, string route)
        => theHost.Services.GetRequiredService<WolverineHttpOptions>().Endpoints!.ChainFor(method, route)!;

    private async Task<string> generatedSourceFor(string route, string url)
    {
        // Compile the chain the way production does, with a real request
        await theHost.Scenario(x =>
        {
            x.Get.Url(url);
            x.IgnoreStatusCode();
        });

        var source = chainFor("GET", route).SourceCode;
        source.ShouldNotBeNull();
        return source;
    }

    private void documentsA409(HttpMethod method, string route, bool expected)
    {
        theDocument.Paths.TryGetValue(route, out var item).ShouldBeTrue($"No path {route} in the OpenAPI document");
        var responses = item!.Operations![method].Responses!;

        responses.ContainsKey("409").ShouldBe(expected,
            expected
                ? $"{method} {route} can lose a concurrency race, so the document must advertise the 409"
                : $"{method} {route} commits nothing, so the document must not advertise a 409");

        if (expected)
        {
            (responses["409"].Content?.ContainsKey("application/problem+json") ?? false).ShouldBeTrue();
        }
    }

    private IProducesResponseTypeMetadata[] producesFor(string method, string route)
        => chainFor(method, route).BuildEndpoint(RouteWarmup.Lazy).Metadata.OfType<IProducesResponseTypeMetadata>()
            .ToArray();

    [Theory]
    [InlineData("/read-only-6571/{id}")]
    [InlineData("/read-only-6571/ef/{id}")]
    public void a_read_only_get_is_not_transactional(string route)
    {
        var chain = chainFor("GET", route);
        chain.IsSideEffectFreeRead().ShouldBeTrue();
        chain.IsTransactional.ShouldBeFalse();
    }

    [Fact]
    public async Task a_read_only_marten_get_commits_and_flushes_nothing()
    {
        var source = await generatedSourceFor("/read-only-6571/{id}", $"/read-only-6571/{Guid.NewGuid()}");

        source.ShouldNotContain("SaveChangesAsync");
        source.ShouldNotContain("FlushOutgoingMessages");
        source.ShouldNotContain("ConcurrencyException");
    }

    [Fact]
    public async Task a_read_only_ef_core_get_commits_and_flushes_nothing()
    {
        var source = await generatedSourceFor("/read-only-6571/ef/{id}", $"/read-only-6571/ef/{Guid.NewGuid()}");

        source.ShouldNotContain("SaveChangesAsync");
        source.ShouldNotContain("FlushOutgoingMessages");
        source.ShouldNotContain("ConcurrencyException");
    }

    [Theory]
    [InlineData("/read-only-6571/{id}")]
    [InlineData("/read-only-6571/ef/{id}")]
    public void a_read_only_get_advertises_no_409(string route)
    {
        producesFor("GET", route).ShouldNotContain(x => x.StatusCode == 409);
        documentsA409(HttpMethod.Get, route, false);
    }

    [Theory]
    [InlineData("/read-only-6571/{id}/cascade")]
    [InlineData("/read-only-6571/{id}/side-effect")]
    [InlineData("/read-only-6571/{id}/bus")]
    [InlineData("/read-only-6571/{id}/transactional")]
    public void a_get_that_writes_keeps_the_transaction_and_the_409(string route)
    {
        // [Transactional] on a read opts in on its own; the other three are not reads at all
        var chain = chainFor("GET", route);
        chain.IsSideEffectFreeRead().ShouldBe(route.EndsWith("/transactional"));
        chain.IsTransactional.ShouldBeTrue();

        producesFor("GET", route).ShouldContain(x => x.StatusCode == 409);
        documentsA409(HttpMethod.Get, route, true);
    }

    [Fact]
    public async Task a_get_returning_a_cascade_still_commits_and_flushes()
    {
        var source = await generatedSourceFor("/read-only-6571/{id}/cascade",
            $"/read-only-6571/{Guid.NewGuid()}/cascade");

        source.ShouldContain("SaveChangesAsync");
        source.ShouldContain("ConcurrencyException");
    }

    [Fact]
    public async Task a_get_returning_a_side_effect_still_commits()
    {
        var source = await generatedSourceFor("/read-only-6571/{id}/side-effect",
            $"/read-only-6571/{Guid.NewGuid()}/side-effect");

        source.ShouldContain("SaveChangesAsync");
    }

    [Fact]
    public void a_write_keeps_the_transaction_and_the_409()
    {
        chainFor("POST", "/read-only-6571").IsTransactional.ShouldBeTrue();
        documentsA409(HttpMethod.Post, "/read-only-6571", true);
    }
}

public class ReadOnlyDocument6571
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
}

public record ReadOnlyDocumentRead6571(Guid Id);

public record ItemView6571(Guid Id, string Name);

public static class ReadOnlyEndpoints6571
{
    // Reads only: no transaction
    [WolverineGet("/read-only-6571/{id}")]
    public static Task<ReadOnlyDocument6571?> Get(Guid id, IDocumentSession session)
        => session.LoadAsync<ReadOnlyDocument6571>(id);

    // EF Core, reads only: no transaction either
    [WolverineGet("/read-only-6571/ef/{id}")]
    public static async Task<ItemView6571?> GetItem(Guid id, ItemsDbContext db)
    {
        var item = await db.Items.FindAsync(id);
        return item == null ? null : new ItemView6571(item.Id, item.Name);
    }

    // A cascaded message needs the outbox, so this GET keeps the transaction
    [WolverineGet("/read-only-6571/{id}/cascade")]
    public static async Task<(ReadOnlyDocument6571?, ReadOnlyDocumentRead6571)> GetAndCascade(Guid id,
        IDocumentSession session)
    {
        return (await session.LoadAsync<ReadOnlyDocument6571>(id), new ReadOnlyDocumentRead6571(id));
    }

    // A side effect is a write, so this GET keeps the transaction
    [WolverineGet("/read-only-6571/{id}/side-effect")]
    public static (string, IMartenOp) GetWithSideEffect(Guid id, IDocumentSession session)
        => ("stored", MartenOps.Store(new ReadOnlyDocument6571 { Id = id, Name = "stored by a GET" }));

    // Taking the message bus may publish, so this GET keeps the transaction
    [WolverineGet("/read-only-6571/{id}/bus")]
    public static Task<ReadOnlyDocument6571?> GetWithBus(Guid id, IDocumentSession session, IMessageBus bus)
        => session.LoadAsync<ReadOnlyDocument6571>(id);

    // [Transactional] still opts a read back in
    [WolverineGet("/read-only-6571/{id}/transactional")]
    [Transactional]
    public static Task<ReadOnlyDocument6571?> GetTransactional(Guid id, IDocumentSession session)
        => session.LoadAsync<ReadOnlyDocument6571>(id);

    // A write is unchanged
    [WolverinePost("/read-only-6571")]
    public static Guid Post(ReadOnlyDocument6571 document, IDocumentSession session)
    {
        session.Store(document);
        return document.Id;
    }
}

public static class ReadOnlyDocumentRead6571Handler
{
    public static void Handle(ReadOnlyDocumentRead6571 message)
    {
        // Nothing to do; the cascade is what makes the GET transactional
    }
}
