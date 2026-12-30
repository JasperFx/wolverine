using System.Text;
using CoreTests.Transports;
using JasperFx;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Shouldly;
using Wolverine.ComplianceTests;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Xunit;

namespace CoreTests.Runtime.Agents;

/// <summary>
///     GH-7103, the leader's half. A command to start agents got lost, and the node it was meant for is healthy. It
///     answered every question about those agents with "not running", which is also what a node says that is still starting
///     them, so the leader waited for the whole <see cref="DurabilitySettings.AgentProgressStallTimeout" />.
/// </summary>
public class waiting_for_a_start_that_may_have_been_lost
{
    private static readonly Uri A = new("fake://one");
    private static readonly Uri B = new("fake://two");
    private static readonly Uri C = new("fake://three");

    private readonly DurabilitySettings _defaults = new();
    private readonly TimePassesAtOnce _time = new();
    private readonly TaskCompletionSource<Uri[]> _reply = new();
    private int _polls;

    private static AgentPresenceReport report(Uri[] running, Uri[]? starting) => new(running) { Starting = starting };

    private Task<Uri[]> waitAsync(Uri[] requested, Func<int, AgentPresenceReport> answer,
        AgentPresenceDirection direction = AgentPresenceDirection.Running, bool sentToDestination = true)
    {
        return AgentWorkConfirmation.AwaitCoreAsync(_ => Task.FromResult<AgentPresenceReport?>(answer(++_polls)),
            _reply.Task, requested, direction, _defaults.AgentProgressPollInterval, _defaults.AgentProgressStallTimeout,
            NullLogger.Instance, TestContext.Current.CancellationToken, sentToDestination, _time);
    }

    [Fact]
    public async Task the_leader_gives_up_after_two_answers()
    {
        var confirmed = await waitAsync([A, B], _ => report([], []));

        confirmed.ShouldBeEmpty();
        _polls.ShouldBe(2);
        _time.Elapsed.ShouldBe(20.Seconds());
    }

    [Fact]
    public async Task a_node_that_does_not_say_what_it_is_starting_is_waited_for_as_before()
    {
        // Before 7.5
        var confirmed = await waitAsync([A], _ => report([], null));

        confirmed.ShouldBeEmpty();
        _time.Elapsed.ShouldBe(5.Minutes());
    }

    [Fact]
    public async Task a_slow_start_is_still_waited_for()
    {
        var confirmed = await waitAsync([A, B], poll => poll < 25 ? report([], [A, B]) : report([A, B], []));

        confirmed.ShouldBe([A, B], ignoreOrder: true);
        _time.Elapsed.ShouldBe(250.Seconds());
    }

    [Fact]
    public async Task a_start_that_never_ends_costs_the_stall_timeout_and_no_more()
    {
        (await waitAsync([A], _ => report([], [A]))).ShouldBeEmpty();

        _time.Elapsed.ShouldBe(5.Minutes());
    }

    [Fact]
    public async Task one_answer_that_overtook_the_command_means_nothing()
    {
        var confirmed = await waitAsync([A], poll => poll switch
        {
            1 or 3 => report([], []),
            2 => report([], [A]),
            _ => report([A], [])
        });

        confirmed.ShouldBe([A]);
    }

    [Fact]
    public async Task a_poll_without_an_answer_counts_neither_way()
    {
        var confirmed = await waitAsync([A], poll => poll == 2 ? throw new TimeoutException() : report([], []));

        confirmed.ShouldBeEmpty();
        _polls.ShouldBe(3);
    }

    [Fact]
    public async Task progress_on_the_others_does_not_hide_the_one_that_got_lost()
    {
        var confirmed = await waitAsync([A, B, C], poll => poll switch
        {
            1 => report([A], [B]),
            2 => report([A], [B]),
            _ => report([A, B], [])
        });

        // C was missing from the first answer on, so nothing is left to wait for once B runs
        confirmed.ShouldBe([A, B], ignoreOrder: true);
        _polls.ShouldBe(3);
    }

