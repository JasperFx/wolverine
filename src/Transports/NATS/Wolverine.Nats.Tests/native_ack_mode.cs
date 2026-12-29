using System.Collections.Concurrent;
using Bobcat;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using NATS.Net;
using Shouldly;
using Wolverine.Configuration;
using Wolverine.Nats.Internal;
using Wolverine.Runtime;
using Wolverine.Transports;
using Xunit;

namespace Wolverine.Nats.Tests;

#region messages and handler

public record NativeAckWork(int Number);

/// <summary>
/// Every execution is recorded WITH THE HOST THAT RAN IT, and each host is parked independently.
/// </summary>
/// <remarks>
/// Both of those exist because the obvious shape of this fixture -- one shared bag of numbers and one shared
/// <c>TaskCompletionSource</c> -- makes the dead-node test vacuous, and it was caught passing under
/// <c>BufferedInMemory()</c>, the very mode it claims to distinguish itself from. <c>IHost.Dispose()</c> does not
/// run <c>StopAsync</c>, so the "dead" host's handlers are still parked in-process; releasing one shared gate
/// then let the ZOMBIE FIRST HOST fill in the numbers the test was attributing to a redelivery on the second.
/// Keyed by service name, "the second host handled it" is a claim the first host cannot satisfy.
/// </remarks>
public static class NativeAckWorkTracking
{
    /// <summary>Every execution, including a duplicate one -- the redelivery tests count entries, not distinct values.</summary>
    public static readonly ConcurrentBag<(string Service, int Number)> Handled = new();

    private static readonly ConcurrentDictionary<string, TaskCompletionSource> Blocks = new();

    /// <summary>Park every handler running in this host until <see cref="Release" /> -- a node that dies mid-flight.</summary>
    public static void Block(string service)
    {
        Blocks[service] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public static void Release(string service)
    {
        if (Blocks.TryGetValue(service, out var tcs)) tcs.TrySetResult();
    }

    public static Task GateFor(string service) =>
        Blocks.TryGetValue(service, out var tcs) ? tcs.Task : Task.CompletedTask;

    /// <remarks>
    /// GH-5676. A host a test disposes while its handlers are parked leaves those handlers waiting in this process.
    /// Releasing them here let them finish and record into <see cref="Handled" /> after it was cleared, so the NEXT
    /// test found another test's work in the bag, e.g. "(redelivered-host, 301)" in a test that never started a
    /// redelivered-host. A parked handler of a dead node is cancelled instead, so it never records anything. The
    /// cancelled gate stays in place, so a handler of that node that only reaches it later is turned away too.
    /// </remarks>
    public static void Reset()
    {
        foreach (var tcs in Blocks.Values) tcs.TrySetCanceled();
        Handled.Clear();
    }

    public static int CountOf(int number) => Handled.Count(x => x.Number == number);

    public static IEnumerable<int> DistinctNumbersFor(string service, int start, int count)
    {
        return Handled
            .Where(x => x.Service == service && x.Number >= start && x.Number < start + count)
            .Select(x => x.Number)
            .Distinct()
            .OrderBy(x => x);
    }
}

public class NativeAckWorkHandler
{
    public async Task Handle(NativeAckWork message, IWolverineRuntime runtime)
    {
        var service = runtime.Options.ServiceName;

        await NativeAckWorkTracking.GateFor(service);

        NativeAckWorkTracking.Handled.Add((service, message.Number));
    }
}

#endregion

/// <summary>
/// GH-4053. NATS JetStream opts into <see cref="EndpointMode.NativeAck" />. The guarantee under test is the one
/// the mode exists for -- Buffered's throughput with Inline's no-loss behaviour -- plus the two things that are
/// specific to this transport: <c>AckWait</c> is a real clock that has to be renewed with <c>AckProgress</c>
/// while an envelope waits in a lane (GH-4048), and <c>MaxAckPending</c> is the prefetch that has to cover every
/// lane or the consumer stalls itself.
/// </summary>
/// <remarks>
/// Every test gets its own stream, subject and consumer name. These share one static tracking bag and one
/// broker, and the redelivery tests deliberately produce extra deliveries -- a shared subject would let one
/// test's redelivery land in another test's assertion.
/// </remarks>
[Collection("NATS Integration")]
public class native_ack_mode : IAsyncLifetime
{
    private readonly NatsContainerFixture _fixture;

    public native_ack_mode(NatsContainerFixture fixture)
    {
        _fixture = fixture;
    }

