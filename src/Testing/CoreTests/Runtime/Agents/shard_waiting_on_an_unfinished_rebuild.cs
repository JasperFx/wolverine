using JasperFx;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Definitions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Xunit;
using JasperFxSubscriptionAgent = JasperFx.Events.Daemon.ISubscriptionAgent;

namespace CoreTests.Runtime.Agents;

/// <summary>
/// jasperfx#1569. After a rebuild by identity was interrupted or abandoned, the store refuses to start the projection's
/// shard (<see cref="ShardStartFailureReason.RebuildIncomplete" />) until somebody resumes the rebuild or rebuilds. No
/// node can start it, so the agent waits on the node it was assigned to: no retry storm, no release to a peer, one report.
/// </summary>
public class shard_waiting_on_an_unfinished_rebuild
{
    private static readonly Uri AgentUri = new("event-subscriptions://marten/main/localhost.postgres/trip/all");
    private static readonly ShardName Trip = new("Trip");

    private readonly WolverineOptions _options;
    private readonly IWolverineRuntime _runtime = Substitute.For<IWolverineRuntime>();
    private readonly IWolverineObserver _observer = Substitute.For<IWolverineObserver>();
    private readonly INodeAgentPersistence _persistence = Substitute.For<INodeAgentPersistence>();
    private readonly IProjectionDaemon _daemon = Substitute.For<IProjectionDaemon>();
    private readonly JasperFxSubscriptionAgent _shard = Substitute.For<JasperFxSubscriptionAgent>();
    private readonly CancellationTokenSource _cancellation = new();
    private readonly SettableClock _clock = new();
    private readonly RecordingLogger _logger = new();
    private readonly AgentFamily _family;
    private readonly NodeAgentController _controller;

    private int _attempts;
    private Func<Task<JasperFxSubscriptionAgent>> _start;

    public shard_waiting_on_an_unfinished_rebuild()
    {
        _options = new WolverineOptions { ApplicationAssembly = GetType().Assembly };
        _options.Durability.Mode = DurabilityMode.Solo;
        _options.Durability.DurabilityAgentEnabled = false;
        _options.Durability.AgentStartRetryDelay = 1.Milliseconds();

        _runtime.Options.Returns(_options);
        _runtime.DurabilitySettings.Returns(_options.Durability);
        _runtime.Observer.Returns(_observer);

        _persistence.MarkHealthCheckAsync(Arg.Any<WolverineNode>(), Arg.Any<CancellationToken>()).Returns(true);

        // A live peer that could run the shard as well, so there is a node to release it to
        var peer = new WolverineNode
        {
            NodeId = Guid.NewGuid(), AssignedNodeNumber = 2, LastHealthCheck = _clock.Now.AddDays(1)
        };
        peer.Capabilities.Add(AgentUri);
        _persistence.LoadNodeAgentStateAsync(Arg.Any<CancellationToken>())
            .Returns(new NodeAgentState([peer], new AgentRestrictions([])));

        _shard.Status.Returns(AgentStatus.Running);
        _shard.Name.Returns(Trip);
        _daemon.CurrentAgents().Returns([]);
        _daemon.StartAgentAsync(Arg.Any<ShardName>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            Interlocked.Increment(ref _attempts);
            return _start!();
        });

        _start = refused();

