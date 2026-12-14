using Alba;
using JasperFx;
using Microsoft.AspNetCore.Builder;
using Shouldly;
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
}
