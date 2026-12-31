using System.Collections.Concurrent;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Sqlite;
using Wolverine.Sqlite.Transport;
using Wolverine.Tracking;

namespace SqliteTests.Transport;

public record TenantBatchItem7123(int Number);

public static class TenantBatchItem7123Handler
{
    public static TaskCompletionSource Gate { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public static ConcurrentBag<int> Handled { get; } = new();

    public static async Task Handle(TenantBatchItem7123[] items)
    {
        await Gate.Task;
        foreach (var item in items) Handled.Add(item.Number);
    }
}

/// <summary>
/// GH-7123. With a database file per tenant, the queue's listening agent sits at "sqlite://queue" and the listener of
/// each file stamps "sqlite://queue/database" onto what it receives. Batched messages were counted under that address,
/// so back pressure, which reads the queue's, counted none of them.
/// </summary>
[Collection("sqlite")]
public class batched_messages_of_tenant_files_count_7123 : SqliteContext, IAsyncLifetime
{
    private const string QueueName = "batched7123";

    private IHost _host = null!;
    private SqliteTestDatabase _main = null!;
    private SqliteTestDatabase _red = null!;
    private SqliteTestDatabase _blue = null!;

    public async ValueTask InitializeAsync()
    {
        TenantBatchItem7123Handler.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TenantBatchItem7123Handler.Handled.Clear();

        _main = Servers.CreateDatabase("sqlite_batched_7123_main");
        _red = Servers.CreateDatabase("sqlite_batched_7123_red");
        _blue = Servers.CreateDatabase("sqlite_batched_7123_blue");

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.TenantCheckPeriod = 250.Milliseconds();

                opts.PersistMessagesWithSqlite(_main.ConnectionString)
                    .RegisterStaticTenants(tenants =>
                    {
                        tenants.Register("red", _red.ConnectionString);
                        tenants.Register("blue", _blue.ConnectionString);
                    })
                    .EnableMessageTransport(x => x.AutoProvision());

                opts.ListenToSqliteQueue(QueueName).UseDurableInbox();

                opts.BatchMessagesOf<TenantBatchItem7123>(x =>
                {
                    x.BatchSize = 5;
                    x.TriggerTime = 50.Milliseconds();
                });

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(TenantBatchItem7123Handler));
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        TenantBatchItem7123Handler.Gate.TrySetResult();
        await _host.StopAsync();
        _host.Dispose();

        _main.Dispose();
        _red.Dispose();
        _blue.Dispose();
    }

    [Fact]
    public async Task a_tenant_files_listener_resolves_to_the_queue_listener()
    {
        var runtime = _host.GetRuntime();
        var transport = runtime.Options.Transports.OfType<SqliteTransport>().Single();
        var bare = SqliteQueue.ToUri(QueueName, null);

        var stores = runtime.Stores.Main.As<MultiTenantedMessageStore>();
        foreach (var tenant in new[] { "red", "blue" })
        {
            var store = await stores.Source.FindAsync(tenant);
            transport.TryResolveListenerAddress(SqliteQueue.ToUri(QueueName, store.Name)).ShouldBe(bare);
        }

        transport.TryResolveListenerAddress(bare).ShouldBeNull();
    }

    [Fact]
    public async Task batched_messages_of_a_tenant_count_for_back_pressure()
    {
        var runtime = _host.GetRuntime();
        var bare = SqliteQueue.ToUri(QueueName, null);
        var agent = runtime.Endpoints.FindListeningAgent(bare).ShouldNotBeNull();

        var endpoint = _host.MessageBus().EndpointFor(bare);
        for (var i = 0; i < 12; i++)
        {
            await endpoint.SendAsync(new TenantBatchItem7123(i), new DeliveryOptions { TenantId = i % 2 == 0 ? "red" : "blue" });
        }

        // Before the fix this stayed at 0: the members counted under the address of each file's listener
        var counted = await Poll(30.Seconds(),
            () => runtime.As<WolverineRuntime>().BatchingPendingCounts.PendingFor(bare) == 12);
        counted.ShouldBeTrue(
            $"Expected 12 batched messages counted for {bare}, but saw {runtime.As<WolverineRuntime>().BatchingPendingCounts.PendingFor(bare)}");
        agent.QueueCount.ShouldBeGreaterThanOrEqualTo(12);

        TenantBatchItem7123Handler.Gate.SetResult();

        (await Poll(30.Seconds(), () => TenantBatchItem7123Handler.Handled.Count == 12)).ShouldBeTrue();
        (await Poll(10.Seconds(), () => runtime.As<WolverineRuntime>().BatchingPendingCounts.PendingFor(bare) == 0))
            .ShouldBeTrue();
    }

    private static async Task<bool> Poll(TimeSpan timeout, Func<bool> condition)
    {
        using var cts = new CancellationTokenSource(timeout);
        while (!cts.IsCancellationRequested)
        {
            if (condition()) return true;
            await Task.Delay(100.Milliseconds());
        }

        return condition();
    }
}