    public ValueTask InitializeAsync()
    {
        NativeAckWorkTracking.Reset();
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        NativeAckWorkTracking.Reset();
        return ValueTask.CompletedTask;
    }

    private sealed record Topology(string Stream, string Subject, string Consumer);

    private static Topology topologyFor(string label)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        return new Topology($"NACK_{label}_{suffix}".ToUpperInvariant(), $"nack.{label}.{suffix}",
            $"nack-{label}-{suffix}");
    }

    private Task<IHost> startHostAsync(Topology topology, string serviceName, TimeSpan? ackWait = null,
        Action<Wolverine.Nats.Configuration.NatsListenerConfiguration>? configure = null)
    {
        return Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = serviceName;

                opts.UseNats(_fixture.ConnectionString)
                    .AutoProvision()
                    .DefineWorkQueueStream(topology.Stream, _ => { }, topology.Subject);

                opts.Discovery.DisableConventionalDiscovery().IncludeType<NativeAckWorkHandler>();
                opts.Policies.DisableConventionalLocalRouting();

                var listener = opts.ListenToNatsSubject(topology.Subject)
                    .UseJetStream(topology.Stream, topology.Consumer)
                    .ProcessInParallelWithNativeAcks();

                if (ackWait.HasValue)
                {
                    listener.AckWait(ackWait.Value);
                }

                configure?.Invoke(listener);

                // Deliberately NOT SendInline(). Publishing to a subject this host also listens to resolves to
                // the SAME NatsEndpoint, and EndpointMode is one property on it -- so SendInline() would set
                // Mode = Inline and silently downgrade the listener out of NativeAck. It is also unnecessary:
                // NativeAck already sends through the inline sending agent (Endpoint.SendsInline, GH-4073).
                opts.PublishMessage<NativeAckWork>().ToNatsSubject(topology.Subject)
                    .UseJetStream(topology.Stream);
            }).StartAsync();
    }

    [Fact]
    public async Task the_endpoint_really_is_in_native_ack_mode()
    {
        var topology = topologyFor("mode");
        using var host = await startHostAsync(topology, "mode-host");
        var runtime = host.Services.GetRequiredService<IWolverineRuntime>();

        var endpoint = runtime.Endpoints
            .ActiveListeners()
            .Select(x => x.Endpoint)
            .OfType<NatsEndpoint>()
            .Single(x => x.Subject == topology.Subject);

        endpoint.Mode.ShouldBe(EndpointMode.NativeAck);

        // MaxAckPending IS the back pressure for this mode, so no in-process BackPressureAgent
        endpoint.ShouldEnforceBackPressure().ShouldBeFalse();

        // GH-4048: AckWait is a real clock, so this endpoint has to declare the lease -- and having declared it,
        // ListeningAgent.assertLeaseRenewalContract refuses to START a NativeAck listener that cannot renew.
        // The successful bootstrap above is therefore the real assertion that NatsListener implements
        // ISupportLeaseRenewal; these two name the halves so a regression says which one broke.
        endpoint.holdsExpiringLease.ShouldBeTrue();
        typeof(ISupportLeaseRenewal).IsAssignableFrom(typeof(NatsListener)).ShouldBeTrue();
    }

    /// <summary>
    /// MaxAckPending is this transport's prefetch equivalent, and the value has to reach the SERVER -- asserting
    /// the endpoint property alone would pass even if the consumer config never carried it.
    /// </summary>
    [Fact]
    public async Task max_ack_pending_covers_every_lane_and_reaches_the_server()
    {
        var topology = topologyFor("pending");
        using var host = await startHostAsync(topology, "pending-host",
            configure: l => l.MaximumParallelMessages(6).PartitionProcessingByGroupId(PartitionSlots.Five));

        var config = await consumerConfigAsync(topology);

        // Six parallel lanes beats five partition slots, doubled so no lane waits on the next delivery
        config.MaxAckPending.ShouldBe(12);
    }

    [Fact]
    public async Task ack_wait_override_reaches_the_server()
    {
        var topology = topologyFor("ackwait");
        using var host = await startHostAsync(topology, "ackwait-host", 7.Seconds());

        var config = await consumerConfigAsync(topology);
        config.AckWait.ShouldBe(7.Seconds());
    }

    [Fact]
    public async Task messages_are_processed_end_to_end()
    {
        var topology = topologyFor("e2e");
        using var host = await startHostAsync(topology, "e2e-host");
        var bus = host.MessageBus();

        for (var i = 0; i < 10; i++)
        {
            await bus.SendAsync(new NativeAckWork(i));
        }

        await waitForAsync(() => NativeAckWorkTracking.DistinctNumbersFor("e2e-host", 0, 10).Count() >= 10,
            30.Seconds());

        NativeAckWorkTracking.DistinctNumbersFor("e2e-host", 0, 10).ShouldBe(Enumerable.Range(0, 10));
    }

    /// <summary>
    /// GH-4048 for this transport. A NativeAck delivery is held unsettled for lane queue time PLUS handler time,
    /// and JetStream redelivers anything still unacked after <c>AckWait</c>. With <c>AckProgress</c> renewal a
    /// handler that runs for several times <c>AckWait</c> is still exactly one execution; without it the server
    /// hands the same message out again while the first copy is still running.
    /// </summary>
    [Fact]
    public async Task a_delivery_held_far_past_ack_wait_is_not_redelivered()
    {
        var topology = topologyFor("lease");
        NativeAckWorkTracking.Block("lease-host");

        // AckWait of 3s means the renewal tick is 1.5s, and parking for 12s spans four AckWait windows
        using var host = await startHostAsync(topology, "lease-host", 3.Seconds());
        var bus = host.MessageBus();

        await bus.SendAsync(new NativeAckWork(42));

        // Let it reach the parked handler, then hold it there well past several AckWait windows
        await waitForAsync(() => queueDepth(host, topology) > 0 || NativeAckWorkTracking.CountOf(42) > 0,
            15.Seconds());
        // Nothing runs -- the handler is still parked, and the lease is renewed the whole time
        (await SpecAssert.ContinuallyAsync("NativeAckWorkTracking.CountOf(42)", () => NativeAckWorkTracking.CountOf(42), 0,
                12.Seconds(), interval: 250.Milliseconds(), cancellation: TestContext.Current.CancellationToken))
            .ShouldBeTrue("NativeAckWorkTracking.CountOf(42) stays 0 for 12.Seconds()");

        NativeAckWorkTracking.Release("lease-host");

        await waitForAsync(() => NativeAckWorkTracking.CountOf(42) >= 1, 15.Seconds());

        // Watch for any redelivery the server was going to make: exactly one, throughout
        (await SpecAssert.ContinuallyAsync("NativeAckWorkTracking.CountOf(42)", () => NativeAckWorkTracking.CountOf(42), 1,
                5.Seconds(), interval: 250.Milliseconds(), cancellation: TestContext.Current.CancellationToken))
            .ShouldBeTrue("NativeAckWorkTracking.CountOf(42) stays 1 for 5.Seconds()");
    }

    /// <summary>
    /// The whole point of the mode. Under BufferedInMemory these messages are acked the instant they arrive, so a
    /// node that dies before the handler finishes loses every one of them. Under NativeAck nothing is acked until
    /// the handler succeeds, so once the dead node stops renewing, JetStream redelivers all of them at AckWait.
    /// </summary>
    /// <remarks>
    /// <para>GH-4095. This is the GRACEFUL case: <c>host.Dispose()</c> drains, because
    /// <c>WolverineRuntime.DisposeAsync</c> calls <c>StopAsync</c> when the runtime has not already stopped.
    /// What it establishes is that nothing is settled ahead of its handler, so work parked in a lane at
    /// shutdown comes back rather than vanishing. It does NOT establish crash safety.</para>
    ///
    /// <para><b>There is deliberately no hard-kill counterpart, and it is not an oversight.</b> The RabbitMQ
    /// suite has one -- the broker is asked to drop the node's connection, which invalidates the channel and
    /// the delivery tag with it -- and that approach was measured against this transport and does not work
    /// here:
    /// a JetStream ack is just a publish to the message's reply subject. Capturing that subject, dropping the
    /// node's connection, and then publishing the ack from a <i>different</i> connection was accepted by the
    /// server, taking <c>num_ack_pending</c> from 1 to 0. The ack is not bound to the connection that received
    /// the message, so a reconnecting client heals straight over a severed socket.</para>
    ///
    /// <para>Reaching the crash shape on this transport -- work completed, acknowledgement lost -- needs the
    /// process killed rather than the connection, which these in-process suites cannot do. Full measurements
    /// for every transport are recorded on GH-4095.</para>
    /// </remarks>
    [Fact]
    public async Task nothing_is_acked_until_the_handler_succeeds_so_a_draining_node_loses_nothing()
    {
        var topology = topologyFor("redelivery");

        // The dying node's handlers park FOREVER and are never released. That is what makes the final assertion
        // unfakeable: IHost.Dispose() does not run StopAsync, so those handlers are still sitting in this
        // process, and a shared release gate would let them -- not the second host -- satisfy the assertion.
        NativeAckWorkTracking.Block("dying-host");

        var firstHost = await startHostAsync(topology, "dying-host", 3.Seconds());
        var bus = firstHost.MessageBus();

        for (var i = 0; i < 5; i++)
        {
            await bus.SendAsync(new NativeAckWork(100 + i));
        }

        // Let the deliveries actually reach the parked handlers before killing the node
        await waitForAsync(() => queueDepth(firstHost, topology) > 0, 20.Seconds());
        await Task.Delay(2.Seconds(), TestContext.Current.CancellationToken);

        // The node shuts down mid-flight, having acked nothing. GH-4095: Dispose() DRAINS --
        // WolverineRuntime.DisposeAsync calls StopAsync -- so this is a tidy shutdown, not a crash
        firstHost.Dispose();

        NativeAckWorkTracking.Handled.ShouldBeEmpty();

        // A fresh node -- which is NOT parked -- picks up every redelivered message
        using var secondHost = await startHostAsync(topology, "surviving-host", 3.Seconds());

        await waitForAsync(() => NativeAckWorkTracking.DistinctNumbersFor("surviving-host", 100, 5).Count() >= 5,
            60.Seconds());

        NativeAckWorkTracking.DistinctNumbersFor("surviving-host", 100, 5).ShouldBe(Enumerable.Range(100, 5));

        // ...and the dead node never handled any of them, so nothing above can be explained by the zombie
        NativeAckWorkTracking.DistinctNumbersFor("dying-host", 100, 5).ShouldBeEmpty();
    }

    /// <summary>
    /// GH-5533. Puts a JetStream redelivery of an in-flight message in front of the SAME receiver: AckWait is 2s and
    /// the AckProgress ceiling is 3s, so Wolverine stops renewing almost at once and the server redelivers each
    /// message while its first delivery is still parked. Waits until the server reports one redelivery per message.
    /// </summary>
    private async Task<IHost> startWithInFlightRedeliveriesAsync(Topology topology, string service, int start,
        int count)
    {
        NativeAckWorkTracking.Block(service);

        var host = await startHostAsync(topology, service, 2.Seconds(),
            l => l.MaximumAckExtension(3.Seconds()).WithInMemoryIdempotency());

        var bus = host.MessageBus();
        for (var i = 0; i < count; i++)
        {
            await bus.SendAsync(new NativeAckWork(start + i));
        }

        var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        ConsumerInfo info;
        do
        {
            await Task.Delay(100, TestContext.Current.CancellationToken);
            info = await consumerInfoAsync(topology);
        } while (info.NumRedelivered < count && DateTimeOffset.UtcNow < deadline);

        info.NumRedelivered.ShouldBeGreaterThanOrEqualTo(count);

        // The guard used to ack those redeliveries, settling the messages while their originals were parked
        info.NumAckPending.ShouldBe(count);
        NativeAckWorkTracking.Handled.ShouldBeEmpty();

        return host;
    }

    [Fact]
    public async Task an_in_flight_redelivery_is_not_acked_so_a_draining_node_still_loses_nothing()
    {
        var topology = topologyFor("inflight-drain");

        // Disposed straight away: JetStream's MaxDeliver (5) is the budget every lapse spends
        var firstHost = await startWithInFlightRedeliveriesAsync(topology, "redelivered-host", 300, 3);
        firstHost.Dispose();

        NativeAckWorkTracking.Handled.ShouldBeEmpty();

        using var secondHost = await startHostAsync(topology, "after-host", 2.Seconds(),
            l => l.WithInMemoryIdempotency());

        await waitForAsync(() => NativeAckWorkTracking.DistinctNumbersFor("after-host", 300, 3).Count() >= 3,
            60.Seconds());

        NativeAckWorkTracking.DistinctNumbersFor("after-host", 300, 3).ShouldBe(Enumerable.Range(300, 3));
        NativeAckWorkTracking.DistinctNumbersFor("redelivered-host", 300, 3).ShouldBeEmpty();
    }

    [Fact]
    public async Task an_in_flight_redelivery_is_acked_once_the_original_succeeds()
    {
        var topology = topologyFor("inflight-settle");

        using var host = await startWithInFlightRedeliveriesAsync(topology, "settling-host", 400, 3);

        NativeAckWorkTracking.Release("settling-host");

        await waitForAsync(() => NativeAckWorkTracking.DistinctNumbersFor("settling-host", 400, 3).Count() >= 3,
            30.Seconds());
        NativeAckWorkTracking.DistinctNumbersFor("settling-host", 400, 3).ShouldBe(Enumerable.Range(400, 3));

        // Nothing left pending, and nothing came back to run a second time across two more AckWait windows
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while ((await consumerInfoAsync(topology)).NumAckPending > 0 && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }

        (await consumerInfoAsync(topology)).NumAckPending.ShouldBe(0);
        (await SpecAssert.ContinuallyAsync("handled 400-402",
                () => NativeAckWorkTracking.Handled.Count(x => x.Number >= 400 && x.Number < 403), 3, 5.Seconds(),
                interval: 250.Milliseconds(), cancellation: TestContext.Current.CancellationToken))
            .ShouldBeTrue("messages 400-402 stay handled exactly once each for 5.Seconds()");
    }

    private async Task<ConsumerInfo> consumerInfoAsync(Topology topology)
    {
        await using var connection = new NatsConnection(new NatsOpts { Url = _fixture.ConnectionString });
        await connection.ConnectAsync();

        var js = connection.CreateJetStreamContext();
        var consumer = await js.GetConsumerAsync(topology.Stream, topology.Consumer,
            TestContext.Current.CancellationToken);

        return consumer.Info;
    }

    private async Task<ConsumerConfig> consumerConfigAsync(Topology topology)
    {
        await using var connection = new NatsConnection(new NatsOpts { Url = _fixture.ConnectionString });
        await connection.ConnectAsync();

        var js = connection.CreateJetStreamContext();
        var consumer = await js.GetConsumerAsync(topology.Stream, topology.Consumer,
            TestContext.Current.CancellationToken);

        return consumer.Info.Config;
    }

    private static int queueDepth(IHost host, Topology topology)
    {
        var runtime = host.Services.GetRequiredService<IWolverineRuntime>();
        var circuit = runtime.Endpoints.FindListenerCircuit(new Uri($"nats://subject/{topology.Subject}"));
        return circuit?.QueueCount ?? 0;
    }

    private static async Task waitForAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (!condition() && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
    }
}

