using System.Collections.Concurrent;
using System.Reflection;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.ComplianceTests;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Transports;
using Wolverine.Transports.Stub;
using Xunit;

namespace CoreTests.Transports;

/// <summary>
/// GH-7129. Most listeners receive as soon as they are built, before ListeningAgent has finished its start. When the rest
/// of the start failed, or the host stopped meanwhile, nobody stopped that listener: it went on receiving for as long as
/// the process lived, out of reach, and a retried start built a second one beside it. A database queue's listener kept
/// the queue's lock as well, so the next owner of the queue in that process never read it
/// </summary>
public class a_failed_start_leaves_no_listener_running_7129 : IAsyncLifetime
{
    private IHost _host = null!;
    private WolverineRuntime theRuntime = null!;
    private bool _stopped;

    public async ValueTask InitializeAsync()
    {
        HeldMessageHandler.Reset();

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.DrainTimeout = 10.Seconds();
                opts.Discovery.DisableConventionalDiscovery().IncludeType<HeldMessageHandler>();
            })
            .StartAsync(TestContext.Current.CancellationToken);

        theRuntime = (WolverineRuntime)_host.Services.GetRequiredService<IWolverineRuntime>();
    }

    public async ValueTask DisposeAsync()
    {
        HeldMessageHandler.Release();
        await stopHostAsync();
    }

    private async Task stopHostAsync()
    {
        if (_stopped) return;
        _stopped = true;

        await _host.StopAsync();
        _host.Dispose();
    }

    private static RecordingEndpoint endpointFor(string name, int listeners = 1)
    {
        return new RecordingEndpoint(name) { Mode = EndpointMode.BufferedInMemory, ListenerCount = listeners };
    }

    private Task startAsync(Endpoint endpoint) =>
        theRuntime.Endpoints.StartListenerAsync(endpoint, TestContext.Current.CancellationToken);

    [Fact]
    public async Task a_start_that_fails_after_the_listener_was_built_stops_and_disposes_it()
    {
        // The listener does not renew its leases, which ListeningAgent only finds out once it has it
        var endpoint = endpointFor("failed-start-1");
        endpoint.Mode = EndpointMode.NativeAck;
        endpoint.HoldsExpiringLease = true;

        (await Should.ThrowAsync<InvalidOperationException>(() => startAsync(endpoint)))
            .Message.ShouldContain(nameof(ISupportLeaseRenewal));

        var listener = endpoint.Built.ShouldHaveSingleItem();
        listener.Stopped.ShouldBe(1);
        listener.Disposed.ShouldBe(1);
    }

    [Fact]
    public async Task the_retried_start_is_the_only_one_running()
    {
        var endpoint = endpointFor("failed-start-2");
        endpoint.Mode = EndpointMode.NativeAck;
        endpoint.HoldsExpiringLease = true;

        (await Should.ThrowAsync<InvalidOperationException>(() => startAsync(endpoint)))
            .Message.ShouldContain(nameof(ISupportLeaseRenewal));

        endpoint.HoldsExpiringLease = false;
        await startAsync(endpoint);

        theRuntime.Endpoints.FindListeningAgent(endpoint.Uri)!.Status.ShouldBe(ListeningStatus.Accepting);
        endpoint.Built.Count.ShouldBe(2);
        endpoint.Built.Count(x => x.IsReceiving).ShouldBe(1);
    }

    [Fact]
    public async Task the_listeners_built_before_the_one_that_failed_are_stopped_too()
    {
        var endpoint = endpointFor("failed-start-3", listeners: 3);
        endpoint.FailBuild = 3;

        await Should.ThrowAsync<DivideByZeroException>(() => startAsync(endpoint));

        endpoint.Built.Count.ShouldBe(2);
        endpoint.Built.ShouldAllBe(x => !x.IsReceiving && x.Disposed == 1);
    }

    [Fact]
    public async Task what_the_listener_had_taken_is_finished_or_handed_back_before_it_is_disposed()
    {
        var endpoint = endpointFor("failed-start-4", listeners: 2);
        endpoint.MaxDegreeOfParallelism = 1;
        endpoint.FailBuild = 2;

        // The first listener has taken two messages by the time the second one fails: one is being handled, one waits
        endpoint.OnBuilt = async (listener, receiver) =>
        {
            foreach (var number in new[] { 1, 2 })
            {
                var envelope = ObjectMother.Envelope();
                envelope.Message = new HeldMessage(number);
                envelope.Listener = listener;
                await receiver.ReceivedAsync(listener, envelope);
            }

            await HeldMessageHandler.Started.Task.WaitAsync(10.Seconds());
        };

        var starting = startAsync(endpoint);
        await HeldMessageHandler.Started.Task.WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);

        // Stopped at once, but not disposed under the message that still runs
        var listener = endpoint.Built.Single();
        await waitForAsync(() => listener.Stopped == 1);
        await Task.Delay(250.Milliseconds(), TestContext.Current.CancellationToken);
        listener.Disposed.ShouldBe(0);

        HeldMessageHandler.Release();
        await Should.ThrowAsync<DivideByZeroException>(() =>
            starting.WaitAsync(20.Seconds(), TestContext.Current.CancellationToken));

        HeldMessageHandler.Handled.ShouldBe([1]);
        listener.Log.Count(x => x == "defer").ShouldBe(1);
        listener.Log.Last().ShouldBe("dispose");
    }

    [Fact]
    public async Task a_retry_cooldown_does_not_hold_up_a_failed_start()
    {
        var endpoint = endpointFor("failed-start-8", listeners: 2);
        endpoint.FailBuild = 2;

        HandlerPipeline? pipeline = null;
        endpoint.OnBuilt = (_, receiver) =>
        {
            pipeline = (HandlerPipeline)receiver.Pipeline;
            return Task.CompletedTask;
        };

        await Should.ThrowAsync<DivideByZeroException>(() => startAsync(endpoint));

        // What a retry cooldown waits on
        pipeline.ShouldNotBeNull().Stopping.IsCancellationRequested.ShouldBeTrue();
    }

    [Fact]
    public async Task a_listener_that_never_finishes_disposing_does_not_keep_the_next_start_waiting()
    {
        theRuntime.DurabilitySettings.DrainTimeout = 250.Milliseconds();

        var endpoint = endpointFor("failed-start-9", listeners: 2);
        endpoint.FailBuild = 2;
        endpoint.HangOnDispose = true;
        endpoint.Compile(theRuntime);

        var agent = new ListeningAgent(endpoint, theRuntime);
        await Should.ThrowAsync<DivideByZeroException>(() =>
            agent.StartAsync().AsTask().WaitAsync(10.Seconds(), TestContext.Current.CancellationToken));

        endpoint.HangOnDispose = false;
        await agent.StartAsync().AsTask().WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);
        agent.Status.ShouldBe(ListeningStatus.Accepting);
        endpoint.Built.Count(x => x.IsReceiving).ShouldBe(2);

        await agent.DisposeAsync();
    }

    [Fact]
    public async Task a_resume_from_back_pressure_that_fails_is_tried_again()
    {
        var endpoint = endpointFor("failed-start-5", listeners: 2);
        endpoint.Compile(theRuntime);

        await using var agent = new ListeningAgent(endpoint, theRuntime);
        await agent.StartAsync();
        await agent.MarkAsTooBusyAndStopReceivingAsync();
        agent.Status.ShouldBe(ListeningStatus.TooBusy);

        endpoint.FailBuild = 4;
        await Should.ThrowAsync<DivideByZeroException>(() => agent.ResumeFromBackPressureAsync().AsTask());

        // Still what the back pressure sweep looks for, so its next pass picks the listener up again
        agent.Status.ShouldBe(ListeningStatus.TooBusy);
        endpoint.Built.ShouldAllBe(x => !x.IsReceiving);

        (await agent.ResumeFromBackPressureAsync()).ShouldBeTrue();
        agent.Status.ShouldBe(ListeningStatus.Accepting);
        endpoint.Built.Count(x => x.IsReceiving).ShouldBe(2);
    }

    [Fact]
    public async Task a_listener_stopped_while_it_was_still_starting_does_not_come_up_afterwards()
    {
        var endpoint = endpointFor("failed-start-6");
        endpoint.HoldBuilds();
        endpoint.Compile(theRuntime);

        await using var agent = new ListeningAgent(endpoint, theRuntime);
        var starting = agent.StartAsync().AsTask();
        await endpoint.Building.Task.WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);

        // Finds nothing to stop yet
        await agent.StopAndDrainAsync();

        endpoint.ReleaseBuilds();
        await starting.WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);

        agent.Status.ShouldBe(ListeningStatus.Stopped);
        endpoint.Built.ShouldAllBe(x => !x.IsReceiving && x.Disposed == 1);

        // It can still be started again
        await agent.StartAsync();
        agent.Status.ShouldBe(ListeningStatus.Accepting);
        endpoint.Built.Count(x => x.IsReceiving).ShouldBe(1);
    }

    // A pause that began while the listener was not running yet, and had to wait for the end of an earlier detached stop
    [Fact]
    public async Task a_pause_overtaken_by_a_start_stops_the_listener_that_came_up()
    {
        var endpoint = endpointFor("failed-start-10");
        endpoint.Compile(theRuntime);

        await using var agent = new ListeningAgent(endpoint, theRuntime);
        await agent.StartAsync();
        await agent.PauseAsync(1.Minutes());

        endpoint.HoldBuilds();
        var starting = agent.StartAsync().AsTask();
        await waitForAsync(() => endpoint.Builds == 2);

        var detached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        typeof(ListeningAgent).GetField("_detachedStop", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(agent, detached.Task);
        var pausing = agent.PauseWithDrainAsync(1.Minutes()).AsTask();

        endpoint.ReleaseBuilds();
        await starting.WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);
        detached.SetResult();
        await pausing.WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);

        agent.Status.ShouldBe(ListeningStatus.Paused);
        endpoint.Built.ShouldAllBe(x => !x.IsReceiving);
    }

    [Fact]
    public async Task a_start_that_finishes_after_the_host_has_stopped_leaves_nothing_running()
    {
        var endpoint = endpointFor("failed-start-7");
        endpoint.HoldBuilds();

        var starting = startAsync(endpoint);
        await endpoint.Building.Task.WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);

        await stopHostAsync();
        endpoint.ReleaseBuilds();

        try
        {
            await starting.WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);
        }
        catch (Exception e) when (e is not TimeoutException)
        {
            // Whether it reports a failure does not matter here, only what it leaves behind
        }

        var listener = endpoint.Built.ShouldHaveSingleItem();
        listener.IsReceiving.ShouldBeFalse();
        listener.Disposed.ShouldBe(1);
    }

    private static async Task waitForAsync(Func<bool> condition)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTimeOffset.UtcNow > deadline) throw new TimeoutException("The condition was never met");
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }

    private class RecordingEndpoint(string name) : Wolverine.Transports.Stub.StubEndpoint(name, new StubTransport())
    {
        private readonly List<RecordingListener> _built = [];
        private TaskCompletionSource? _gate;
        private int _builds;

        public bool HoldsExpiringLease { get; set; }

        // Which call of BuildListenerAsync throws, counted from one
        public int FailBuild { get; set; }
        public bool HangOnDispose { get; set; }
        public int Builds => _builds;
        public Func<RecordingListener, IReceiver, Task>? OnBuilt { get; set; }
        public TaskCompletionSource Building { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<RecordingListener> Built => _built;

        protected override bool supportsNativeAck => true;
        protected internal override bool holdsExpiringLease => HoldsExpiringLease;

        public void HoldBuilds() => _gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        public void ReleaseBuilds() => _gate?.TrySetResult();

        public override async ValueTask<IListener> BuildListenerAsync(IWolverineRuntime runtime, IReceiver receiver)
        {
            if (++_builds == FailBuild) throw new DivideByZeroException("The broker refused this one");

            Building.TrySetResult();
            if (_gate != null) await _gate.Task;

            var listener = new RecordingListener(Uri, HangOnDispose);
            _built.Add(listener);
            if (OnBuilt != null) await OnBuilt(listener, receiver);
            return listener;
        }
    }

    private class RecordingListener(Uri address, bool hangOnDispose) : IListener
    {
        public ConcurrentQueue<string> Log { get; } = new();

        public int Stopped => Log.Count(x => x == "stop");
        public int Disposed => Log.Count(x => x == "dispose");
        public bool IsReceiving => Stopped == 0 && Disposed == 0;

        public Uri Address => address;
        public IHandlerPipeline? Pipeline => null;

        public ValueTask CompleteAsync(Envelope envelope) => record("complete");
        public ValueTask DeferAsync(Envelope envelope) => record("defer");
        public ValueTask StopAsync() => record("stop");

        public async ValueTask DisposeAsync()
        {
            await record("dispose");
            if (hangOnDispose) await Task.Delay(Timeout.Infinite);
        }

        private ValueTask record(string what)
        {
            Log.Enqueue(what);
            return ValueTask.CompletedTask;
        }
    }
}

public record HeldMessage(int Number);

[WolverineIgnore]
public class HeldMessageHandler
{
    private static TaskCompletionSource _gate = new();
    public static TaskCompletionSource Started { get; private set; } = new();
    public static ConcurrentQueue<int> Handled { get; } = new();

    public static void Reset()
    {
        _gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Handled.Clear();
    }

    public static void Release() => _gate.TrySetResult();

    public static async Task Handle(HeldMessage message)
    {
        Started.TrySetResult();
        await _gate.Task;
        Handled.Enqueue(message.Number);
    }
}