    [Fact]
    public async Task what_is_still_starting_is_not_let_go_of_because_another_got_lost()
    {
        var confirmed = await waitAsync([A, B], poll => poll < 12 ? report([], [B]) : report([B], []));

        confirmed.ShouldBe([B]);
        _polls.ShouldBe(12);
    }

    [Fact]
    public async Task a_reply_that_came_in_at_the_last_moment_wins()
    {
        var confirmed = await waitAsync([A], poll =>
        {
            if (poll == 2) _reply.SetResult([A]);
            return report([], []);
        });

        confirmed.ShouldBe([A]);
    }

    [Fact]
    public async Task a_hand_over_waits_because_someone_else_sends_the_starts()
    {
        var confirmed = await waitAsync([A], poll => poll < 20 ? report([], []) : report([A], []), sentToDestination: false);

        confirmed.ShouldBe([A]);
        _polls.ShouldBe(20);
    }

    [Fact]
    public async Task an_agent_that_is_still_being_started_is_not_gone()
    {
        // The stop got lost, or has not arrived. Cascading the start now would put a second copy on another node
        var confirmed = await waitAsync([A], poll => poll switch
        {
            1 => report([], [A]),
            2 => report([A], []),
            _ => report([], [])
        }, AgentPresenceDirection.Gone);

        confirmed.ShouldBe([A]);
        _polls.ShouldBe(3);
    }

    [Fact]
    public async Task a_stop_that_got_lost_is_not_given_up_on_early()
    {
        // It still runs where it was
        (await waitAsync([A], _ => report([A], []), AgentPresenceDirection.Gone)).ShouldBeEmpty();

        _time.Elapsed.ShouldBe(5.Minutes());
    }

    // Every wait is over at once, and has taken as long as it was asked to
    private class TimePassesAtOnce : TimeProvider
    {
        private long _ticks;

        public TimeSpan Elapsed => TimeSpan.FromTicks(Volatile.Read(ref _ticks));
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Volatile.Read(ref _ticks);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Interlocked.Add(ref _ticks, dueTime.Ticks);
            ThreadPool.QueueUserWorkItem(_ => callback(state));
            return new Done();
        }

        private class Done : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}

/// <summary>
///     GH-7103. Which of the leader's commands give up early, and when the agent is placed again.
/// </summary>
public class commands_whose_start_got_lost
{
    private static readonly Uri A = new("fake://one");
    private static readonly Uri B = new("fake://two");

    private readonly NodeDestination _destination = new(Guid.NewGuid(), new Uri("fake://destination"));
    private readonly MockWolverineRuntime _runtime = new();
    private int _polls;

    public commands_whose_start_got_lost()
    {
        _runtime.Options.Durability.AgentProgressPollInterval = 5.Milliseconds();

        // Nothing ever answers the command itself
        var never = new TaskCompletionSource();
        _runtime.Agents.InvokeAsync(Arg.Any<NodeDestination>(), Arg.Any<IAgentCommand>()).Returns(never.Task);
        var neverStarted = new TaskCompletionSource<AgentsStarted>();
        _runtime.Agents.InvokeAsync<AgentsStarted>(Arg.Any<NodeDestination>(), Arg.Any<IAgentCommand>(), Arg.Any<TimeSpan?>())
            .Returns(neverStarted.Task);
    }

    private void answersAre(Func<int, AgentPresenceReport> answer)
    {
        _runtime.Agents
            .InvokeAsync<AgentPresenceReport>(_destination, Arg.Any<IAgentCommand>(), Arg.Any<TimeSpan?>())
            .Returns(_ => answer(Interlocked.Increment(ref _polls)));
    }

    private Task executeAsync(IAgentCommand command)
        => command.ExecuteAsync(_runtime, TestContext.Current.CancellationToken)
            // Only so that a failure does not take five minutes
            .WaitAsync(20.Seconds(), TestContext.Current.CancellationToken);