/// <summary>
/// GH-4053. Core NATS is out of scope for this mode and has to say so. A core subscription delivers a message
/// once and forgets it -- there is no unacknowledged delivery to hold and nothing to hand back when a node dies
/// -- so a "native ack" core listener would be BufferedInMemory with a false no-loss promise.
/// </summary>
[Collection("NATS Integration")]
public class core_nats_rejects_native_ack
{
    private readonly NatsContainerFixture _fixture;

    public core_nats_rejects_native_ack(NatsContainerFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task a_core_nats_listener_refuses_the_mode_at_bootstrap()
    {
        var ex = await Should.ThrowAsync<InvalidListenerConfigurationException>(async () =>
        {
            using var host = await Host.CreateDefaultBuilder()
                .UseWolverine(opts =>
                {
                    opts.UseNats(_fixture.ConnectionString);
                    opts.Policies.DisableConventionalLocalRouting();

                    // No UseJetStream() -- this is a plain core NATS subject
                    opts.ListenToNatsSubject("core.native.ack").ProcessInParallelWithNativeAcks();
                }).StartAsync();
        });

        ex.Message.ShouldContain("JetStream");
        ex.Message.ShouldContain("Core NATS");
    }

    /// <summary>
    /// The refusal has to survive the fluent calls being written in either order. Both <c>UseJetStream()</c> and
    /// <c>ProcessInParallelWithNativeAcks()</c> are applied as delayed configuration, so answering the JetStream
    /// question inside the <c>Mode</c> setter's predicate would make it order-dependent -- accepting one spelling
    /// and refusing the identical other. GH-4047's validateModeConfiguration hook runs over the FINAL state,
    /// which is why this passes both ways round.
    /// </summary>
    [Fact]
    public async Task native_acks_are_accepted_whichever_order_the_fluent_calls_are_written_in()
    {
        foreach (var nativeAcksFirst in new[] { true, false })
        {
            var suffix = Guid.NewGuid().ToString("N")[..8];
            var subject = $"nack.order.{suffix}";
            var stream = $"NACK_ORDER_{suffix}".ToUpperInvariant();

            using var host = await Host.CreateDefaultBuilder()
                .UseWolverine(opts =>
                {
                    opts.UseNats(_fixture.ConnectionString)
                        .AutoProvision()
                        .DefineWorkQueueStream(stream, _ => { }, subject);

                    opts.Policies.DisableConventionalLocalRouting();

                    var listener = opts.ListenToNatsSubject(subject);
                    if (nativeAcksFirst)
                    {
                        listener.ProcessInParallelWithNativeAcks().UseJetStream(stream, $"nack-order-{suffix}");
                    }
                    else
                    {
                        listener.UseJetStream(stream, $"nack-order-{suffix}").ProcessInParallelWithNativeAcks();
                    }
                }).StartAsync(TestContext.Current.CancellationToken);

            var runtime = host.Services.GetRequiredService<IWolverineRuntime>();
            runtime.Endpoints.ActiveListeners()
                .Select(x => x.Endpoint)
                .OfType<NatsEndpoint>()
                .Single(x => x.Subject == subject)
                .Mode.ShouldBe(EndpointMode.NativeAck);
        }
    }

    [Fact]
    public void a_core_nats_endpoint_declares_no_expiring_lease()
    {
        using var host = Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseNats(_fixture.ConnectionString);
                opts.Policies.DisableConventionalLocalRouting();
                opts.ListenToNatsSubject("core.no.lease");
            }).Build();

