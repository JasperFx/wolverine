using Alba;
using IntegrationTests;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.Events;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Wolverine.Attributes;
using Wolverine.Marten;
using Wolverine.Middleware;
using Xunit;

namespace Wolverine.Http.Tests.CommitFailures;

public class on_commit_failed_startup_checks
{
    [Fact]
    public async Task an_endpoint_with_on_commit_failed_and_no_transaction_is_refused_at_startup()
    {
        var builder = WebApplication.CreateBuilder([]);
        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Discovery.DisableConventionalDiscovery();
            opts.Discovery.IncludeAssembly(typeof(on_commit_failed_startup_checks).Assembly);
        });
        builder.Services.AddWolverineHttp();

        var e = await Should.ThrowAsync<InvalidWolverineMiddlewareException>(async () =>
        {
            await using var host = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
                opts.CustomizeHttpEndpointDiscovery(q =>
                {
                    q.Includes.WithCondition("The endpoint under test",
                        type => type == typeof(OnCommitFailedWithoutATransactionEndpoint));
                    q.Excludes.WithCondition("Not the endpoint under test",
                        type => type != typeof(OnCommitFailedWithoutATransactionEndpoint));
                })));
        });

        e.Message.ShouldContain("does not commit a transaction");
        e.Message.ShouldContain(nameof(OnCommitFailedWithoutATransactionEndpoint));
    }

    // A Marten host with AutoApplyTransactions(), mapping only the given endpoint type
    private static WebApplicationBuilder martenBuilder()
    {
        var builder = WebApplication.CreateBuilder([]);
        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.MediatorOnly;
            opts.Discovery.DisableConventionalDiscovery();
            opts.Discovery.IncludeAssembly(typeof(on_commit_failed_startup_checks).Assembly);
            opts.Policies.AutoApplyTransactions();
        });

        builder.Services.AddMarten(m =>
        {
            m.Connection(Servers.PostgresConnectionString);
            m.DatabaseSchemaName = "on_commit_failed_checks";
            m.DisableNpgsqlLogging = true;
        }).IntegrateWithWolverine();

        builder.Services.AddWolverineHttp();
        return builder;
    }

    private static async Task<IAlbaHost> startAsync(WebApplicationBuilder builder, Type endpointType)
    {
        return await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
            opts.CustomizeHttpEndpointDiscovery(q =>
            {
                q.Includes.WithCondition("The endpoint under test", type => type == endpointType);
                q.Excludes.WithCondition("Not the endpoint under test", type => type != endpointType);
            })));
    }

    [Fact]
    public async Task a_read_only_get_with_its_own_on_commit_failed_is_refused_at_startup()
    {
        // GH-6571 leaves a GET that changes nothing out of AutoApplyTransactions(), even with a session, so there is no
        // commit for its OnCommitFailed to catch a failure of
        var e = await Should.ThrowAsync<InvalidWolverineMiddlewareException>(async () =>
        {
            await using var host = await startAsync(martenBuilder(), typeof(ReadOnlyGetWithOnCommitFailedEndpoint));
        });

        e.Message.ShouldContain("does not commit a transaction");
        e.Message.ShouldContain("GET or QUERY endpoint that changes nothing");
        e.Message.ShouldContain(nameof(ReadOnlyGetWithOnCommitFailedEndpoint));
    }

    [Fact]
    public async Task a_transactional_get_keeps_its_on_commit_failed()
    {
        // [Transactional] still applies to a read, and then OnCommitFailed has a commit to catch
        await using var host = await startAsync(martenBuilder(), typeof(TransactionalGetWithOnCommitFailedEndpoint));

        var graph = host.Services.GetRequiredService<WolverineHttpOptions>().Endpoints!;
        var chain = graph.ChainFor("GET", "/commit-failures/checks/transactional-read")!;
        chain.IsTransactional.ShouldBeTrue();
        ((ICodeFile)chain).InitializeSynchronously(graph.Rules, graph, host.Services);
        chain.SourceCode!.ShouldContain("TransactionalGetWithOnCommitFailedEndpoint.OnCommitFailed(");
    }

    [Fact]
    public async Task an_on_commit_failed_that_does_not_fit_a_sibling_endpoint_names_the_method_and_the_endpoint()
    {
        // GH-6554. An OnCommitFailed method on an endpoint class applies to every endpoint in it, like Before or
        // OnException, and a parameter a sibling cannot supply gets the same error
        HandlerClassMiddlewareMismatchException? ex = null;
        string message;

        try
        {
            await using var host = await startAsync(martenBuilder(), typeof(MismatchedOnCommitFailedEndpoints));
            var result = await host.Scenario(x =>
            {
                x.Post.Json(new PlaceCheckOrder("O-1")).ToUrl("/commit-failures/checks/orders");
                x.StatusCodeShouldBe(500);
            });
            message = await result.ReadAsTextAsync();
        }
        catch (HandlerClassMiddlewareMismatchException e)
        {
            ex = e;
            message = e.Message;
        }

        message.ShouldContain("MismatchedOnCommitFailedEndpoints.OnCommitFailed(ConcurrencyException, CancelCheckOrder)");
        message.ShouldContain("MismatchedOnCommitFailedEndpoints.Place(PlaceCheckOrder, IDocumentSession)");
        message.ShouldContain("one handler or endpoint per class");

        if (ex != null)
        {
            ex.MiddlewareMethod.Name.ShouldBe(nameof(MismatchedOnCommitFailedEndpoints.OnCommitFailed));
            ex.HandlerType.ShouldBe(typeof(MismatchedOnCommitFailedEndpoints));
        }
    }
}

[WolverineIgnore]
public static class ReadOnlyGetWithOnCommitFailedEndpoint
{
    [WolverineGet("/commit-failures/checks/read")]
    public static string Get(IDocumentSession session) => "read";

    public static void OnCommitFailed(ConcurrencyException e)
    {
    }
}

[WolverineIgnore]
public static class TransactionalGetWithOnCommitFailedEndpoint
{
    [Transactional]
    [WolverineGet("/commit-failures/checks/transactional-read")]
    public static string Get(IDocumentSession session) => "read";

    public static void OnCommitFailed(ConcurrencyException e)
    {
    }
}

public record PlaceCheckOrder(string OrderId);

public record CancelCheckOrder(string OrderId);

[WolverineIgnore]
public static class MismatchedOnCommitFailedEndpoints
{
    [WolverinePost("/commit-failures/checks/orders")]
    [EmptyResponse]
    public static void Place(PlaceCheckOrder command, IDocumentSession session)
    {
    }

    [WolverinePost("/commit-failures/checks/orders/cancel")]
    [EmptyResponse]
    public static void Cancel(CancelCheckOrder command, IDocumentSession session)
    {
    }

    // Written for Cancel, but applied to Place too, where nothing can supply a CancelCheckOrder
    public static void OnCommitFailed(ConcurrencyException e, CancelCheckOrder command)
    {
    }
}
