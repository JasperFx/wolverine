using System.Collections.Concurrent;
using Bobcat;
using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Persistence.Durability;
using Wolverine.Postgresql;
using Wolverine.Tracking;
using Xunit;

namespace PostgresqlTests;

/// <summary>
/// GH-6853, reported with this test by smoqmilus. A message scheduled for a durable local queue is stored as a row in
/// the inbox with the status Scheduled, the stored row. The scheduled job poll, which queries the inbox every
/// ScheduledJobPollingTime, delivers the stored row to the queue when the row is due. PlayScheduledMessagesAsync sent a
/// new envelope with the same message to the queue and did not delete the stored row, so the handler ran a second time:
/// on the next poll when the tracked session and the application read the same TimeProvider, and at the row's original
/// due time otherwise.
/// </summary>
public class playing_a_durable_scheduled_message_removes_its_stored_row : IAsyncLifetime
{
    // A date in the real past, as a spec's GivenTheTimeIs(...) often is
    private static readonly DateTimeOffset Start = new(2025, 1, 15, 12, 0, 0, TimeSpan.Zero);

    // Long enough for several scheduled job polls at the ScheduledJobPollingTime that startAsync sets
    private static readonly TimeSpan SeveralPolls = 2.Seconds();

    private readonly FakeTimeProvider _clock = new(Start);
    private readonly List<IHost> _hosts = new();