        var options = host.Services.GetRequiredService<WolverineOptions>();
        var endpoint = options.Transports.AllEndpoints()
            .OfType<NatsEndpoint>()
            .Single(x => x.Subject == "core.no.lease");

        endpoint.UseJetStream.ShouldBeFalse();

        // There is no clock on a core NATS delivery, so there is nothing to renew and nothing to assert about
        endpoint.holdsExpiringLease.ShouldBeFalse();
    }
}

/// <summary>
/// GH-4053. Evidence for the DoubleAck decision in <c>NatsListener.RenewLeasesAsync</c>, taken straight against
/// the NATS client rather than through Wolverine.
///
/// <para>
/// <c>ISupportLeaseRenewal.RenewLeasesAsync</c> has to return the subset it could NOT renew. A bare
/// <c>AckProgressAsync</c> cannot ever produce that subset: it publishes to the message's reply subject and
/// returns, so it succeeds identically whether the consumer is alive or was deleted a minute ago. With
/// <c>DoubleAck</c> the same call becomes a request the server has to answer, and a lease that no longer exists
/// surfaces as an exception.
/// </para>
/// </summary>
[Collection("NATS Integration")]
public class jetstream_ack_progress_semantics
{
    private readonly NatsContainerFixture _fixture;

    public jetstream_ack_progress_semantics(NatsContainerFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task double_ack_is_what_makes_a_dead_lease_observable()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var stream = $"WPI_{suffix}".ToUpperInvariant();
        var subject = $"wpi.{suffix}";
        var consumerName = $"wpi-{suffix}";

        var token = TestContext.Current.CancellationToken;

        await using var connection = new NatsConnection(new NatsOpts { Url = _fixture.ConnectionString });
        await connection.ConnectAsync();
        var js = connection.CreateJetStreamContext();

        await js.CreateStreamAsync(new StreamConfig(stream, [subject]), token);
        await js.CreateOrUpdateConsumerAsync(stream, new ConsumerConfig
        {
            Name = consumerName,
            DurableName = consumerName,
            AckPolicy = ConsumerConfigAckPolicy.Explicit,
            AckWait = 5.Minutes()
        }, token);

        await js.PublishAsync(subject, new byte[] { 1, 2, 3 }, cancellationToken: token);

        var consumer = await js.GetConsumerAsync(stream, consumerName, token);
        var message = await consumer.NextAsync<byte[]>(cancellationToken: token);
        message.ShouldNotBeNull();

        // While the consumer is alive, a DoubleAck AckProgress round trips cleanly
        await Should.NotThrowAsync(async () =>
            await message!.AckProgressAsync(new AckOpts { DoubleAck = true }, token));

        // Now the lease is gone -- there is no consumer to extend AckWait on any more
        await js.DeleteConsumerAsync(stream, consumerName, token);

        // Fire-and-forget cannot tell. This is the assertion that rules the cheaper option out: it is not a
        // weaker signal, it is NO signal, and RenewLeasesAsync would report an empty refusal list forever.
        await Should.NotThrowAsync(async () => await message!.AckProgressAsync(cancellationToken: token));

        // DoubleAck can tell, which is the whole reason NatsListener pays for the round trip
        await Should.ThrowAsync<Exception>(async () =>
            await message!.AckProgressAsync(new AckOpts { DoubleAck = true }, token));

        await js.DeleteStreamAsync(stream, token);
    }
}