    [Fact]
    public async Task a_single_start()
    {
        answersAre(_ => new AgentPresenceReport([]) { Starting = [] });
        await executeAsync(new AssignAgent(A, _destination));
        _polls.ShouldBe(2);
    }

    [Fact]
    public async Task a_batch_of_starts()
    {
        answersAre(_ => new AgentPresenceReport([]) { Starting = [] });
        await executeAsync(new AssignAgents(_destination, [A, B]));
        _polls.ShouldBe(2);
    }

    [Fact]
    public async Task but_not_a_hand_over()
    {
        answersAre(poll => new AgentPresenceReport(poll < 10 ? [] : [A, B]) { Starting = [] });
        await executeAsync(new HandOver(new NodeDestination(Guid.NewGuid(), new Uri("fake://leaving")), _destination, [[A], [B]]));
        _polls.ShouldBe(10);
    }

    [Fact]
    public async Task the_agent_is_placed_again_a_minute_after_the_lost_command()
    {
        var options = new WolverineOptions { ApplicationAssembly = GetType().Assembly };
        options.Transports.NodeControlEndpoint = new FakeEndpoint("fake://self".ToUri(), EndpointRole.System);
        options.Durability.DurabilityAgentEnabled = false;

        var runtime = Substitute.For<IWolverineRuntime>();
        runtime.Options.Returns(options);
        runtime.DurabilitySettings.Returns(options.Durability);
        runtime.Observer.Returns(Substitute.For<IWolverineObserver>());

        var family = new FakeAgentFamily("fake");
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var leader = new NodeAgentController(runtime, Substitute.For<INodeAgentPersistence>(), [family],
            NullLogger<NodeAgentController>.Instance, CancellationToken.None) { TimeProvider = clock };

        var node = new WolverineNode { NodeId = options.UniqueNodeId, ControlUri = new Uri("fake://self") };
        node.Capabilities.AddRange(family.AllAgentUris());

        async Task<int> startsSentAsync()
            => (await leader.EvaluateAssignmentsAsync([node], new AgentRestrictions())).OfType<AssignAgents>().Sum(x => x.AgentIds.Length);

        (await startsSentAsync()).ShouldBe(12);

        clock.Advance(50.Seconds());
        (await startsSentAsync()).ShouldBe(0);

        clock.Advance(10.Seconds());
        (await startsSentAsync()).ShouldBe(12);
    }
}

/// <summary>
///     GH-7103, the other node's half: what it says about agents it was told to start and does not run yet.
/// </summary>
public class a_node_says_what_it_is_starting : IAsyncLifetime
{
    private static readonly Uri Unknown = new("slow://never-heard-of-it");

