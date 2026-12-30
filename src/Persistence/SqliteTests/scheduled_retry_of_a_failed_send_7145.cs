using System.Collections.Concurrent;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.ComplianceTests;
using Wolverine.ErrorHandling;
using Wolverine.Logging;
using Wolverine.Runtime;
using Wolverine.Sqlite;
using Wolverine.Tracking;
using Wolverine.Transports.Tcp;
using Wolverine.Util;

namespace SqliteTests;

/// <summary>
/// GH-7145. ScheduleRetry() as a sending failure rule, in an application with a message store: the message is sent at its
/// time, and once. Nobody listens on the port at first, which stands for a broker that is down
/// </summary>
[Collection("sqlite")]
public class scheduled_retry_of_a_failed_send_7145 : IAsyncLifetime
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private readonly SqliteTestDatabase _database = Servers.CreateDatabase(nameof(scheduled_retry_of_a_failed_send_7145));
    private readonly int _port = PortFinder.GetAvailablePort();
    private readonly RetriedSends _received = new();

    private IHost _sender = null!;
    private IHost? _receiver;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await _sender.StopAsync();
        _sender.Dispose();

        if (_receiver != null)
        {
            await _receiver.StopAsync();
            _receiver.Dispose();
        }

        _database.Dispose();
    }

    private async Task startSenderAsync(bool durable, bool clean, params TimeSpan[] delays)
    {
        _sender = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery();
                opts.PersistMessagesWithSqlite(_database.ConnectionString);
                opts.SendingFailure.OnAnyException().ScheduleRetry(delays);

                // Often, to show that nothing else sends the outbox row while this node waits with it
                opts.Durability.ScheduledJobFirstExecution = 100.Milliseconds();
                opts.Durability.ScheduledJobPollingTime = 250.Milliseconds();
                opts.Durability.NodeReassignmentPollingTime = 250.Milliseconds();

                var tcp = opts.PublishMessage<RetriedSend>().ToPort(_port);
                if (durable) tcp.UseDurableOutbox();
                else tcp.BufferedInMemory();
            }).StartAsync(Token);

        if (clean) await _sender.RebuildAllEnvelopeStorageAsync();
    }

    private async Task startReceiverAsync()
    {
        _receiver = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType<RetriedSendHandler>();
                opts.Services.AddSingleton(_received);
                opts.ListenAtPort(_port);
            }).StartAsync(Token);
    }

    private Task<PersistedCounts> countsAsync() => _sender.GetRuntime().Storage.Admin.FetchCountsAsync();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task the_message_is_sent_at_its_time_and_once(bool durable)
    {
        await startSenderAsync(durable, true, 3.Seconds(), 3.Seconds());

        var published = DateTimeOffset.UtcNow;
        await _sender.MessageBus().PublishAsync(new RetriedSend(1));

        // The first attempt has failed by now, and the next one is not due
        await Task.Delay(1500, Token);
        var waiting = await countsAsync();

        await startReceiverAsync();

        // Long enough for a second copy to arrive as well
        await Task.Delay(8.Seconds(), Token);

        var after = await countsAsync();
        var state = $"while waiting: {waiting.Outgoing} in the outbox, {waiting.DeadLetter} dead letters. " +
                    $"At the end: {after.Outgoing} in the outbox, {after.DeadLetter} dead letters";

        _received.Times.Count.ShouldBe(1, state);
        _received.Times.Single().Subtract(published).ShouldBeGreaterThan(2900.Milliseconds());

        // A durable message keeps its row until it is sent, so another node could send it if this one crashed
        waiting.Outgoing.ShouldBe(durable ? 1 : 0, state);
        after.Outgoing.ShouldBe(0, state);
        after.DeadLetter.ShouldBe(0, state);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task the_message_is_a_dead_letter_only_after_the_last_retry(bool durable)
    {
        await startSenderAsync(durable, true, 1.Seconds(), 2.Seconds());

        await _sender.MessageBus().PublishAsync(new RetriedSend(1));

        await Task.Delay(2.Seconds(), Token);
        (await countsAsync()).DeadLetter.ShouldBe(0);

        await Task.Delay(4.Seconds(), Token);
        var after = await countsAsync();
        after.DeadLetter.ShouldBe(1);
        after.Outgoing.ShouldBe(0);
    }

    [Theory]
    [InlineData(StopMode.Normal)]
    [InlineData(StopMode.Quick)] // Stands for a crash
    public async Task a_durable_message_that_waits_for_its_retry_is_sent_once_by_the_next_start(StopMode mode)
    {
        await startSenderAsync(true, true, 1.Hours());
        await _sender.MessageBus().PublishAsync(new RetriedSend(1));
        await Task.Delay(1500.Milliseconds(), Token);
        (await countsAsync()).Outgoing.ShouldBe(1);

        await startReceiverAsync();
        await Task.Delay(1.Seconds(), Token);

        _sender.GetRuntime().StopMode = mode;
        await _sender.StopAsync(Token);
        _sender.Dispose();

        // The stop released the row and did not send the message
        _received.Times.ShouldBeEmpty();

        await startSenderAsync(true, false, 1.Hours());
        await Task.Delay(8.Seconds(), Token);

        _received.Times.Count.ShouldBe(1);
        (await countsAsync()).Outgoing.ShouldBe(0);
    }

    [Fact]
    public async Task a_durable_message_that_expired_before_its_retry_is_discarded()
    {
        await startSenderAsync(true, true, 2.Seconds());
        await _sender.MessageBus().PublishAsync(new RetriedSend(1), new DeliveryOptions { DeliverWithin = 1.Seconds() });

        // The first attempt has failed, and the message has expired. Its retry is due in less than a second
        await Task.Delay(1500.Milliseconds(), Token);
        await startReceiverAsync();
        await Task.Delay(5.Seconds(), Token);

        _received.Times.ShouldBeEmpty();
        var after = await countsAsync();
        after.Outgoing.ShouldBe(0);
        after.DeadLetter.ShouldBe(0);
    }
}

public record RetriedSend(int Number);

public class RetriedSends
{
    public ConcurrentQueue<DateTimeOffset> Times { get; } = new();
}

public class RetriedSendHandler
{
    public static void Handle(RetriedSend message, RetriedSends received) => received.Times.Enqueue(DateTimeOffset.UtcNow);
}
