using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using Wolverine.Tracking;
using Wolverine.Transports.Tcp;
using Wolverine.Util;
using Xunit;

namespace MessageStoreUpgrade;

/// <summary>
/// GH-6209. What every upgrade test needs: a fresh store, the 6.x seeder against it, and 7.0 hosts started on it
/// </summary>
public abstract class UpgradeTestContext : IAsyncLifetime
{
    private readonly List<IHost> _hosts = [];

    protected UpgradeTestContext(UpgradeStore store)
    {
        Store = store;
    }

    protected UpgradeStore Store { get; }

    /// <summary>The TCP endpoint the 6.x outbox rows are addressed to, which the 7.0 host listens on</summary>
    protected int OutboundPort { get; } = PortFinder.GetAvailablePort();

    protected static CancellationToken Token => TestContext.Current.CancellationToken;

    protected static void Log(string message) => TestContext.Current.TestOutputHelper?.WriteLine(message);

    public async ValueTask InitializeAsync()
    {
        UpgradeHandler.Handled.Clear();
        await Store.ResetAsync();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var host in _hosts.ToArray())
        {
            await stopAsync(host);
        }
    }

    protected Task<SeedResult> seedWith6xAsync(params string[] extra)
    {
        return Wolverine6Seeder.SeedAsync(Store.Name, Store.ConnectionString, Store.Schema, OutboundPort, extra);
    }

    protected Task<SeedResult> restart6xNodeAsync(params string[] extra)
    {
        return Wolverine6Seeder.RestartAsync(Store.Name, Store.ConnectionString, Store.Schema, OutboundPort, extra);
    }

    /// <summary>A 7.0 node with the default settings, which migrates the store on startup</summary>
    protected async Task<IHost> start7xAsync(Action<WolverineOptions>? configure = null)
    {
        var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "UpgradeTests";
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(UpgradeHandler));

                opts.PublishMessage<UpgradeReminder>().ToLocalQueue(UpgradeNames.LocalQueue);
                opts.PublishMessage<UpgradeNotice>().ToLocalQueue(UpgradeNames.LocalQueue);
                opts.LocalQueue(UpgradeNames.LocalQueue).UseDurableInbox();

                // The 6.x outbox rows are addressed to this endpoint, and this node receives them
                opts.PublishMessage<UpgradeOutbound>().ToPort(OutboundPort).UseDurableOutbox();
                opts.ListenAtPort(OutboundPort).UseDurableInbox();

                opts.Durability.ScheduledJobFirstExecution = 0.Seconds();
                opts.Durability.ScheduledJobPollingTime = 1.Seconds();

                Store.ConfigurePersistence(opts);
                configure?.Invoke(opts);
            }).StartAsync(Token);

        _hosts.Add(host);
        return host;
    }

    protected async Task stopAsync(IHost host)
    {
        if (!_hosts.Remove(host)) return;
        await host.StopAsync();
        host.Dispose();
    }

    protected static IScheduledMessages scheduledMessages(IHost host) => host.GetRuntime().Storage.ScheduledMessages;

    protected static async Task<ScheduledMessageSummary?> findScheduledAsync(IHost host, Guid id)
    {
        var results = await scheduledMessages(host).QueryAsync(new ScheduledMessageQuery { MessageIds = [id] }, Token);
        return results.Messages.SingleOrDefault();
    }

    /// <summary>Every scheduled message due more than an hour from now, which leaves out the one the seeder makes due</summary>
    protected static async Task<Guid[]> allScheduledAsync(IHost host)
    {
        var results = await scheduledMessages(host).QueryAsync(
            new ScheduledMessageQuery { PageSize = 1000, ExecutionTimeFrom = DateTimeOffset.UtcNow.AddHours(1) }, Token);
        return results.Messages.Select(x => x.Id).ToArray();
    }

    private static readonly string[] SevenAdditions =
    [
        $"{UpgradeStore.Inbox}.group_id",
        $"{UpgradeStore.Inbox}.timestamp",
        $"{UpgradeStore.Outbox}.timestamp",
        $"{UpgradeStore.DeadLetters}.saga_id",
        $"{UpgradeStore.DeadLetters}.tag",
        $"{UpgradeStore.DeadLetters}.expires",
        $"{UpgradeStore.Nodes}.load_factor"
    ];

    private static readonly string[] SevenIndexes =
    [
        $"{UpgradeStore.Inbox}.{UpgradeStore.GroupIdIndex}",
        $"{UpgradeStore.Outbox}.idx_wolverine_outgoing_envelopes_stale"
    ];

    protected static void theSevenAdditionsAreThere(SchemaSnapshot snapshot)
    {
        foreach (var addition in SevenAdditions)
        {
            var (table, column) = (addition.Split('.')[0], addition.Split('.')[1]);
            snapshot[table].Columns.ContainsKey(column).ShouldBeTrue($"{addition} is missing");
        }

        foreach (var addition in SevenIndexes)
        {
            var (table, index) = (addition.Split('.')[0], addition.Split('.')[1]);
            snapshot[table].Indexes.ContainsKey(index).ShouldBeTrue($"{addition} is missing");
        }
    }

    protected static string[] theSevenAdditionsMissingFrom(SchemaSnapshot snapshot)
    {
        return SevenAdditions.Where(x => !snapshot[x.Split('.')[0]].Columns.ContainsKey(x.Split('.')[1]))
            .Concat(SevenIndexes.Where(x => !snapshot[x.Split('.')[0]].Indexes.ContainsKey(x.Split('.')[1])))
            .ToArray();
    }

}
