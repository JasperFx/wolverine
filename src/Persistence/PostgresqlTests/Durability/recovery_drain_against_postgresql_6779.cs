using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Wolverine;
using Wolverine.ComplianceTests.DestinationIsolation;
using Wolverine.Configuration;
using Wolverine.Persistence.Durability;
using Wolverine.Postgresql;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports;
using Wolverine.Util;
using Xunit;

namespace PostgresqlTests.Durability;

/// <summary>
///     GH-6779, superseding #6768. Two nodes draining one destination's outbox at the same moment, page after page,
///     against a real PostgreSQL store: every row is claimed by one node only (the GH-6215 conditional claim) and sent
///     exactly once (the GH-6200 read-back), and the outbox ends up empty. Neither durability agent polls on its own;
///     the test runs both drains
/// </summary>
public class outbox_recovery_drain_across_two_nodes_6779 : IAsyncLifetime
{
    private const string Schema = "drain_two_nodes_6779";
    private const string DestinationName = "drain-two-nodes-6779";

    private IHost _first = null!;
    private IHost _second = null!;
    private GatedEndpoint _firstDestination = null!;
    private GatedEndpoint _secondDestination = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static Task<IHost> startAsync(Action<GatedEndpoint> destination)
    {
        return Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "OutboxDrain6779";
                opts.Discovery.DisableConventionalDiscovery();
                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, Schema);
                opts.Durability.Mode = DurabilityMode.Balanced;

                // Only the drains the test runs; the polling time is each drain's time budget
                opts.Durability.ScheduledJobFirstExecution = 1.Hours();
                opts.Durability.ScheduledJobPollingTime = 30.Seconds();
                opts.Durability.RecoveryBatchSize = 10;

                var endpoint = opts.Transports.GetOrCreate<GatedTransport>().Endpoints[DestinationName];
                endpoint.Mode = EndpointMode.Durable;
                destination(endpoint);

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync(Token);
    }

    public async ValueTask InitializeAsync()
    {
        _first = await startAsync(x => _firstDestination = x);
        await _first.ResetResourceState();
        _second = await startAsync(x => _secondDestination = x);
    }

    public async ValueTask DisposeAsync()
    {
        await _second.StopAsync();
        _second.Dispose();
        await _first.StopAsync();
        _first.Dispose();
    }

    [Fact]
    public async Task two_nodes_draining_one_destination_send_every_row_exactly_once()
    {
        const int rows = 500;
        var destination = GatedTransport.ToUri(DestinationName);

        var first = _first.GetRuntime();
        var second = _second.GetRuntime();
        first.DurabilitySettings.AssignedNodeNumber.ShouldNotBe(second.DurabilitySettings.AssignedNodeNumber);

        var envelopes = Enumerable.Range(0, rows).Select(_ =>
        {
            var message = new RecoveredOutboxMessage(Guid.NewGuid());
            return new Envelope(message)
            {
                Id = Guid.NewGuid(),
                Destination = destination,
                Status = EnvelopeStatus.Outgoing,
                OwnerId = TransportConstants.AnyNode,
                MessageType = message.GetType().ToMessageTypeName(),
                ContentType = "application/json",
                Data = "{}"u8.ToArray(),
                SentAt = DateTimeOffset.UtcNow
            };
        }).ToList();

        await first.Storage.Outbox.StoreOutgoingAsync(envelopes, TransportConstants.AnyNode);

        var drains = await Task.WhenAll(
            DestinationRecovery.DrainOutgoingAsync(first.Storage,
                DestinationRecovery.SendingAgentForRecovery(first, destination), first.DurabilitySettings,
                NullLogger.Instance, null, Token),
            DestinationRecovery.DrainOutgoingAsync(second.Storage,
                DestinationRecovery.SendingAgentForRecovery(second, destination), second.DurabilitySettings,
                NullLogger.Instance, null, Token));

        // Between them they took every page, and each stopped at the end of the outbox rather than at a limit
        drains.ShouldAllBe(x => x.StoppedBy == RecoveryDrainStop.ShortPage || x.StoppedBy == RecoveryDrainStop.Halted);

        var sent = _firstDestination.Sent.Concat(_secondDestination.Sent).ToList();
        sent.Count.ShouldBe(rows, "every row is sent, and none twice");
        sent.Distinct().Count().ShouldBe(rows);
        sent.OrderBy(x => x).ShouldBe(envelopes.Select(x => x.Id).OrderBy(x => x));

        // Each sending agent deletes the rows it sent
        using var timeout = new CancellationTokenSource(15.Seconds());
        while ((await first.Storage.Admin.AllOutgoingAsync()).Count > 0)
        {
            await Task.Delay(50, timeout.Token);
        }
    }
}