    public ValueTask InitializeAsync()
    {
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var host in _hosts)
        {
            await host.StopAsync();
            host.Dispose();
        }
    }

    private async Task<IHost> startAsync(string schemaName, bool applicationReadsTheTestClock,
        bool durableQueues = true)
    {
        await using (var conn = new NpgsqlConnection(Servers.PostgresConnectionString))
        {
            await conn.OpenAsync();
            await conn.DropSchemaAsync(schemaName);
        }

        var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(SendReminderHandler))
                    .IncludeType(typeof(BookVisitHandler))
                    .IncludeType(typeof(SendInvoiceHandler));

                opts.OnException<InvoiceServiceUnavailable>().ScheduleRetry(1.Hours());

                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.ScheduledJobFirstExecution = 0.Seconds();
                opts.Durability.ScheduledJobPollingTime = 250.Milliseconds();

                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, schemaName);
                if (durableQueues)
                {
                    opts.Policies.UseDurableLocalQueues();
                }

                if (applicationReadsTheTestClock)
                {
                    opts.Services.AddSingleton<TimeProvider>(_clock);
                }
            }).StartAsync();

        _hosts.Add(host);
        return host;
    }

    private static async Task<int> storedScheduledCountAsync(IHost host)
    {
        var counts = await host.Services.GetRequiredService<IMessageStore>().Admin.FetchCountsAsync();
        return counts.Scheduled;
    }

    [Fact]
    public async Task a_played_message_is_handled_once_when_the_application_reads_the_session_clock()
    {
        var host = await startAsync("played_once_shared", applicationReadsTheTestClock: true);
        var reminder = new SendReminder(Guid.NewGuid());

        var session = await host.TrackActivity()
            .ExecuteAndWaitAsync(c => c.ScheduleAsync(reminder, 1.Hours()).AsTask());

        (await storedScheduledCountAsync(host)).ShouldBe(1);

        await session.PlayScheduledMessagesAsync(advanceBy: 1.Hours());
        SendReminderHandler.HandledCount(reminder.Id).ShouldBe(1);

        // The application's clock now reads the stored row's due time, so a scheduled job poll delivers the stored
        // row if it is still in the inbox
        (await SpecAssert.ContinuallyAsync("SendReminderHandler.HandledCount(reminder.Id)", () => SendReminderHandler.HandledCount(reminder.Id), 1,
                SeveralPolls, cancellation: TestContext.Current.CancellationToken))
            .ShouldBeTrue("SendReminderHandler.HandledCount(reminder.Id) stays 1 for SeveralPolls");
        (await storedScheduledCountAsync(host)).ShouldBe(0);
    }

    [Fact]
    public async Task a_message_delayed_by_a_handler_is_handled_once_when_played()
    {
        var host = await startAsync("played_once_cascaded", applicationReadsTheTestClock: true);
        var visit = new BookVisit(Guid.NewGuid());

        var session = await host.InvokeMessageAndWaitAsync(visit);

        (await storedScheduledCountAsync(host)).ShouldBe(1);

        await session.PlayScheduledMessagesAsync(advanceBy: 1.Hours());
        SendReminderHandler.HandledCount(visit.Id).ShouldBe(1);

        (await SpecAssert.ContinuallyAsync("SendReminderHandler.HandledCount(visit.Id)", () => SendReminderHandler.HandledCount(visit.Id), 1,
                SeveralPolls, cancellation: TestContext.Current.CancellationToken))
            .ShouldBeTrue("SendReminderHandler.HandledCount(visit.Id) stays 1 for SeveralPolls");
        (await storedScheduledCountAsync(host)).ShouldBe(0);
    }

    [Fact]
    public async Task a_played_message_leaves_no_stored_row_when_the_session_keeps_its_own_clock()
    {
        var host = await startAsync("played_once_own_clock", applicationReadsTheTestClock: false);
        var reminder = new SendReminder(Guid.NewGuid());

        var session = await host.TrackActivity()
            .ExecuteAndWaitAsync(c => c.ScheduleAsync(reminder, 1.Hours()).AsTask());

        await session.PlayScheduledMessagesAsync(advanceBy: 1.Hours());
        SendReminderHandler.HandledCount(reminder.Id).ShouldBe(1);

        // The application reads the real clock, so a scheduled job poll would deliver a stored row that is still in
        // the inbox an hour after the message was scheduled
        (await storedScheduledCountAsync(host)).ShouldBe(0);
    }

    [Fact]
    public async Task a_message_played_to_a_buffered_queue_is_handled_once()
    {
        // A buffered local queue also stores a scheduled message in the inbox when the application has a message store
        var host = await startAsync("played_once_buffered", applicationReadsTheTestClock: true, durableQueues: false);
        var reminder = new SendReminder(Guid.NewGuid());

        var session = await host.TrackActivity()
            .ExecuteAndWaitAsync(c => c.ScheduleAsync(reminder, 1.Hours()).AsTask());

        (await storedScheduledCountAsync(host)).ShouldBe(1);

        await session.PlayScheduledMessagesAsync(advanceBy: 1.Hours());
        await Task.Delay(SeveralPolls, TestContext.Current.CancellationToken);

        SendReminderHandler.HandledCount(reminder.Id).ShouldBe(1);
        (await storedScheduledCountAsync(host)).ShouldBe(0);
    }

    [Fact]
    public async Task a_played_scheduled_retry_runs_once()
    {
        var host = await startAsync("played_once_retry", applicationReadsTheTestClock: true);
        var invoice = new SendInvoice(Guid.NewGuid());

        // The first attempt fails, and ScheduleRetry(1.Hours()) stores the message as Scheduled for an hour later
        var session = await host.TrackActivity().DoNotAssertOnExceptionsDetected()
            .ExecuteAndWaitAsync(c => c.PublishAsync(invoice).AsTask());

        SendInvoiceHandler.Attempts(invoice.Id).ShouldBe(1);
        (await storedScheduledCountAsync(host)).ShouldBe(1);

        await session.PlayScheduledMessagesAsync(advanceBy: 1.Hours());
        await Task.Delay(SeveralPolls, TestContext.Current.CancellationToken);

        SendInvoiceHandler.Attempts(invoice.Id).ShouldBe(2);
        (await storedScheduledCountAsync(host)).ShouldBe(0);
    }

    [Fact]
    public async Task playing_every_scheduled_message_leaves_no_stored_row()
    {
        var host = await startAsync("played_once_all", applicationReadsTheTestClock: true);
        var reminder = new SendReminder(Guid.NewGuid());

        var session = await host.TrackActivity()
            .ExecuteAndWaitAsync(c => c.ScheduleAsync(reminder, 1.Hours()).AsTask());

        await session.PlayScheduledMessagesAsync(10.Seconds());
        SendReminderHandler.HandledCount(reminder.Id).ShouldBe(1);

        (await storedScheduledCountAsync(host)).ShouldBe(0);
    }
}

public record BookVisit(Guid Id);

public record SendReminder(Guid Id);

public static class BookVisitHandler
{
    public static object Handle(BookVisit command) => new SendReminder(command.Id).DelayedFor(1.Hours());
}

public static class SendReminderHandler
{
    private static readonly ConcurrentDictionary<Guid, int> _handled = new();

    public static void Handle(SendReminder message) => _handled.AddOrUpdate(message.Id, 1, (_, count) => count + 1);

    public static int HandledCount(Guid id) => _handled.TryGetValue(id, out var count) ? count : 0;
}

public record SendInvoice(Guid Id);

public class InvoiceServiceUnavailable() : Exception("The invoice service is unavailable");

public static class SendInvoiceHandler
{
    private static readonly ConcurrentDictionary<Guid, int> _attempts = new();

    // Fails on the first attempt only
    public static void Handle(SendInvoice message)
    {
        if (_attempts.AddOrUpdate(message.Id, 1, (_, count) => count + 1) == 1) throw new InvoiceServiceUnavailable();
    }

    public static int Attempts(Guid id) => _attempts.TryGetValue(id, out var count) ? count : 0;
}
