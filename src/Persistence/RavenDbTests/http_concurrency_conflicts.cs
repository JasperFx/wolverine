using Alba;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Raven.Client.Documents.Session;
using Raven.Client.Exceptions;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Http;
using Wolverine.Http.Runtime;
using Wolverine.RavenDb;

namespace RavenDbTests;

[Collection("raven")]
public class http_concurrency_conflicts(DatabaseFixture fixture)
{
    [Fact]
    public async Task a_rejected_insert_answers_the_advertised_409_problem()
    {
        using var store = fixture.StartRavenStore();
        var builder = WebApplication.CreateBuilder([]);
        builder.Host.UseWolverine(opts =>
        {
            opts.Discovery.DisableConventionalDiscovery();
            opts.Services.AddSingleton(store);
            opts.UseRavenDbPersistence();
            opts.Policies.AutoApplyTransactions();
            opts.Durability.Mode = DurabilityMode.Solo;
        });
        builder.Services.AddWolverineHttp();

        await using var host = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
            opts.CustomizeHttpEndpointDiscovery(q =>
            {
                q.Includes.WithCondition("The team endpoint", type => type == typeof(CreateRavenTeamEndpoint));
                q.Excludes.WithCondition("Only the team endpoint", type => type != typeof(CreateRavenTeamEndpoint));
            })));

        const string route = "/raven/teams";
        var endpoint = host.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>().Single(x => x.RoutePattern.RawText == route);
        var conflict = endpoint.Metadata.OfType<IProducesResponseTypeMetadata>().Single(x => x.StatusCode == 409);
        conflict.Type.ShouldBe(typeof(ProblemDetails));
        conflict.ContentTypes.ShouldContain("application/problem+json");

        await host.Scenario(x =>
        {
            x.Post.Url(route);
            x.StatusCodeShouldBeOk();
        });

        var result = await host.Scenario(x =>
        {
            x.Post.Url(route);
            x.StatusCodeShouldBe(409);
            x.ContentTypeShouldBe("application/problem+json");
        });

        var problem = await result.ReadAsJsonAsync<ProblemDetails>();
        problem!.Status.ShouldBe(409);
        problem.Title.ShouldBe("Conflict");
    }

    [Fact]
    public void a_cluster_concurrency_failure_and_an_aggregate_of_conflicts_are_conflicts()
    {
        var cluster = new ClusterTransactionConcurrencyException("cluster transaction conflict");
        var nested = new AggregateException(new ConcurrencyException("stale document"), new AggregateException(cluster));

        ConflictMapping.IsConflict(cluster).ShouldBeTrue();
        ConflictMapping.IsConflict(nested).ShouldBeTrue();
        ConflictMapping.IsConflict(new AggregateException(nested, new InvalidOperationException())).ShouldBeFalse();
    }
}

[WolverineIgnore]
public static class CreateRavenTeamEndpoint
{
    [WolverinePost("/raven/teams")]
    public static async Task<string> Post(IAsyncDocumentSession session, CancellationToken token)
    {
        // An empty change vector requires the document to be new when the transaction commits.
        const string id = "teams/1";
        await session.StoreAsync(new Team { Id = id }, string.Empty, id, token);
        return id;
    }
}