        _family = new AgentFamily(_daemon);
        _controller = new NodeAgentController(_runtime, _persistence, [_family], _logger, _cancellation.Token)
        {
            TimeProvider = _clock
        };
    }

    private static Func<Task<JasperFxSubscriptionAgent>> refused(string message = "Its rebuild is unfinished. Resume it.")
        => () => throw new ShardStartException("Trip:All", message, ShardStartFailureReason.RebuildIncomplete);

    private Func<Task<JasperFxSubscriptionAgent>> starts() => () => Task.FromResult(_shard);

    private Task startAsync() => _controller.StartAgentAsync(AgentUri);

    // One health check of the node, a retry period after the last
    private Task nextPeriodAsync()
    {
        _clock.Advance(_options.Durability.CheckAssignmentPeriod);
        return _controller.ReportFailedLocalAgentsAsync();
    }

    private Task reportedAsync(int times) => _observer.Received(times).AgentStartFailed(AgentUri,
        ShardStartFailureReason.RebuildIncomplete, Arg.Any<Exception>());

    [Fact]
    public async Task the_refused_shard_keeps_its_place_and_is_not_started()
    {
        await startAsync();

        // One question, because the answer does not change within the retries of a start
        _attempts.ShouldBe(1);

        _controller.Agents[AgentUri].Status.ShouldBe(AgentStatus.Paused);
        await _persistence.Received(1).AddAssignmentAsync(_options.UniqueNodeId, AgentUri, Arg.Any<CancellationToken>());

        await reportedAsync(1);
        await _observer.DidNotReceive().AgentStarted(Arg.Any<Uri>());
        await _observer.DidNotReceive().AgentPaused(Arg.Any<Uri>(), Arg.Any<ShardFailure?>());
    }

    [Fact]
    public async Task it_is_neither_reported_again_nor_released_to_a_peer_however_long_it_waits()
    {
        // The leader and the reconciliation sweep start an agent again for as long as it doesn't run, and only log a start
        // that throws
        for (var i = 0; i < 20; i++)
        {
            await Record.ExceptionAsync(startAsync);
            await nextPeriodAsync();
        }

        await _observer.DidNotReceive().AgentReleased(Arg.Any<Uri>(), Arg.Any<ShardFailure?>());
        _controller.Agents.ContainsKey(AgentUri).ShouldBeTrue();
        await reportedAsync(1);
        await _persistence.DidNotReceive().RemoveAssignmentAsync(Arg.Any<Guid>(), Arg.Any<Uri>(), Arg.Any<CancellationToken>());
        await _persistence.DidNotReceive().ReregisterNodeAsync(Arg.Any<WolverineNode>(), Arg.Any<CancellationToken>());

        _logger.Entries.Where(x => x >= LogLevel.Warning).ShouldBe([LogLevel.Warning]);
    }

    [Fact]
    public async Task the_store_is_asked_once_per_assignment_period()
    {
        await startAsync();

        for (var i = 0; i < 5; i++) await _controller.ReportFailedLocalAgentsAsync();
        _attempts.ShouldBe(1);

        await nextPeriodAsync();
        await _controller.ReportFailedLocalAgentsAsync();
        _attempts.ShouldBe(2);
    }

    [Fact]
    public async Task it_starts_by_itself_once_the_rebuild_is_finished()
    {
        await startAsync();
        var agent = _controller.Agents[AgentUri];

        _start = starts();
        await nextPeriodAsync();
        await nextPeriodAsync();

        _controller.Agents[AgentUri].ShouldBeSameAs(agent);
        agent.Status.ShouldBe(AgentStatus.Running);
        _attempts.ShouldBe(2);
        await _observer.Received(1).AgentStarted(AgentUri);
    }

    [Fact]
    public async Task a_later_refusal_is_reported_again()
    {
        await startAsync();
        _start = starts();
        await nextPeriodAsync();

        await _controller.StopAgentAsync(AgentUri);
        _start = refused();
        await startAsync();

        await reportedAsync(2);
    }

    [Fact]
    public async Task giving_the_rebuild_up_is_reported_as_a_change()
    {
        await startAsync();

        _start = refused("Its rebuild was abandoned. Rebuild the projection.");
        await nextPeriodAsync();
        await nextPeriodAsync();

        await reportedAsync(2);
    }

    [Fact]
    public async Task a_solo_node_asks_again_when_it_starts_its_agents_again()
    {
        // Solo has no sweep. Its loop calls StartAgentAsync for every known agent each period.
        await startAsync();
        await startAsync();
        await startAsync();
        await reportedAsync(1);

        _start = starts();
        await startAsync();

        _controller.Agents[AgentUri].Status.ShouldBe(AgentStatus.Running);
        await _observer.Received(1).AgentStarted(AgentUri);
    }

    [Fact]
    public async Task a_rebuild_interrupted_while_the_agent_runs_leaves_it_waiting()
    {
        _start = starts();
        await startAsync();

        _daemon.RebuildProjectionAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new TimeoutException("no page in five minutes"));
        _start = refused();

        var agent = (IEventSubscriptionAgent)_controller.Agents[AgentUri];
        await Should.ThrowAsync<TimeoutException>(() => agent.RebuildAsync(TestContext.Current.CancellationToken));

        for (var i = 0; i < 5; i++) await nextPeriodAsync();

        agent.Status.ShouldBe(AgentStatus.Paused);
        _controller.Agents[AgentUri].ShouldBeSameAs(agent);
        await reportedAsync(1);
        await _observer.DidNotReceive().AgentReleased(Arg.Any<Uri>(), Arg.Any<ShardFailure?>());
    }

    [Fact]
    public async Task a_rebuild_through_the_waiting_agent_ends_the_wait()
    {
        await startAsync();

        _start = starts();
        await ((IEventSubscriptionAgent)_controller.Agents[AgentUri]).RebuildAsync(TestContext.Current.CancellationToken);
        await _controller.ReportFailedLocalAgentsAsync();
        await _controller.ReportFailedLocalAgentsAsync();

        _controller.Agents[AgentUri].Status.ShouldBe(AgentStatus.Running);
        await _observer.Received(1).AgentStarted(AgentUri);
    }

    [Fact]
    public async Task it_keeps_waiting_while_its_rebuild_runs_on_this_node()
    {
        await startAsync();

        _daemon.IsRebuilding(Arg.Any<ShardName>()).Returns(true);
        await nextPeriodAsync();
        _attempts.ShouldBe(1);

        // The rebuild began between the check and the start
        _daemon.IsRebuilding(Arg.Any<ShardName>()).Returns(false);
        _start = () => throw new ShardStartException("Trip:All", "being rebuilt", ShardStartFailureReason.Rebuilding);
        await nextPeriodAsync();

        _controller.Agents[AgentUri].Status.ShouldBe(AgentStatus.Paused);
        await reportedAsync(1);
    }

    [Fact]
    public async Task a_start_that_fails_for_another_reason_is_an_ordinary_failed_start()
    {
        await startAsync();

        _start = () => throw new ShardStartException("Trip:All", new InvalidOperationException("boom"));
        await nextPeriodAsync();
        _controller.Agents.ContainsKey(AgentUri).ShouldBeFalse();

        // The assignment row is still there, which the reconciliation sweep starts it from
        await _persistence.DidNotReceive().RemoveAssignmentAsync(Arg.Any<Guid>(), Arg.Any<Uri>(), Arg.Any<CancellationToken>());

        _start = starts();
        await startAsync();
        _controller.Agents[AgentUri].Status.ShouldBe(AgentStatus.Running);
    }

    [Fact]
    public async Task a_stop_ends_the_wait()
    {
        await startAsync();
        await _controller.StopAgentAsync(AgentUri);
        await nextPeriodAsync();

        _controller.Agents.ContainsKey(AgentUri).ShouldBeFalse();
        _attempts.ShouldBe(1);
        await _persistence.Received(1).RemoveAssignmentAsync(_options.UniqueNodeId, AgentUri, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task a_stop_that_lands_during_a_retry_wins()
    {
        await startAsync();
        var agent = _controller.Agents[AgentUri];

        var entered = new TaskCompletionSource();
        var release = new TaskCompletionSource<JasperFxSubscriptionAgent>();
        _start = () =>
        {
            entered.TrySetResult();
            return release.Task;
        };

        var sweep = nextPeriodAsync();
        await entered.Task.WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);
        await _controller.StopAgentAsync(AgentUri);
        release.SetResult(_shard);
        await sweep;

        agent.Status.ShouldBe(AgentStatus.Stopped);
        _controller.Agents.ContainsKey(AgentUri).ShouldBeFalse();
        await _observer.DidNotReceive().AgentStarted(Arg.Any<Uri>());

        // Once for the stop, and once more for the shard that came up after it
        await _daemon.Received(2).StopAgentAsync(Arg.Any<ShardName>(), Arg.Any<Exception?>());
        _family.Stopped.ShouldBe(1);
    }

    [Fact]
    public async Task its_health_check_says_what_it_waits_for()
    {
        await startAsync();

        var health = await _controller.Agents[AgentUri]
            .CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);

        health.Status.ShouldBe(HealthStatus.Degraded);
        health.Description!.ShouldContain("RebuildIncomplete");
        health.Description!.ShouldContain("Resume it.");
    }

    [Fact]
    public async Task a_changed_definition_is_waited_on_in_the_same_way()
    {
        // As the daemon throws it, with the store's own exception inside (marten#6006)
        var changed = new ProjectionDefinitionChangedException(Trip, "The Apply method for Travel changed.");
        _start = () => throw new ShardStartException("Trip:All", changed.Message,
            ShardStartFailureReason.DefinitionChanged, changed);

        for (var i = 0; i < 20; i++)
        {
            await Record.ExceptionAsync(startAsync);
            await nextPeriodAsync();
        }

        await _observer.DidNotReceive().AgentReleased(Arg.Any<Uri>(), Arg.Any<ShardFailure?>());
        await _observer.Received(1).AgentStartFailed(AgentUri, ShardStartFailureReason.DefinitionChanged,
            Arg.Is<Exception>(e => e.InnerException == changed));

        var agent = _controller.Agents[AgentUri];
        agent.Status.ShouldBe(AgentStatus.Paused);

        var health = await agent.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);
        health.Status.ShouldBe(HealthStatus.Degraded);
        health.Description!.ShouldContain("DefinitionChanged");
        health.Description!.ShouldContain("definition has been accepted");
        health.Description!.ShouldNotContain("resumed");

        // Accepted, or rebuilt
        _start = starts();
        await nextPeriodAsync();
        agent.Status.ShouldBe(AgentStatus.Running);
        await _observer.Received(1).AgentStarted(AgentUri);
    }

    [Fact]
    public async Task a_changed_shard_count_is_waited_on_in_the_same_way()
    {
        // As the daemon throws it for ShardCount = 1 beside the progress of ShardCount = 2 (marten#6005)
        var changed = new ShardCountChangedException(Trip, new ShardName("Trip", "0000-0511", 1));
        _start = () => throw new ShardStartException("Trip:All", changed.Message,
            ShardStartFailureReason.ShardCountChanged, changed);

        await waitsForAsync(ShardStartFailureReason.ShardCountChanged, changed);

        var agent = _controller.Agents[AgentUri];
        var health = await agent.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);
        health.Status.ShouldBe(HealthStatus.Degraded);
        health.Description!.ShouldContain("ShardCountChanged");
        health.Description!.ShouldContain("previous ShardCount is back");
        health.Description!.ShouldNotContain("accepted");

        // Rebuilt
        _start = starts();
        await nextPeriodAsync();
        agent.Status.ShouldBe(AgentStatus.Running);
        await _observer.Received(1).AgentStarted(AgentUri);
    }

    [Fact]
    public async Task a_reason_from_a_newer_JasperFx_is_waited_on_too()
    {
        // JasperFx says itself which reasons a retry can change. This one it doesn't.
        const ShardStartFailureReason later = (ShardStartFailureReason)999;
        var refusal = new ShardStartException("Trip:All", "Something new is going on.", later);
        refusal.IsTransient.ShouldBeFalse();
        _start = () => throw refusal;

        await waitsForAsync(later, null);

        var health = await _controller.Agents[AgentUri]
            .CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);
        health.Status.ShouldBe(HealthStatus.Degraded);
        health.Description!.ShouldContain("Something new is going on.");
        health.Description!.ShouldContain("once its store no longer refuses it");
    }

    public static TheoryData<ShardStartFailureReason> EveryReason() => new(Enum.GetValues<ShardStartFailureReason>());

    // Red for a new reason in JasperFx: decide in ShardStartRefusals whether it is a failed start, and if it isn't, say
    // what ends the wait
    [Theory]
    [MemberData(nameof(EveryReason))]
    public async Task every_reason_that_is_waited_on_says_what_ends_it(ShardStartFailureReason reason)
    {
        _start = () => throw new ShardStartException("Trip:All", "not now", reason);
        await Record.ExceptionAsync(startAsync);

        if (!_controller.Agents.TryGetValue(AgentUri, out var agent)) return;

        ((IEventSubscriptionAgent)agent).StartRefusal!.Reason.ShouldBe(reason);
        ShardStartRefusals.WhatEndsIt(reason).ShouldNotBe(ShardStartRefusals.WhatEndsIt((ShardStartFailureReason)999));
    }

    [Theory]
    [InlineData(ShardStartFailureReason.Unknown)]
    [InlineData(ShardStartFailureReason.AgentPaused)]
    [InlineData(ShardStartFailureReason.HighWaterNotRunning)]
    [InlineData(ShardStartFailureReason.ShardNotRegistered)]
    [InlineData(ShardStartFailureReason.StartRace)]
    [InlineData(ShardStartFailureReason.Faulted)]
    [InlineData(ShardStartFailureReason.Rebuilding)]
    public async Task a_start_that_failed_is_not_waited_on(ShardStartFailureReason reason)
    {
        _start = () => throw new ShardStartException("Trip:All", "it failed", reason);

        await Should.ThrowAsync<AgentStartingException>(startAsync);

        _controller.Agents.ContainsKey(AgentUri).ShouldBeFalse();
    }

    // However often the leader and the sweep start it again: one report, and it isn't released to the peer
    private async Task waitsForAsync(ShardStartFailureReason reason, Exception? inner)
    {
        for (var i = 0; i < 20; i++)
        {
            await Record.ExceptionAsync(startAsync);
            await nextPeriodAsync();
        }

        await _observer.DidNotReceive().AgentReleased(Arg.Any<Uri>(), Arg.Any<ShardFailure?>());
        await _observer.Received(1).AgentStartFailed(AgentUri, reason, Arg.Is<Exception>(e => e.InnerException == inner));
        _controller.Agents[AgentUri].Status.ShouldBe(AgentStatus.Paused);
    }

    [Fact]
    public async Task a_paused_coordinator_is_not_overruled_by_a_retry()
    {
        await startAsync();
        var agent = (EventSubscriptionAgent)_controller.Agents[AgentUri];
        await agent.HoldAsync();

        _start = starts();
        await nextPeriodAsync();
        _attempts.ShouldBe(1);

        await agent.ResumeHeldAsync();
        agent.Status.ShouldBe(AgentStatus.Running);
    }

    // Builds a new agent for every start, as the real family does
    private class AgentFamily(IProjectionDaemon daemon) : IAgentFamily
    {
        public int Stopped;

        public string Scheme => AgentUri.Scheme;

        public ValueTask<IReadOnlyList<Uri>> AllKnownAgentsAsync() => ValueTask.FromResult<IReadOnlyList<Uri>>([AgentUri]);

        public ValueTask<IAgent> BuildAgentAsync(Uri uri, IWolverineRuntime wolverineRuntime)
            => ValueTask.FromResult<IAgent>(new EventSubscriptionAgent(uri, Trip, daemon) { OnStopped = () => Stopped++ });

        public ValueTask<IReadOnlyList<Uri>> SupportedAgentsAsync() => AllKnownAgentsAsync();

        public ValueTask EvaluateAssignmentsAsync(AssignmentGrid assignments) => ValueTask.CompletedTask;
    }

    private class SettableClock : TimeProvider
    {
        public DateTimeOffset Now { get; private set; } = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

        public void Advance(TimeSpan time) => Now += time;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private class RecordingLogger : ILogger
    {
        public List<LogLevel> Entries { get; } = [];

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (Entries) Entries.Add(logLevel);
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    }
}