    private readonly SlowFamily _family = new();
    private readonly CancellationTokenSource _cancellation = new();
    private IHost _host = null!;
    private WolverineRuntime _runtime = null!;
    private NodeAgentController _controller = null!;
    private DeferredAgentCommandRunner _runner = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder().UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Durability.DurabilityAgentEnabled = false;
            opts.Durability.CheckAssignmentPeriod = 1.Hours();
            opts.Discovery.DisableConventionalDiscovery();
        }).StartAsync();

        _runtime = (WolverineRuntime)_host.Services.GetRequiredService<IWolverineRuntime>();

        // A host without a message store has none of its own
        _controller = new NodeAgentController(_runtime, Substitute.For<INodeAgentPersistence>(), [_family],
            NullLogger<NodeAgentController>.Instance, _cancellation.Token);
        _runtime.NodeController = _controller;
        _runner = new DeferredAgentCommandRunner(_runtime, _controller, _cancellation.Token);
    }

    public async ValueTask DisposeAsync()
    {
        _family.LetGo();
        await _cancellation.CancelAsync();
        _runtime.NodeController = null;
        await _host.StopAsync();
        _host.Dispose();
    }

    private static Uri[] agents(string name, int count)
        => Enumerable.Range(1, count).Select(i => new Uri($"slow://{name}-{i}")).ToArray();

    private void receive(params Uri[] starts)
        => _runner.TryEnqueue(new StartAgents(starts), "nobody waits for this", new Uri("local://nobody"), Guid.NewGuid())
            .ShouldBeTrue();

    private async Task<AgentPresenceReport> askAsync(params Uri[] uris)
        => (await new QueryAgentPresence(uris).ExecuteAsync(_runtime, CancellationToken.None)).Single()
            .ShouldBeOfType<AgentPresenceReport>();

    private static async Task eventuallyAsync(Func<Task<bool>> condition)
    {
        for (var i = 0; i < 600; i++)
        {
            if (await condition()) return;
            await Task.Delay(25);
        }

        throw new TimeoutException("This never became true");
    }

    [Fact]
    public async Task it_knows_nothing_of_an_agent_it_was_never_told_to_start()
    {
        var answer = await askAsync(Unknown);

        answer.Running.ShouldBeEmpty();
        answer.Starting.ShouldNotBeNull().ShouldBeEmpty();
    }

    [Fact]
    public async Task the_whole_batch_counts_and_so_do_the_batches_behind_it()
    {
        // Ten start at a time, and one batch at a time
        var first = agents("first", 25);
        var second = agents("second", 25);

        receive(first);
        receive(second);

        // Without waiting for anything, because there is no moment at which the node has the command and says nothing
        (await askAsync([.. first, .. second, Unknown])).Starting.ShouldBe([.. first, .. second], ignoreOrder: true);

        await eventuallyAsync(() => Task.FromResult(_family.Started >= 10));
        var answer = await askAsync([.. first, .. second, Unknown]);
        answer.Running.ShouldBeEmpty();
        answer.Starting.ShouldBe([.. first, .. second], ignoreOrder: true);

        _family.LetGo();
        await eventuallyAsync(async () => (await askAsync([.. first, .. second])).Running.Length == 50);
        await eventuallyAsync(async () => (await askAsync([.. first, .. second])).Starting!.Length == 0);
    }

    [Fact]
    public async Task a_batch_that_runs_inline_counts_as_a_whole_too()
    {
        var batch = agents("inline", 25);
        var execution = new StartAgents(batch).ExecuteAsync(_runtime, TestContext.Current.CancellationToken);

        (await askAsync(batch)).Starting.ShouldBe(batch, ignoreOrder: true);

        _family.LetGo();
        await execution;
        (await askAsync(batch)).Running.ShouldBe(batch, ignoreOrder: true);
    }

    [Fact]
    public async Task a_start_that_is_overdue_is_still_out_there()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        _controller.TimeProvider = clock;
        var stuck = agents("stuck", 1)[0];

        var starting = _controller.StartAgentAsync(stuck);
        for (var i = 0; i < 500 && !starting.IsCompleted; i++)
        {
            clock.Advance(1.Minutes());
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        // The node has given up on it, see an_agent_that_never_answers
        await Should.ThrowAsync<AgentStartingException>(starting);
        (await askAsync(stuck)).Starting.ShouldBe([stuck]);

        _family.LetGo();
        await eventuallyAsync(async () => (await askAsync(stuck)).Running.Length == 1);
    }

    [Fact]
    public async Task an_agent_with_a_later_stop_is_not_on_its_way_any_more()
    {
        var first = agents("first", 2);
        var second = agents("second", 2);
        receive(first);
        receive(second);

        // One of each: under way, and still queued
        await eventuallyAsync(() => Task.FromResult(_family.Started == 2));
        await _controller.StopAgentAsync(first[0]);
        await _controller.StopAgentAsync(second[0]);

        (await askAsync([.. first, .. second])).Starting.ShouldBe([first[1], second[1]], ignoreOrder: true);
    }

    private class SlowFamily : IAgentFamily
    {
        private readonly TaskCompletionSource _letGo = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _started;

        public int Started => Volatile.Read(ref _started);
        public void LetGo() => _letGo.TrySetResult();

        public string Scheme => "slow";
        public ValueTask<IReadOnlyList<Uri>> AllKnownAgentsAsync() => new([]);
        public ValueTask<IReadOnlyList<Uri>> SupportedAgentsAsync() => new([]);
        public ValueTask EvaluateAssignmentsAsync(AssignmentGrid assignments) => ValueTask.CompletedTask;

        public ValueTask<IAgent> BuildAgentAsync(Uri uri, IWolverineRuntime wolverineRuntime)
            => new(new SlowAgent(uri, this));

        private class SlowAgent(Uri uri, SlowFamily family) : IAgent
        {
            public Uri Uri { get; } = uri;
            public AgentStatus Status { get; private set; } = AgentStatus.Stopped;

            public async Task StartAsync(CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref family._started);
                await family._letGo.Task;
                Status = AgentStatus.Running;
            }

            public Task StopAsync(CancellationToken cancellationToken)
            {
                Status = AgentStatus.Stopped;
                return Task.CompletedTask;
            }
        }
    }
}

