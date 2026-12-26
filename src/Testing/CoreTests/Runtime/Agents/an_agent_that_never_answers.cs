using System.Collections.Concurrent;
using JasperFx;
using JasperFx.Core;
using JasperFx.Events.Daemon;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Wolverine;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Xunit;

namespace CoreTests.Runtime.Agents;

/// <summary>
///     A start or a stop that never returns threw nothing, so nothing was logged and nothing was counted, and everything
///     that waited for it waited with it: a node takes batches of starts and stops one at a time, so one such agent kept
///     every later batch from running, and the node kept advertising that it could run the agent. It now costs only itself.
/// </summary>
public class an_agent_that_never_answers : IAsyncLifetime
{
    private static readonly TimeSpan Limit = 1.Seconds();

    // Generous next to the limit, and only there so that a test fails instead of hanging
    private static readonly TimeSpan Patience = 15.Seconds();

    private static readonly Uri Stuck = new("fake://stuck");
    private static readonly Uri[] Healthy = Enumerable.Range(1, 5).Select(i => new Uri($"fake://healthy-{i}")).ToArray();

    private readonly INodeAgentPersistence _persistence = Substitute.For<INodeAgentPersistence>();
    private readonly IWolverineObserver _observer = Substitute.For<IWolverineObserver>();
    private readonly ConcurrentQueue<WolverineNode> _reregistrations = new();
    private readonly CancellationTokenSource _cancellation = new();
    private readonly FakeFamily _family = new();
    private IHost _host = null!;
    private WolverineRuntime _runtime = null!;
    private NodeAgentController _controller = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder().UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Durability.DurabilityAgentEnabled = false;
            opts.Durability.CheckAssignmentPeriod = 1.Hours();
            opts.Durability.AgentProgressStallTimeout = Limit;
            opts.Discovery.DisableConventionalDiscovery();
        }).StartAsync();

        _runtime = (WolverineRuntime)_host.Services.GetRequiredService<IWolverineRuntime>();
        _runtime.Observer = _observer;

        _persistence.MarkHealthCheckAsync(Arg.Any<WolverineNode>(), Arg.Any<CancellationToken>()).Returns(true);
        _persistence
            .When(x => x.ReregisterNodeAsync(Arg.Any<WolverineNode>(), Arg.Any<CancellationToken>()))
            .Do(call => _reregistrations.Enqueue(call.Arg<WolverineNode>()));

        var peer = new WolverineNode { NodeId = Guid.NewGuid(), AssignedNodeNumber = 2, LastHealthCheck = DateTimeOffset.UtcNow.AddMinutes(1) };
        peer.Capabilities.Add(Stuck);
        _persistence.LoadNodeAgentStateAsync(Arg.Any<CancellationToken>())
            .Returns(new NodeAgentState([peer], new AgentRestrictions([])));

        _controller = new NodeAgentController(_runtime, _persistence, [_family], NullLogger<NodeAgentController>.Instance,
            _cancellation.Token);

        // Only registers the node, with what it can run
        await _controller.StartLocalAgentProcessingAsync(_runtime.Options);
    }

    public async ValueTask DisposeAsync()
    {
        _family.LetGo();
        await _cancellation.CancelAsync();
        await _host.StopAsync();
        _host.Dispose();
    }

    private DeferredAgentCommandRunner startRunner() => new(_runtime, _controller, _cancellation.Token);

    private static void enqueue(DeferredAgentCommandRunner runner, IAgentCommand command) =>
        runner.TryEnqueue(command, "nobody waits for this", new Uri("local://nobody"), Guid.NewGuid()).ShouldBeTrue();

    private async Task<bool> eventuallyAsync(Func<bool> condition)
    {
        for (var i = 0; i < Patience.TotalMilliseconds / 25; i++)
        {
            if (condition()) return true;
            await Task.Delay(25);
        }

        return condition();
    }

    [Fact]
    public async Task a_later_batch_of_starts_still_runs()
    {
        _family.NeverStarts.Add(Stuck);
        var runner = startRunner();

        enqueue(runner, new StartAgents([Stuck]));
        enqueue(runner, new StartAgents(Healthy));

        (await eventuallyAsync(() => Healthy.All(_controller.Agents.ContainsKey)))
            .ShouldBeTrue("one start that never returns kept every agent of the next batch from starting");
        _controller.Agents.ContainsKey(Stuck).ShouldBeFalse();
    }

    [Fact]
    public async Task a_batch_of_starts_answers_with_the_agents_that_did_start()
    {
        _family.NeverStarts.Add(Stuck);

        var started = await StartAgents.StartBatchAsync(_runtime, [Stuck, .. Healthy],
            uri => _controller.StartAgentGuardedAsync(uri, _controller.CurrentCommandSequence),
            TestContext.Current.CancellationToken).WaitAsync(Patience, TestContext.Current.CancellationToken);

        started.ShouldBe(Healthy, ignoreOrder: true);
    }

    [Fact]
    public async Task a_stop_is_given_up_on_and_the_agent_still_counts_as_running()
    {
        _family.NeverStops.Add(Stuck);
        await _controller.StartAgentAsync(Stuck);

        await Should.ThrowAsync<AgentStoppingException>(() =>
            _controller.StopAgentAsync(Stuck).WaitAsync(Patience, TestContext.Current.CancellationToken));

        // For the leader that asks, or it would start a second copy somewhere else
        _controller.AllRunningAgentUris().ShouldContain(Stuck);

        _family.LetGo();
        (await eventuallyAsync(() => !_controller.Agents.ContainsKey(Stuck))).ShouldBeTrue();
    }

    [Fact]
    public async Task is_not_started_a_second_time_while_the_first_start_is_still_out()
    {
        _family.NeverStarts.Add(Stuck);
        await failToStartAsync();
        await failToStartAsync();

        _family.Built.Count(x => x.Uri == Stuck).ShouldBe(1);
    }

    [Fact]
    public async Task runs_after_all_when_the_start_only_took_long()
    {
        _family.NeverStarts.Add(Stuck);
        await failToStartAsync();

        _family.LetGo();

        (await eventuallyAsync(() => _controller.AllRunningAgentUris().Contains(Stuck))).ShouldBeTrue();
        await _persistence.Received().AddAssignmentAsync(_runtime.Options.UniqueNodeId, Stuck, Arg.Any<CancellationToken>());

        // And the next request is answered as for any running agent
        await _controller.StartAgentAsync(Stuck);
    }

    [Fact]
    public async Task is_released_to_a_node_that_can_run_it()
    {
        _family.NeverStarts.Add(Stuck);
        await failToStartAsync();

        // One limit is what a slow start may take, so not yet
        await _controller.ReportFailedLocalAgentsAsync();
        await _observer.DidNotReceive().AgentReleased(Arg.Any<Uri>(), Arg.Any<ShardFailure?>());

        await Task.Delay(Limit * _runtime.Options.Durability.MaxAgentStartFailuresBeforeRelease, TestContext.Current.CancellationToken);
        await _controller.ReportFailedLocalAgentsAsync();

        await _observer.Received(1).AgentReleased(Stuck, Arg.Any<ShardFailure?>());
        _reregistrations.Last().Capabilities.ShouldNotContain(Stuck);

        // Once, however long the start stays out
        await _controller.ReportFailedLocalAgentsAsync();
        await _observer.Received(1).AgentReleased(Stuck, Arg.Any<ShardFailure?>());
    }

    [Fact]
    public async Task does_not_run_twice_when_its_start_returns_after_the_release()
    {
        _family.NeverStarts.Add(Stuck);
        await failToStartAsync();
        await Task.Delay(Limit * _runtime.Options.Durability.MaxAgentStartFailuresBeforeRelease, TestContext.Current.CancellationToken);
        await _controller.ReportFailedLocalAgentsAsync();

        _family.LetGo();

        var agent = _family.Built.Single(x => x.Uri == Stuck);
        (await eventuallyAsync(() => agent.WasStarted && agent.Status == AgentStatus.Stopped)).ShouldBeTrue();
        _controller.AllRunningAgentUris().ShouldNotContain(Stuck);
        await _persistence.DidNotReceive().AddAssignmentAsync(Arg.Any<Guid>(), Stuck, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task a_start_that_returns_after_the_node_stopped_reverts_itself()
    {
        _family.NeverStarts.Add(Stuck);
        await failToStartAsync();

        // The node shuts down while the start it gave up on is still out
        await _controller.StopAsync(_host.MessageBus());

        _family.LetGo();

        var agent = _family.Built.Single(x => x.Uri == Stuck);
        (await eventuallyAsync(() => agent.WasStarted && agent.Status == AgentStatus.Stopped)).ShouldBeTrue();
        _controller.AllRunningAgentUris().ShouldNotContain(Stuck);
        await _persistence.DidNotReceive().AddAssignmentAsync(Arg.Any<Guid>(), Stuck, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task is_not_advertised_again_for_as_long_as_its_start_is_out()
    {
        _runtime.Options.Durability.AgentReleaseCooldown = TimeSpan.Zero;
        _family.NeverStarts.Add(Stuck);
        await failToStartAsync();
        await Task.Delay(Limit * _runtime.Options.Durability.MaxAgentStartFailuresBeforeRelease, TestContext.Current.CancellationToken);
        await _controller.ReportFailedLocalAgentsAsync();

        await _controller.RestoreExpiredReleaseEmbargoesAsync();
        _reregistrations.Last().Capabilities.ShouldNotContain(Stuck);

        _family.LetGo();
        var agent = _family.Built.Single(x => x.Uri == Stuck);
        (await eventuallyAsync(() => agent.WasStarted && agent.Status == AgentStatus.Stopped)).ShouldBeTrue();
        await Task.Delay(100, TestContext.Current.CancellationToken);

        await _controller.RestoreExpiredReleaseEmbargoesAsync();
        _reregistrations.Last().Capabilities.ShouldContain(Stuck);
    }

    private async Task failToStartAsync() =>
        await Should.ThrowAsync<AgentStartingException>(() =>
            _controller.StartAgentAsync(Stuck).WaitAsync(Patience, TestContext.Current.CancellationToken));

    private class FakeFamily : IStaticAgentFamily
    {
        private readonly TaskCompletionSource _letGo = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ConcurrentBag<Uri> NeverStarts { get; } = [];
        public ConcurrentBag<Uri> NeverStops { get; } = [];
        public ConcurrentQueue<FakeAgent> Built { get; } = new();
        private static readonly Uri[] Known = [Stuck];

        public void LetGo() => _letGo.TrySetResult();

        public string Scheme => "fake";
        public ValueTask<IReadOnlyList<Uri>> AllKnownAgentsAsync() => new(Known);
        public ValueTask<IReadOnlyList<Uri>> SupportedAgentsAsync() => new(Known);
        public ValueTask EvaluateAssignmentsAsync(AssignmentGrid assignments) => ValueTask.CompletedTask;

        public ValueTask<IAgent> BuildAgentAsync(Uri uri, IWolverineRuntime wolverineRuntime)
        {
            var agent = new FakeAgent(uri,
                NeverStarts.Contains(uri) ? _letGo.Task : Task.CompletedTask,
                NeverStops.Contains(uri) ? _letGo.Task : Task.CompletedTask);
            Built.Enqueue(agent);
            return new ValueTask<IAgent>(agent);
        }
    }

#pragma warning disable VSTHRD003 // The test decides when these are done
    private class FakeAgent(Uri uri, Task starting, Task stopping) : IAgent
    {
        public Uri Uri { get; } = uri;
        public AgentStatus Status { get; private set; } = AgentStatus.Stopped;
        public bool WasStarted { get; private set; }

        // Neither looks at its token, like the agents this is about
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            await starting;
            Status = AgentStatus.Running;
            WasStarted = true;
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            await stopping;
            Status = AgentStatus.Stopped;
        }
    }
#pragma warning restore VSTHRD003
}
