using System.Collections.Concurrent;
using System.Diagnostics;
using Bobcat;
using IntegrationTests;
using JasperFx;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Postgresql;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Wolverine.Tracking;

namespace PostgresqlTests.Agents;

/// <summary>
///     GH-6925. What a rolling deploy costs each agent: nodes with real hosts over one database, replaced one by one,
///     while a ledger notes for every agent when it was working and when any node still held a copy of it.
/// </summary>
public class node_leaves_the_cluster_6925 : IAsyncLifetime
{
    private const string SchemaName = "leaving_6925";
    private const string MortalUser = "leaving_6925_node";

    private readonly ITestOutputHelper _output;
    private readonly AgentRunLedger _ledger = new();
    private readonly List<IHost> _hosts = [];
    private IReadOnlyList<string> _databases = Enumerable.Range(1, 18).Select(i => $"db{i:D2}").ToArray();
    private int _agentsPerDatabase = 10;

    public node_leaves_the_cluster_6925(ITestOutputHelper output)
    {
        _output = output;
    }

    public async ValueTask InitializeAsync()
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await conn.DropSchemaAsync(SchemaName);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var host in _hosts.ToArray().Reverse())
        {
            await stopAsync(host);
        }
    }

    private Uri[] agents => _databases
        .SelectMany(db => Enumerable.Range(1, _agentsPerDatabase).Select(i => new Uri($"ledger://{db}/shard{i:D2}")))
        .ToArray();

    private void configureNode(WolverineOptions opts, LedgerAgentFamily family, string? connectionString = null)
    {
        opts.ServiceName = "leaving-6925";
        opts.Discovery.DisableConventionalDiscovery();
        opts.Durability.Mode = DurabilityMode.Balanced;
        opts.Durability.HealthCheckPollingTime = 1.Seconds();
        opts.Durability.CheckAssignmentPeriod = 1.Seconds();

        // Opt-in for 7.5. See with_no_configuration_a_node_stops_as_it_always_did for a node without it
        opts.Durability.HandOverAgentsOnShutdown = true;

        opts.PersistMessagesWithPostgresql(connectionString ?? Servers.PostgresConnectionString, SchemaName);

        opts.Services.AddSingleton<IAgentFamily>(family);
        opts.Services.AddSingleton<ILoggerProvider>(new OutputLoggerProvider(_output));
        opts.Services.AddResourceSetupOnStartup();
    }

    private async Task<IHost> startAsync(Action<WolverineOptions>? configure = null, string? connectionString = null)
    {
        var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                configureNode(opts, new LedgerAgentFamily(_ledger, opts.UniqueNodeId, agents), connectionString);
                configure?.Invoke(opts);
            }).StartAsync();

        _hosts.Add(host);
        return host;
    }

    private async Task<TimeSpan> stopAsync(IHost host)
    {
        _hosts.Remove(host);
        var stopwatch = Stopwatch.StartNew();
        await host.StopAsync();
        host.Dispose();
        return stopwatch.Elapsed;
    }

    /// <summary>
    ///     A node with a database user of its own, so that it can be cut off
    /// </summary>
    private async Task<IHost> startMortalAsync(Action<WolverineOptions>? configure = null)
    {
        await executeAsync($"""
            do $$ begin
              if not exists (select 1 from pg_roles where rolname = '{MortalUser}') then
                create role {MortalUser} superuser password '{MortalUser}';
              end if;
            end $$;
            alter role {MortalUser} login;
            """);

        return await startAsync(configure, new NpgsqlConnectionStringBuilder(Servers.PostgresConnectionString)
        {
            Username = MortalUser, Password = MortalUser
        }.ConnectionString);
    }

    /// <summary>
    ///     What a killed process looks like to the others, whatever it was doing: its agents work no longer, its connections
    ///     are gone, and it never gets to its node row again.
    /// </summary>
    private async Task killAsync(IHost host)
    {
        _hosts.Remove(host);
        _ledger.NodeDied(host.GetRuntime().Options.UniqueNodeId);
        await executeAsync($"alter role {MortalUser} nologin");
        await executeAsync($"select pg_terminate_backend(pid) from pg_stat_activity where usename = '{MortalUser}'");
    }

    private static async Task executeAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await using var command = new NpgsqlCommand(sql, conn);
        await command.ExecuteNonQueryAsync();
    }

    private static int agentsOn(IHost host)
        => host.GetRuntime().Agents.AllRunningAgentUris().Count(x => x.Scheme == LedgerAgentFamily.SchemeName);

    private async Task settleAsync(params IHost[] nodes)
    {
        var expected = agents.Length;
        var evenly = expected / nodes.Length;
        var tolerance = 2 * _agentsPerDatabase;

        await waitUntilAsync(() => _ledger.WorkingCount == expected
                                   && nodes.All(x => Math.Abs(agentsOn(x) - evenly) <= tolerance),
            60.Seconds(), () => $"{_ledger.WorkingCount} of {expected} agents are working, spread as " +
                                nodes.Select(x => agentsOn(x).ToString()).Join(", "));
    }

    private static async Task waitUntilAsync(Func<bool> condition, TimeSpan timeout, Func<string> description)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed > timeout) throw new TimeoutException(description());
            await Task.Delay(50.Milliseconds());
        }
    }

    private AgentRunLedger.Pause[] report(string title, long since)
    {
        var pauses = _ledger.LongestPauses(agents, since).OrderByDescending(x => x.Length).ToArray();
        _output.WriteLine(
            $"{title}: longest pause {pauses[0].Length.TotalSeconds:N1}s ({pauses[0].AgentUri}), " +
            $"median {pauses[pauses.Length / 2].Length.TotalSeconds:N1}s, " +
            $"most agents down at once {_ledger.MostDownAtOnce(agents, since)} of {agents.Length}");
        return pauses;
    }

    [Fact]
    public async Task a_rolling_replacement_pauses_only_what_is_moving()
    {
        var old = new List<IHost> { await startAsync(), await startAsync(), await startAsync() };
        await settleAsync(old.ToArray());

        var since = Stopwatch.GetTimestamp();

        foreach (var node in old.ToArray())
        {
            // The new pod is ready first, then the old one gets its stop signal
            _output.WriteLine($"{agentsOn(node)} agents on the node that stops");
            var replacement = await startAsync();
            var elapsed = await stopAsync(node);
            _output.WriteLine($"The node stopped in {elapsed.TotalSeconds:N1}s");

            // Who succeeds a leader that leaves is unchanged: one of the nodes that stay, most likely the oldest, which
            // in a rolling deploy is the next to go. The hand-over must not suffer for it
            _output.WriteLine("Leader now: node " + _hosts.Where(x => x.GetRuntime().IsLeader())
                .Select(x => x.GetRuntime().Options.Durability.AssignedNodeNumber.ToString()).Join(", "));
        }

        await settleAsync(_hosts.ToArray());

        var pauses = report("Rolling replacement", since);

        _ledger.TwoCopiesOf.ShouldBeEmpty();
        pauses[0].Length.ShouldBeLessThan(5.Seconds());
        _ledger.MostDownAtOnce(agents, since).ShouldBeLessThanOrEqualTo(agents.Length / 3);
    }

    [Fact]
    public async Task a_node_that_dies_while_it_is_leaving_only_costs_what_it_still_had()
    {
        // DurabilitySettings.LeavingNodeStaleTimeout is what its peers go by, 20 seconds by default
        var staying = await startAsync(opts => opts.Durability.LeavingNodeStaleTimeout = 3.Seconds());
        var second = await startAsync(opts => opts.Durability.LeavingNodeStaleTimeout = 3.Seconds());
        var leaving = await startMortalAsync();
        await settleAsync(staying, second, leaving);

        var since = Stopwatch.GetTimestamp();

        var stopping = leaving.StopAsync(TestContext.Current.CancellationToken);
        await Task.Delay(1500.Milliseconds(), TestContext.Current.CancellationToken);
        await killAsync(leaving);

        await waitUntilAsync(() => _ledger.WorkingCount == agents.Length, 2.Minutes(),
            () => $"{_ledger.WorkingCount} of {agents.Length} agents are working");

        var pauses = report("Killed halfway", since);
        _ledger.TwoCopiesOf.ShouldBeEmpty();

        // Its heartbeat was fresh when it died, and StaleNodeTimeout is a minute
        pauses[0].Length.ShouldBeLessThan(15.Seconds());

        // It is only cut off, so let it get to its end
        await Task.WhenAny(stopping, Task.Delay(30.Seconds(), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task the_last_node_has_nothing_to_wait_for()
    {
        fewAgents();
        var only = await startAsync(opts => opts.Durability.NodeHandOverTimeout = 1.Minutes());
        await settleAsync(only);

        (await stopAsync(only)).ShouldBeLessThan(15.Seconds());
        _ledger.WorkingCount.ShouldBe(0);
    }

    [Fact]
    public async Task a_node_without_agents_has_nothing_to_wait_for()
    {
        _databases = [];
        await startAsync();
        var second = await startAsync(opts => opts.Durability.NodeHandOverTimeout = 1.Minutes());
        await waitUntilAsync(() => _hosts.Any(x => x.GetRuntime().IsLeader()), 30.Seconds(), () => "No leader");

        (await stopAsync(second)).ShouldBeLessThan(10.Seconds());
    }

    [Fact]
    public async Task two_nodes_that_leave_at_the_same_time()
    {
        fewAgents();
        var first = await startAsync();
        var staying = await startAsync();
        var third = await startAsync();
        await settleAsync(first, staying, third);

        var since = Stopwatch.GetTimestamp();
        await Task.WhenAll(stopAsync(first), stopAsync(third));
        await settleAsync(staying);

        var pauses = report("Two at once", since);
        _ledger.TwoCopiesOf.ShouldBeEmpty();
        pauses[0].Length.ShouldBeLessThan(5.Seconds());
    }

    [Fact]
    public async Task a_leader_that_leaves_hands_over_to_whichever_node_succeeds_it()
    {
        fewAgents();
        var leader = await startAsync();
        await waitUntilAsync(() => leader.GetRuntime().IsLeader(), 30.Seconds(), () => "No leader");
        var older = await startAsync();
        var newest = await startAsync();
        await settleAsync(leader, older, newest);

        var since = Stopwatch.GetTimestamp();
        await leader.GetRuntime().Agents.LeaveClusterAsync(TestContext.Current.CancellationToken);

        // One leader, never the one that leaves. Which of the others is up to the leadership lock, as it always was: the
        // oldest is told first, so it is usually that one
        leader.GetRuntime().IsLeader().ShouldBeFalse();
        await waitUntilAsync(() => older.GetRuntime().IsLeader() ^ newest.GetRuntime().IsLeader(), 10.Seconds(),
            () => "No single leader among the nodes that stay");
        _output.WriteLine(older.GetRuntime().IsLeader() ? "The older node leads" : "The newest node leads");

        // And everything it had went over while it still ran
        agentsOn(leader).ShouldBe(0);
        (agentsOn(older) + agentsOn(newest)).ShouldBe(agents.Length);
        report("Leader leaves", since)[0].Length.ShouldBeLessThan(5.Seconds());
        _ledger.TwoCopiesOf.ShouldBeEmpty();
    }

    // GH-6994. With newest-first succession the newest node that stays takes over from a leader that leaves, which in a
    // rolling deploy is usually one with the new release. The older node lets it have the leadership for a health check
    // period at least
    [Fact]
    public async Task with_newest_first_succession_a_leader_that_leaves_is_succeeded_by_the_newest_node()
    {
        fewAgents();
        void newestFirst(WolverineOptions opts) => opts.Durability.LeaderSuccession = LeaderSuccession.NewestFirst;

        var leader = await startAsync(newestFirst);
        await waitUntilAsync(() => leader.GetRuntime().IsLeader(), 30.Seconds(), () => "No leader");
        var older = await startAsync(newestFirst);
        var newest = await startAsync(newestFirst);
        await settleAsync(leader, older, newest);

        await leader.GetRuntime().Agents.LeaveClusterAsync(TestContext.Current.CancellationToken);

        leader.GetRuntime().IsLeader().ShouldBeFalse();
        await waitUntilAsync(() => newest.GetRuntime().IsLeader(), 30.Seconds(),
            () => older.GetRuntime().IsLeader() ? "The older node took the leadership" : "No leader among the nodes that stay");
        older.GetRuntime().IsLeader().ShouldBeFalse();

        agentsOn(leader).ShouldBe(0);
        (agentsOn(older) + agentsOn(newest)).ShouldBe(agents.Length);
        _ledger.TwoCopiesOf.ShouldBeEmpty();
    }

    [Fact]
    public async Task with_no_configuration_a_node_stops_as_it_always_did()
    {
        fewAgents();
        var staying = await startAsync();
        var stopping = await startAsync(opts => opts.Durability.HandOverAgentsOnShutdown = false);
        await settleAsync(staying, stopping);
        agentsOn(stopping).ShouldBeGreaterThan(0);

        // Watch its row for as long as it stops
        var nodeId = stopping.GetRuntime().Options.UniqueNodeId;
        var sawLeaving = false;
        using var watching = new CancellationTokenSource();
        var watcher = Task.Run(async () =>
        {
            while (!watching.IsCancellationRequested)
            {
                var nodes = await staying.GetRuntime().Storage.Nodes.LoadAllNodesAsync(CancellationToken.None);
                if (nodes.Any(x => x.NodeId == nodeId && x.IsLeaving)) sawLeaving = true;
                await Task.Delay(20.Milliseconds(), CancellationToken.None);
            }
        }, CancellationToken.None);

        var since = Stopwatch.GetTimestamp();
        var controller = stopping.GetRuntime().NodeController!;
        await stopAsync(stopping);
        await watching.CancelAsync();
        await watcher;

        // It never said it was leaving, nor handed anything over: its agents stopped with it, and were placed again once
        // it was gone, the way they always were
        sawLeaving.ShouldBeFalse();
        controller.IsLeaving.ShouldBeFalse();

        await settleAsync(staying);
        _ledger.TwoCopiesOf.ShouldBeEmpty();
        report("Without configuration", since);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task the_application_can_empty_a_node_before_it_stops(bool handOverAgentsOnShutdown)
    {
        fewAgents();
        var staying = await startAsync();

        // LeaveClusterAsync is asked for in so many words, so it works with or without the opt-in for the shutdown
        var leaving = await startAsync(opts =>
        {
            opts.Discovery.IncludeType(typeof(StillServingHandler));
            opts.Durability.HandOverAgentsOnShutdown = handOverAgentsOnShutdown;
        });
        await settleAsync(staying, leaving);

        var since = Stopwatch.GetTimestamp();
        await leaving.GetRuntime().Agents.LeaveClusterAsync(TestContext.Current.CancellationToken);

        agentsOn(leaving).ShouldBe(0);
        agentsOn(staying).ShouldBe(agents.Length);
        report("Emptied first", since)[0].Length.ShouldBeLessThan(5.Seconds());

        // It is still up, and stays empty
        (await leaving.MessageBus().InvokeAsync<StillServed>(new StillServing(), TestContext.Current.CancellationToken))
            .ShouldNotBeNull();
        (await SpecAssert.ContinuallyAsync("agentsOn(leaving)", () => agentsOn(leaving), 0, 3.Seconds(), cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("agentsOn(leaving) stays 0 for 3.Seconds()");

        (await stopAsync(leaving)).ShouldBeLessThan(10.Seconds());
        _ledger.TwoCopiesOf.ShouldBeEmpty();
    }

    // The container is disposing by then, so nothing can be resolved from it any more
    [Fact]
    public async Task a_node_that_is_disposed_without_a_stop_hands_its_agents_over_too()
    {
        fewAgents();
        var staying = await startAsync();
        var leaving = await startAsync();
        await settleAsync(staying, leaving);

        var since = Stopwatch.GetTimestamp();
        _hosts.Remove(leaving);
        await ((IAsyncDisposable)leaving).DisposeAsync();

        agentsOn(staying).ShouldBe(agents.Length);
        report("Disposed", since)[0].Length.ShouldBeLessThan(5.Seconds());
        _ledger.TwoCopiesOf.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_node_that_is_stopped_while_it_starts_joins_as_a_leaving_one()
    {
        fewAgents();
        var staying = await startAsync();
        await settleAsync(staying);

        IHostApplicationLifetime? lifetime = null;
        var stopped = new LedgerAgentFamily(_ledger, Guid.NewGuid(), agents)
        {
            // Called while the node works out what to put in its row
            OnSupportedAgents = () => lifetime!.StopApplication()
        };

        var host = Host.CreateDefaultBuilder().UseWolverine(opts =>
        {
            configureNode(opts, stopped);
        }).Build();
        lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();

        try
        {
            await host.StartAsync(TestContext.Current.CancellationToken);
        }
        catch (OperationCanceledException)
        {
            // What the host makes of a stop during its start
        }

        var nodes = await staying.GetRuntime().Storage.Nodes.LoadAllNodesAsync(TestContext.Current.CancellationToken);
        nodes.Single(x => x.NodeId == host.GetRuntime().Options.UniqueNodeId).IsLeaving.ShouldBeTrue();

        (await SpecAssert.ContinuallyAsync("agentsOn(staying)", () => agentsOn(staying), agents.Length, 3.Seconds(), cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("agentsOn(staying) stays agents.Length for 3.Seconds()");

        await host.StopAsync(TestContext.Current.CancellationToken);
        host.Dispose();
    }

    private void fewAgents()
    {
        _databases = _databases.Take(6).ToArray();
        _agentsPerDatabase = 3;
    }
}

public record StillServing;

public record StillServed;

public static class StillServingHandler
{
    public static StillServed Handle(StillServing message) => new();
}

/// <summary>
///     When each agent was working, and which nodes held a copy of it, over every node in the test.
/// </summary>
public class AgentRunLedger
{
    public record Pause(Uri AgentUri, TimeSpan Length);

    private readonly object _lock = new();
    private readonly Dictionary<Uri, HashSet<Guid>> _working = new();
    private readonly Dictionary<Uri, HashSet<Guid>> _holding = new();
    private readonly List<(long At, Uri AgentUri, bool Working)> _changes = [];
    private readonly HashSet<Guid> _dead = [];

    public ConcurrentBag<Uri> TwoCopiesOf { get; } = [];

    public int WorkingCount
    {
        get
        {
            lock (_lock) return _working.Count(x => x.Value.Count > 0);
        }
    }

    public void Holds(Uri agentUri, Guid node)
    {
        lock (_lock)
        {
            if (_dead.Contains(node)) return;
            var holders = nodesFor(_holding, agentUri);
            holders.Add(node);
            if (holders.Count > 1) TwoCopiesOf.Add(agentUri);
        }
    }

    public void LetsGoOf(Uri agentUri, Guid node)
    {
        lock (_lock) nodesFor(_holding, agentUri).Remove(node);
    }

    public void Works(Uri agentUri, Guid node)
    {
        lock (_lock)
        {
            if (_dead.Contains(node)) return;
            var nodes = nodesFor(_working, agentUri);
            if (nodes.Add(node) && nodes.Count == 1) _changes.Add((Stopwatch.GetTimestamp(), agentUri, true));
        }
    }

    public void StopsWorking(Uri agentUri, Guid node)
    {
        lock (_lock)
        {
            var nodes = nodesFor(_working, agentUri);
            if (nodes.Remove(node) && nodes.Count == 0) _changes.Add((Stopwatch.GetTimestamp(), agentUri, false));
        }
    }

    public void NodeDied(Guid node)
    {
        lock (_lock)
        {
            _dead.Add(node);
            foreach (var uri in _working.Keys.ToArray()) StopsWorking(uri, node);
            foreach (var uri in _holding.Keys.ToArray()) LetsGoOf(uri, node);
        }
    }

    public IReadOnlyList<Pause> LongestPauses(Uri[] agents, long since)
    {
        var now = Stopwatch.GetTimestamp();
        lock (_lock)
        {
            var byAgent = _changes.Where(x => x.At >= since).ToLookup(x => x.AgentUri);
            return agents.Select(uri =>
            {
                var longest = TimeSpan.Zero;
                long? downSince = null;
                foreach (var change in byAgent[uri])
                {
                    if (!change.Working)
                    {
                        downSince = change.At;
                    }
                    else if (downSince != null)
                    {
                        longest = max(longest, Stopwatch.GetElapsedTime(downSince.Value, change.At));
                        downSince = null;
                    }
                }

                if (downSince != null) longest = max(longest, Stopwatch.GetElapsedTime(downSince.Value, now));
                return new Pause(uri, longest);
            }).ToArray();
        }
    }

    public int MostDownAtOnce(Uri[] agents, long since)
    {
        lock (_lock)
        {
            var down = 0;
            var most = 0;
            foreach (var change in _changes.Where(x => x.At >= since))
            {
                down += change.Working ? -1 : 1;
                most = Math.Max(most, down);
            }

            return most;
        }
    }

    private static TimeSpan max(TimeSpan one, TimeSpan two) => one > two ? one : two;

    private static HashSet<Guid> nodesFor(Dictionary<Uri, HashSet<Guid>> map, Uri agentUri)
    {
        if (!map.TryGetValue(agentUri, out var nodes)) map[agentUri] = nodes = [];
        return nodes;
    }
}

/// <summary>
///     Agents grouped by shard database, the way the event subscriptions of a multi-database store are.
/// </summary>
public class LedgerAgentFamily(AgentRunLedger ledger, Guid nodeId, Uri[] agents) : IStaticAgentFamily
{
    public const string SchemeName = "ledger";

    public string Scheme => SchemeName;

    public NodeWorkloads RequiredWorkload => NodeWorkloads.Projections;

    public ValueTask<IReadOnlyList<Uri>> AllKnownAgentsAsync() => new(agents);

    public Action? OnSupportedAgents { get; set; }

    public ValueTask<IReadOnlyList<Uri>> SupportedAgentsAsync()
    {
        OnSupportedAgents?.Invoke();
        return new(agents);
    }

    public ValueTask<IAgent> BuildAgentAsync(Uri uri, IWolverineRuntime wolverineRuntime)
        => new(new LedgerAgent(uri, nodeId, ledger));

    public ValueTask EvaluateAssignmentsAsync(AssignmentGrid assignments)
    {
        assignments.DistributeByGroupAffinity(SchemeName, uri => uri.Host);
        return ValueTask.CompletedTask;
    }

    private class LedgerAgent(Uri uri, Guid nodeId, AgentRunLedger ledger) : IAgent
    {
        public Uri Uri { get; } = uri;

        public AgentStatus Status { get; private set; } = AgentStatus.Stopped;

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            ledger.Holds(Uri, nodeId);
            await Task.Delay(100.Milliseconds(), cancellationToken);
            ledger.Works(Uri, nodeId);
            Status = AgentStatus.Running;
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            // It makes no more progress from here on, but another node must not start a copy until it is done
            ledger.StopsWorking(Uri, nodeId);
            await Task.Delay(1.Seconds(), CancellationToken.None);
            ledger.LetsGoOf(Uri, nodeId);
            Status = AgentStatus.Stopped;
        }
    }
}