/// <summary>
///     GH-7103. The report between nodes of 7.5 and of 7.4, in both directions. The question itself has not changed.
/// </summary>
public class the_presence_report_during_a_rolling_upgrade
{
    private static readonly Uri A = new("fake://one");
    private static readonly Uri B = new("fake://two");

    // An event subscription of a tenant with a comma in its name, which switches the list to its other delimiter
    private static readonly Uri WithComma = new("event-subscriptions://marten/main/host.db/orders/all/v2/smith,jones");

    public static TheoryData<Uri[], Uri[]> Reports => new()
    {
        { [], [] },
        { [A], [] },
        { [], [A] },
        { [A], [B] },
        { [WithComma], [A] },
        { [A], [WithComma, B] }
    };

    [Theory]
    [MemberData(nameof(Reports))]
    public void a_new_leader_reads_both_parts(Uri[] running, Uri[] starting)
    {
        var read = (AgentPresenceReport)AgentPresenceReport.Read(
            new AgentPresenceReport(running) { Starting = starting }.Write());

        read.Running.ShouldBe(running);
        read.Starting.ShouldNotBeNull().ShouldBe(starting);
    }

    [Theory]
    [MemberData(nameof(Reports))]
    public void an_old_leader_reads_the_agents_that_run_and_nothing_else_it_asked_about(Uri[] running, Uri[] starting)
    {
        var bytes = new AgentPresenceReport(running) { Starting = starting }.Write();

        readAs74(bytes).Intersect([A, B, WithComma]).ShouldBe(running, ignoreOrder: true);
    }

    [Theory]
    [MemberData(nameof(Reports))]
    public void an_old_node_does_not_say_what_it_is_starting(Uri[] running, Uri[] _)
    {
        var read = (AgentPresenceReport)AgentPresenceReport.Read(writeAs74(running));

        read.Running.ShouldBe(running);
        read.Starting.ShouldBeNull();
    }

    [Fact]
    public void two_reports_that_differ_in_what_is_starting_are_not_equal()
    {
        var report = new AgentPresenceReport([A]) { Starting = [B] };

        report.ShouldBe(new AgentPresenceReport([A]) { Starting = [B] });
        report.ShouldNotBe(new AgentPresenceReport([A]) { Starting = [] });
        report.ShouldNotBe(new AgentPresenceReport([A]));
    }

    // AgentUriList as it was in 7.4. Don't change these two with the code
    private static byte[] writeAs74(Uri[] uris)
    {
        var texts = uris.Select(x => x.ToString()).ToArray();
        return Encoding.UTF8.GetBytes(texts.Any(x => x.Contains(',')) ? "\n" + string.Join("\n", texts) : string.Join(",", texts));
    }

    private static Uri[] readAs74(byte[] bytes)
    {
        var text = Encoding.UTF8.GetString(bytes);
        return text.Split(text.StartsWith('\n') ? '\n' : ',', StringSplitOptions.RemoveEmptyEntries)
            .Select(x => Uri.TryCreate(x, UriKind.Absolute, out var uri) ? uri : throw new FormatException(x))
            .ToArray();
    }
}
