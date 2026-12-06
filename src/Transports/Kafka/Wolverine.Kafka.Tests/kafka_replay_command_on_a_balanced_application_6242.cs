using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Wolverine.ComplianceTests;
using Wolverine.Kafka.Internals;
using Wolverine.Postgresql;
using Wolverine.Runtime.Agents;
using Wolverine.Tracking;

namespace Wolverine.Kafka.Tests;

/// <summary>
/// GH-6242. kafka-replay starts the application's host beside the running application, with its external listeners
/// disabled. Under DurabilityMode.Balanced that host joined the cluster as a full node, so the leader moved agents onto
/// it for as long as the replay ran, exclusive listeners among them, and moved them back when it stopped. The command's
/// host now joins as a node that runs no workload: it is registered and heartbeats, so the cluster's orphan sweep leaves
/// its own inbox and outbox rows alone, but the leader never assigns it anything and it never leads.
/// </summary>
public class kafka_replay_command_on_a_balanced_application_6242 : IAsyncLifetime
{
    private const string Schema = "kafka_replay_balanced_6242";

    private readonly string _replayTopic = "replay-6242-" + Guid.NewGuid().ToString("N");
    private readonly string[] _exclusiveTopics =
        Enumerable.Range(0, 4).Select(i => $"exclusive-6242-{i}-" + Guid.NewGuid().ToString("N")).ToArray();
    private readonly string _group = "group-6242-" + Guid.NewGuid().ToString("N");

    public async ValueTask InitializeAsync()
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await conn.DropSchemaAsync(Schema);
        await conn.CloseAsync();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private void configure(WolverineOptions opts)
    {
        opts.ServiceName = "KafkaReplayBalanced6242";

        opts.Durability.Mode = DurabilityMode.Balanced;
        opts.Durability.HealthCheckPollingTime = 1.Seconds();
        opts.Durability.CheckAssignmentPeriod = 1.Seconds();
        opts.Durability.NodeReassignmentPollingTime = 1.Seconds();
        opts.Durability.FirstHealthCheckExecution = 250.Milliseconds();

        opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, Schema);

        opts.UseKafka(KafkaContainerFixture.ConnectionString).AutoProvision();
        opts.PublishMessage<GatedReplayMessage6242>().ToKafkaTopic(_replayTopic).SendInline();

        // Exclusive listeners: one node of the cluster at a time runs each of them, as an agent the leader assigns.
        // Four, so a second full node joining the cluster is given half of them
        foreach (var topic in _exclusiveTopics)
        {
            opts.ListenToKafkaTopic(topic)
                .ListenWithStrictOrdering()
                .ConfigureConsumer(x => x.GroupId = _group);
        }

