using System.Collections.Concurrent;
using System.Diagnostics;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Transports;
using Wolverine.Transports.Stub;
using Wolverine.Util;
using Xunit;

namespace CoreTests.Runtime.WorkerQueues;

public record Gated7118(int Number);

public record GatedBatchItem7118(int Number);

public class Gated7118Handler
{
    public static readonly ConcurrentBag<int> Handled = new();
    public static TaskCompletionSource? Gate;

    public static async Task Handle(Gated7118 message)
    {
        if (Gate != null) await Gate.Task;
        Handled.Add(message.Number);
    }

    public static async Task Handle(GatedBatchItem7118[] items)
    {
        if (Gate != null) await Gate.Task;
        foreach (var item in items) Handled.Add(item.Number);
    }
}

/// <summary>
/// GH-7118. A NativeAck listener relied on its broker to stop delivering while it holds too many messages, but SQS,
/// Redis Streams, Pulsar, and Azure Service Bus without prefetch have no such limit. On those the listener's
/// BufferingLimits apply, and back pressure pauses the listener in place: it goes on settling the messages it holds.
/// </summary>
public class native_ack_back_pressure_7118 : IAsyncLifetime
{
    private IHost _host = null!;
    private WolverineRuntime theRuntime = null!;

    public async ValueTask InitializeAsync()
    {
        Gated7118Handler.Handled.Clear();
        Gated7118Handler.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType<Gated7118Handler>();
                opts.BatchMessagesOf<GatedBatchItem7118>(x =>
                {
                    x.BatchSize = 5;
                    x.TriggerTime = 50.Milliseconds();
                });
                opts.Durability.DrainTimeout = 2.Seconds();
            })
            .StartAsync(TestContext.Current.CancellationToken);

        theRuntime = (WolverineRuntime)_host.Services.GetRequiredService<IWolverineRuntime>();
    }

    public async ValueTask DisposeAsync()
    {
        Gated7118Handler.Gate?.TrySetResult();
        await _host.StopAsync();
        _host.Dispose();
        Gated7118Handler.Gate = null;
    }

    private async Task<(ListeningAgent, UnlimitedBrokerEndpoint)> startAsync(string name)
    {
        var endpoint = new UnlimitedBrokerEndpoint(name)
        {
            IsListener = true, Mode = EndpointMode.NativeAck, BufferingLimits = new BufferingLimits(10, 5)
        };
        endpoint.Compile(theRuntime);

        var agent = new ListeningAgent(endpoint, theRuntime);
        await agent.StartAsync();

        // Only the checks a test asks for, not the 2 second sweep of the runtime
        agent.BackPressure?.Dispose();

        return (agent, endpoint);
    }

    private BackPressureAgent checkerFor(ListeningAgent agent)
        => new(agent, agent.Endpoint, theRuntime.Observer, NullLogger.Instance);

    private static async Task deliverAsync<T>(UnlimitedBrokerEndpoint endpoint, IEnumerable<T> messages)
    {
        foreach (var message in messages)
        {
            await endpoint.Receiver!.ReceivedAsync(endpoint.Built.Last(),
                new Envelope(message!) { MessageType = typeof(T).ToMessageTypeName() });
        }
    }

    [Fact]
    public void native_ack_is_under_buffering_limits_only_when_the_broker_has_no_limit()
    {
        new UnlimitedBrokerEndpoint("unlimited") { Mode = EndpointMode.NativeAck }
            .ShouldEnforceBackPressure().ShouldBeTrue();
        new NativeAckStubEndpoint("limited", new StubTransport()) { Mode = EndpointMode.NativeAck }
            .ShouldEnforceBackPressure().ShouldBeFalse();

        // Inline holds no backlog, whatever the broker does
        new UnlimitedBrokerEndpoint("inline") { Mode = EndpointMode.Inline }.ShouldEnforceBackPressure().ShouldBeFalse();
    }

    [Fact]
    public async Task a_listener_over_its_limit_is_paused_in_place_and_settles_everything_it_holds()
    {
        var (agent, endpoint) = await startAsync("paused-7118");
        await using var _ = agent;
        using var checker = checkerFor(agent);
        var listener = endpoint.Built.Single();

        await deliverAsync(endpoint, Enumerable.Range(0, 20).Select(x => new Gated7118(x)));
        agent.QueueCount.ShouldBe(20);

        await checker.CheckNowAsync();

        agent.Status.ShouldBe(ListeningStatus.TooBusy);
        listener.Paused.ShouldBe(1);
        listener.Stopped.ShouldBe(0);

        Gated7118Handler.Gate!.SetResult();
        await waitUntil(() => listener.Completed.Count == 20);

        // Settled by the same listener, and nothing handed back to the broker
        listener.Deferred.ShouldBeEmpty();
        Gated7118Handler.Handled.Order().ShouldBe(Enumerable.Range(0, 20));

        // The 2 second sweep is off in this test, so only the prompt check can have resumed the listener
        await waitUntil(() => agent.Status == ListeningStatus.Accepting);
        listener.Resumed.ShouldBe(1);
        listener.Stopped.ShouldBe(0);
        endpoint.Built.Count.ShouldBe(1);
    }

    [Fact]
    public async Task messages_waiting_in_a_batch_count_towards_the_limit()
    {
        var (agent, endpoint) = await startAsync("batched-7118");
        await using var _ = agent;
        using var checker = checkerFor(agent);
        var listener = endpoint.Built.Single();

        await deliverAsync(endpoint, Enumerable.Range(0, 11).Select(x => new GatedBatchItem7118(x)));

        // Every one of them has left the receiver, for a batch whose handler is still busy
        await waitUntil(() => theRuntime.BatchingPendingCounts.PendingFor(endpoint.Uri) >= 10);

        await checker.CheckNowAsync();
        agent.Status.ShouldBe(ListeningStatus.TooBusy);
        listener.Paused.ShouldBe(1);

        Gated7118Handler.Gate!.SetResult();
        await waitUntil(() => agent.Status == ListeningStatus.Accepting);
        listener.Resumed.ShouldBe(1);
        await waitUntil(() => Gated7118Handler.Handled.Count == 11);
    }

    [Fact]
    public async Task a_listener_someone_paused_stays_paused_when_the_backlog_is_gone()
    {
        var (agent, endpoint) = await startAsync("person-7118");
        await using var _ = agent;
        using var checker = checkerFor(agent);
        var listener = endpoint.Built.Single();

        await deliverAsync(endpoint, Enumerable.Range(0, 20).Select(x => new Gated7118(x)));
        await checker.CheckNowAsync();
        agent.Status.ShouldBe(ListeningStatus.TooBusy);

        // What a circuit breaker, an error policy and a person all end in
        await agent.PauseAsync(1.Hours());
        agent.Status.ShouldBe(ListeningStatus.Paused);

        Gated7118Handler.Gate!.SetResult();
        await waitUntil(() => Gated7118Handler.Handled.Count > 0);
        await Task.Delay(BackPressureAgent.PromptResumeInterval * 5, TestContext.Current.CancellationToken);
        await checker.CheckNowAsync();

        agent.Status.ShouldBe(ListeningStatus.Paused);
        listener.Resumed.ShouldBe(0);
        endpoint.Built.Count.ShouldBe(1);
    }

    [Fact]
    public async Task a_native_ack_listener_under_buffering_limits_reports_them()
    {
        var endpoint = new UnlimitedBrokerEndpoint("snapshot-7118")
        {
            IsListener = true, Mode = EndpointMode.NativeAck, BufferingLimits = new BufferingLimits(300, 100)
        };
        await theRuntime.Endpoints.StartListenerAsync(endpoint, CancellationToken.None);

        var snapshot = theRuntime.Endpoints.CollectEndpointHealth()
            .Single(x => x.Uri == endpoint.Uri && x.Direction == EndpointDirection.Listening);

        snapshot.BufferLimit.ShouldBe(300);
        snapshot.InFlightLimit.ShouldBeNull();
    }

    private static async Task waitUntil(Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.Elapsed > 10.Seconds()) throw new TimeoutException();
            await Task.Delay(10);
        }
    }

    private class UnlimitedBrokerEndpoint : StubEndpoint
    {
        public UnlimitedBrokerEndpoint(string name) : base(name, new StubTransport())
        {
        }

        public IReceiver? Receiver { get; private set; }
        public List<PausableListener> Built { get; } = new();

        protected override bool supportsNativeAck => true;

        internal override bool BrokerLimitsUnsettledDeliveries => false;

        public override ValueTask<IListener> BuildListenerAsync(IWolverineRuntime runtime, IReceiver receiver)
        {
            Receiver = receiver;
            var listener = new PausableListener(Uri);
            Built.Add(listener);
            return ValueTask.FromResult<IListener>(listener);
        }
    }

    private class PausableListener(Uri address) : IPausesForBackPressure
    {
        public ConcurrentBag<Envelope> Completed { get; } = new();
        public ConcurrentBag<Envelope> Deferred { get; } = new();
        public int Paused { get; private set; }
        public int Resumed { get; private set; }
        public int Stopped { get; private set; }

        public Uri Address { get; } = address;
        public IHandlerPipeline? Pipeline => null;
        public bool PausesForBackPressure => true;

        public ValueTask PauseForBackPressureAsync()
        {
            Paused++;
            return ValueTask.CompletedTask;
        }

        public ValueTask ResumeAfterBackPressureAsync()
        {
            Resumed++;
            return ValueTask.CompletedTask;
        }

        public ValueTask CompleteAsync(Envelope envelope)
        {
            Completed.Add(envelope);
            return ValueTask.CompletedTask;
        }

        public ValueTask DeferAsync(Envelope envelope)
        {
            Deferred.Add(envelope);
            return ValueTask.CompletedTask;
        }

        public ValueTask StopAsync()
        {
            Stopped++;
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
