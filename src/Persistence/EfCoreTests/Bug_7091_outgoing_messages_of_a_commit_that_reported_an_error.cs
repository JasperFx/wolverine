using System.Collections.Concurrent;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using SharedPersistenceModels.Items;
using Shouldly;
using Wolverine;
using Wolverine.EntityFrameworkCore;
using Wolverine.SqlServer;
using Wolverine.Tracking;

namespace EfCoreTests;

/// <summary>
/// GH-7091. The outgoing half of GH-5410. When the inbox can say that a DbContext's commit applied, GH-5410 finishes the
/// message as a success and its outgoing messages go out. When it cannot, as for a message that was invoked and never
/// had an inbox row, or when the check fails on the same broken network, the attempt fails, and the outgoing messages
/// the commit stored used to wait in the outbox, owned by this live node, for the stale outbox sweep an hour later.
/// </summary>
public class Bug_7091_outgoing_messages_of_a_commit_that_reported_an_error : IAsyncLifetime
{
    public ValueTask InitializeAsync()
    {
        CommittedThenThrowsInterceptor.ThrowAfterNextCommit = false;
        AmbiguousInvocationHandler.Executions.Clear();
        AmbiguousInvocationHandler.Received.Clear();
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        CommittedThenThrowsInterceptor.ThrowAfterNextCommit = false;
        SqlConnection.ClearAllPools();
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task the_cascaded_messages_of_an_inline_invocation_are_delivered_once()
    {
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.ScheduledJobPollingTime = 500.Milliseconds();

                opts.Services.AddDbContextWithWolverineIntegration<CleanDbContext>(x =>
                    x.UseSqlServer(Servers.SqlServerConnectionString)
                        .AddInterceptors(new CommittedThenThrowsInterceptor()));

                opts.UseSqlServerPersistenceAndTransport(Servers.SqlServerConnectionString, "gh7091");
                opts.UseEntityFrameworkCoreTransactions();
                opts.Policies.AutoApplyTransactions();
                opts.Policies.UseDurableLocalQueues();
                opts.Policies.UseDurableOutboxOnAllSendingEndpoints();
                opts.Policies.UseDurableInboxOnAllListeners();

                opts.PublishMessage<AmbiguousInvocationHop>().ToSqlServerQueue("gh7091");
                opts.ListenToSqlServerQueue("gh7091");

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(AmbiguousInvocationHandler));

                opts.UseEntityFrameworkCoreWolverineManagedMigrations();
                opts.Services.AddResourceSetupOnStartup(StartupAction.ResetState);
            }).StartAsync(TestContext.Current.CancellationToken);

        var command = new AmbiguousInvocation(Guid.NewGuid());
        await Should.ThrowAsync<AmbiguousCommitException>(() => host.MessageBus()
            .InvokeAsync(command, TestContext.Current.CancellationToken));

        string[] expected = ["hop 1", "hop 2", "local"];

        var storage = host.GetRuntime().Storage;
        var deadline = DateTimeOffset.UtcNow.Add(20.Seconds());
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (AmbiguousInvocationHandler.Received.Count >= expected.Length &&
                (await storage.Admin.FetchCountsAsync()).Outgoing == 0) break;

            await Task.Delay(100.Milliseconds(), TestContext.Current.CancellationToken);
        }

        AmbiguousInvocationHandler.Received.Order().ShouldBe(expected);
        (await storage.Admin.FetchCountsAsync()).Outgoing.ShouldBe(0);
        AmbiguousInvocationHandler.Executions.Count(x => x == command.Id).ShouldBe(1);

        await host.StopAsync(TestContext.Current.CancellationToken);
    }
}

public record AmbiguousInvocation(Guid Id);

public record AmbiguousInvocationHop(string Name);

public record AmbiguousInvocationLocalHop(string Name);

public static class AmbiguousInvocationHandler
{
    public static readonly ConcurrentBag<Guid> Executions = new();
    public static readonly ConcurrentBag<string> Received = new();

    public static OutgoingMessages Handle(AmbiguousInvocation message, CleanDbContext dbContext)
    {
        Executions.Add(message.Id);
        dbContext.Items.Add(new Item { Id = message.Id, Name = "committed once" });
        CommittedThenThrowsInterceptor.ThrowAfterNextCommit = true;

        return
        [
            new AmbiguousInvocationHop("hop 1"),
            new AmbiguousInvocationHop("hop 2"),
            new AmbiguousInvocationLocalHop("local")
        ];
    }

    public static void Handle(AmbiguousInvocationHop message) => Received.Add(message.Name);

    public static void Handle(AmbiguousInvocationLocalHop message) => Received.Add(message.Name);
}