        opts.Services.AddSingleton<ReplayGate6242>();
        opts.Discovery.DisableConventionalDiscovery().IncludeType<GatedReplayHandler6242>();
    }

    private static Uri[] exclusiveListenerAgents(IHost host)
    {
        return host.RunningAgents().Where(x => x.Scheme == ExclusiveListenerFamily.SchemeName).OrderBy(x => x.ToString())
            .ToArray();
    }

    private async Task<IHost> startTheRunningApplicationAsync()
    {
        var app = await Host.CreateDefaultBuilder().UseWolverine(configure).StartAsync();

        (await app.WaitUntilAssumesLeadershipAsync(30.Seconds())).ShouldBeTrue();

        // The leader runs every exclusive listener, alone
        var deadline = DateTimeOffset.UtcNow.Add(30.Seconds());
        while (exclusiveListenerAgents(app).Length < _exclusiveTopics.Length && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(100);
        }

        exclusiveListenerAgents(app).Length.ShouldBe(_exclusiveTopics.Length);

        // A record for the replay to find
        await app.SendAsync(new GatedReplayMessage6242 { Id = "gated" });

        return app;
    }

    /// <summary>
    /// Runs kafka-replay beside <paramref name="app" />. The replayed handler holds the replay open until
    /// <paramref name="whileReplaying" /> returns, so the cluster has as long as it needs to assign the command's node.
    /// </summary>
    private async Task<KafkaReplayResult> replayBesideAsync(IHost app, Func<IHost, Task> whileReplaying)
    {
        using var command = Host.CreateDefaultBuilder().UseWolverine(configure).Build();
        var gate = command.Services.GetRequiredService<ReplayGate6242>();

        var replay = KafkaReplayCommand.ReplayAsync(command, new KafkaReplayRequest { Topic = _replayTopic }, null,
            TestContext.Current.CancellationToken);

        try
        {
            await gate.Entered.Task.WaitAsync(60.Seconds(), TestContext.Current.CancellationToken);
            await whileReplaying(command);
        }
        finally
        {
            gate.Release.TrySetResult();
        }

        return await replay;
    }

    [Fact]
    public async Task the_command_takes_no_agents_and_starts_no_exclusive_listener()
    {
        using var app = await startTheRunningApplicationAsync();

        var result = await replayBesideAsync(app, async command =>
        {
            var commandNode = command.GetRuntime().Options.Durability.AssignedNodeNumber;

            // Long enough for the leader to notice a new node and rebalance onto it, at a 1 second assignment period
            var observed = await observeAsync(command, 10.Seconds(), () =>
                app.GetRuntime().NodeController!.LastAssignments?.AllAgents
                    .Where(x => x.AssignedNode?.AssignedId == commandNode)
                    .Select(x => x.Uri) ?? []);

            // The leader assigned the command's node nothing, and the command ran nothing
            observed.AssignedByTheLeader.ShouldBeEmpty();
            observed.RunningAgents.ShouldBeEmpty();
            observed.ExclusiveListeners.ShouldBeEmpty();

            // Registered, so its number is live and the cluster's orphan sweep leaves its rows alone, but as a node
            // that runs no workload and does not lead
            var nodes = await app.GetRuntime().Storage.Nodes.LoadAllNodesAsync(CancellationToken.None);
            var self = nodes.Single(x => x.AssignedNodeNumber == commandNode);
            self.Workloads.ShouldBe(NodeWorkloads.None);
            self.ActiveAgents.ShouldBeEmpty();
            self.IsLeader().ShouldBeFalse();
        });

        result.RecordsReplayed.ShouldBe(1);
    }

    [Fact]
    public async Task the_command_does_not_take_over_when_the_running_application_stops()
    {
        var app = await startTheRunningApplicationAsync();

        try
        {
            await replayBesideAsync(app, async command =>
            {
                // A deploy or a restart of the running application while a long replay runs. The leadership and every
                // exclusive listener come free, and the command's process is the only node left to take them
                await app.StopAsync(TestContext.Current.CancellationToken);

                var observed = await observeAsync(command, 10.Seconds(), () => []);

                command.GetRuntime().IsLeader().ShouldBeFalse();
                observed.RunningAgents.ShouldBeEmpty();
                observed.ExclusiveListeners.ShouldBeEmpty();
            });
        }
        finally
        {
            app.Dispose();
        }
    }

    private record Observed(Uri[] AssignedByTheLeader, Uri[] RunningAgents, Uri[] ExclusiveListeners);

    private async Task<Observed> observeAsync(IHost command, TimeSpan window, Func<IEnumerable<Uri>> assignedByTheLeader)
    {
        var runtime = command.GetRuntime();
        var assigned = new HashSet<Uri>();
        var running = new HashSet<Uri>();
        var listeners = new HashSet<Uri>();

        var deadline = DateTimeOffset.UtcNow.Add(window);
        while (DateTimeOffset.UtcNow < deadline)
        {
            assigned.UnionWith(assignedByTheLeader());
            running.UnionWith(command.RunningAgents());
            listeners.UnionWith(runtime.Endpoints.ActiveListeners()
                .Where(x => _exclusiveTopics.Contains(x.Endpoint.EndpointName))
                .Select(x => x.Uri));

            await Task.Delay(250, TestContext.Current.CancellationToken);
        }

        return new Observed(assigned.ToArray(), running.ToArray(), listeners.ToArray());
    }

    [Fact]
    public async Task the_running_application_keeps_its_agents_and_its_rows()
    {
        using var app = await startTheRunningApplicationAsync();
        var runtime = app.GetRuntime();
        var appNode = runtime.Options.Durability.AssignedNodeNumber;
        var before = exclusiveListenerAgents(app);

        // A message the running application still holds in its inbox, as a handler that has not finished would
        var held = ObjectMother.Envelope();
        held.Destination = new Uri("kafka://topic/held-by-the-running-application");
        held.DeliverBy = null;
        held.OwnerId = appNode;
        await runtime.Storage.Inbox.StoreIncomingAsync(held);

        var lost = new List<Uri>();
        await replayBesideAsync(app, async _ =>
        {
            var deadline = DateTimeOffset.UtcNow.Add(10.Seconds());
            while (DateTimeOffset.UtcNow < deadline)
            {
                lost.AddRange(before.Except(exclusiveListenerAgents(app)));
                await Task.Delay(250);
            }
        });

        // Settle after the command's node leaves, which would move back whatever it had taken
        await Task.Delay(3.Seconds(), TestContext.Current.CancellationToken);

        lost.Distinct().ShouldBeEmpty();
        exclusiveListenerAgents(app).ShouldBe(before);
        app.GetRuntime().IsLeader().ShouldBeTrue();

        var incoming = await runtime.Storage.Admin.AllIncomingAsync();
        incoming.Single(x => x.Id == held.Id).OwnerId.ShouldBe(appNode);
    }
}

public class GatedReplayMessage6242
{
    public string Id { get; set; } = string.Empty;
}

public class ReplayGate6242
{
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

public class GatedReplayHandler6242
{
    public static async Task Handle(GatedReplayMessage6242 message, ReplayGate6242 gate)
    {
        gate.Entered.TrySetResult();
        await gate.Release.Task.WaitAsync(60.Seconds());
    }
}