/// <summary>
///     GH-6779. One pass of inbox recovery against a real PostgreSQL store and a listener whose handler is slower than
///     the claim loop. It used to stop the first time the listener had no room, after about one buffer's worth; it now
///     waits for the listener to come down to its restart limit and goes on, so the one pass takes the whole backlog,
///     and the listener never holds more than its buffering limits
/// </summary>
public class inbox_recovery_drain_against_postgresql_6779 : IAsyncLifetime
{
    private const string Schema = "inbox_drain_6779";
    private const string QueueName = "inbox-drain-6779";

    private IHost _host = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        SlowInboxDrainHandler.Reset();

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "InboxDrain6779";
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(SlowInboxDrainHandler));
                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, Schema);
                opts.Durability.Mode = DurabilityMode.Solo;

                // Only the recovery the test runs; the polling time is its time budget
                opts.Durability.ScheduledJobFirstExecution = 1.Hours();
                opts.Durability.ScheduledJobPollingTime = 60.Seconds();
                opts.Durability.RecoveryBatchSize = 10;

                opts.LocalQueue(QueueName).UseDurableInbox().Sequential();

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync(Token);

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task one_pass_takes_the_whole_backlog_of_a_slow_listener_without_overfilling_it()
    {
        const int rows = 300;
        var runtime = _host.GetRuntime();
        var destination = new Uri($"local://{QueueName}");
        var serializer = runtime.Options.DefaultSerializer;

        var envelopes = Enumerable.Range(0, rows).Select(_ =>
        {
            var message = new SlowInboxDrainMessage(Guid.NewGuid());
            var envelope = new Envelope(message)
            {
                Id = message.Id,
                Destination = destination,
                Status = EnvelopeStatus.Incoming,
                OwnerId = TransportConstants.AnyNode,
                ContentType = serializer.ContentType,
                MessageType = typeof(SlowInboxDrainMessage).ToMessageTypeName(),
                SentAt = DateTimeOffset.UtcNow
            };
            envelope.Data = serializer.Write(envelope);
            return envelope;
        }).ToList();

        await runtime.Storage.Inbox.StoreIncomingAsync(envelopes);

        var circuit = runtime.Endpoints.FindListenerCircuit(destination)!;
        circuit.Endpoint.BufferingLimits = new BufferingLimits(50, 20);
        var peak = 0;
        using var watching = new CancellationTokenSource();
        var watcher = Task.Run(async () =>
        {
            while (!watching.IsCancellationRequested)
            {
                peak = Math.Max(peak, circuit.QueueCount);
                await Task.Delay(1, CancellationToken.None);
            }
        }, CancellationToken.None);

        var settings = runtime.DurabilitySettings;
        var result = await DestinationRecovery.RecoverIncomingAsync(runtime.Storage, destination, circuit, rows,
            settings.InboxRecoveryMaxPagesPerPass, remaining => RecoverIncomingMessagesCommand.PageSizeFor(circuit, remaining, settings), settings,
            NullLogger.Instance, null, Token);

        await watching.CancelAsync();
        await watcher;

        // The whole backlog in one pass...
        result.Taken.ShouldBe(rows);

        // ...never more in the listener than its buffering limit
        peak.ShouldBeLessThanOrEqualTo(50);

        using var timeout = new CancellationTokenSource(60.Seconds());
        while (SlowInboxDrainHandler.Handled < rows) await Task.Delay(50, timeout.Token);
        SlowInboxDrainHandler.Handled.ShouldBe(rows);
    }
}

public record SlowInboxDrainMessage(Guid Id);

public static class SlowInboxDrainHandler
{
    private static int _handled;

    public static int Handled => Volatile.Read(ref _handled);

    public static void Reset() => Interlocked.Exchange(ref _handled, 0);

    public static async Task Handle(SlowInboxDrainMessage message)
    {
        await Task.Delay(2);
        Interlocked.Increment(ref _handled);
    }
}
