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
using Wolverine.Postgresql;
using Wolverine.Runtime;
using Xunit;

namespace PostgresqlTests;

/// <summary>
/// GH-6181. Since GH-6174 an application that registers its own TimeProvider schedules from that clock, but the
/// message store's scheduled message poller still compared the stored times with the real clock. Under a test clock
/// frozen at a date in the real past, a message scheduled for "later" on that clock was already due on the real one,
/// so the next poll ran it a few seconds after it was scheduled. And Wolverine stamped its own scheduled retries from
/// the real clock, so moving the poller alone would have left them waiting on a clock the test never reaches.
/// </summary>
public class durable_scheduling_reads_the_application_clock_6181 : IAsyncLifetime
{
    // A date in the real past, as a spec's GivenTheTimeIs(...) often is
    private static readonly DateTimeOffset Start = new(2025, 1, 15, 12, 0, 0, TimeSpan.Zero);

    // Long enough for several scheduled job polls at the polling time below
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

    private async Task<IHost> startAsync(string schemaName, Action<WolverineOptions> configure)
    {
        await using (var conn = new NpgsqlConnection(Servers.PostgresConnectionString))
        {
            await conn.OpenAsync();
            await conn.DropSchemaAsync(schemaName);
        }

        var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(Gh6181Handler));

                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.ScheduledJobFirstExecution = 0.Seconds();
                opts.Durability.ScheduledJobPollingTime = 250.Milliseconds();

                opts.OnException<Gh6181Failure>().ScheduleRetry(1.Hours());

                opts.Services.AddSingleton<TimeProvider>(_clock);

                configure(opts);
            }).StartAsync();

        _hosts.Add(host);
        return host;
    }

    [Fact]
    public async Task a_durable_scheduled_message_waits_for_the_application_clock()
    {
        var host = await startAsync("gh6181_scheduled", opts =>
        {
            opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "gh6181_scheduled");
            opts.PublishMessage<Gh6181Message>().ToLocalQueue("gh6181").UseDurableInbox();
        });

        var message = new Gh6181Message(Guid.NewGuid(), FailFirst: false);
        await host.MessageBus().ScheduleAsync(message, _clock.GetUtcNow().AddHours(1));

        // An hour from now on the application's clock is long gone on the real clock, and the poller used to read
        // the real clock
        (await SpecAssert.ContinuallyAsync("Gh6181Handler.AttemptsFor(message.Id)", () => Gh6181Handler.AttemptsFor(message.Id), 0, SeveralPolls, cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("Gh6181Handler.AttemptsFor(message.Id) stays 0 for SeveralPolls");

        _clock.Advance(59.Minutes());
        (await SpecAssert.ContinuallyAsync("Gh6181Handler.AttemptsFor(message.Id)", () => Gh6181Handler.AttemptsFor(message.Id), 0, SeveralPolls, cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("Gh6181Handler.AttemptsFor(message.Id) stays 0 for SeveralPolls");

        _clock.Advance(1.Minutes());
        await Gh6181Handler.WaitForAttemptsAsync(message.Id, 1);
    }

    [Fact]
    public async Task a_durable_scheduled_retry_comes_due_when_the_application_clock_advances()
    {
        var host = await startAsync("gh6181_retry", opts =>
        {
            opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "gh6181_retry");
            opts.PublishMessage<Gh6181Message>().ToLocalQueue("gh6181").UseDurableInbox();
        });

        var message = new Gh6181Message(Guid.NewGuid(), FailFirst: true);
        await host.MessageBus().PublishAsync(message);

        // The first attempt fails, and ScheduleRetry(1.Hours()) puts it back in the inbox for an hour from now
        await Gh6181Handler.WaitForAttemptsAsync(message.Id, 1);

        // The handler counts its attempt before it throws, so the attempt is visible before the failure is handled.
        // Wait until the retry is stored: its time is computed from the clock as it is scheduled, and advancing the
        // clock before then times the retry from the advanced clock, an hour after the advance
        await Gh6181Handler.WaitForScheduledAsync(host, 1);

        _clock.Advance(59.Minutes());
        (await SpecAssert.ContinuallyAsync("Gh6181Handler.AttemptsFor(message.Id)", () => Gh6181Handler.AttemptsFor(message.Id), 1, SeveralPolls, cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("Gh6181Handler.AttemptsFor(message.Id) stays 1 for SeveralPolls");

        // The retry was timed from the real clock, so it never came due on a clock the test moves
        _clock.Advance(1.Minutes());
        await Gh6181Handler.WaitForAttemptsAsync(message.Id, 2);
    }

    [Fact]
    public async Task a_message_scheduled_to_a_database_queue_waits_for_the_application_clock()
    {
        var host = await startAsync("gh6181_queue", opts =>
        {
            opts.UsePostgresqlPersistenceAndTransport(Servers.PostgresConnectionString, "gh6181_queue",
                    transportSchema: "gh6181_queue")
                .AutoProvision().AutoPurgeOnStartup();

            opts.PublishMessage<Gh6181Message>().ToPostgresqlQueue("gh6181");
            opts.ListenToPostgresqlQueue("gh6181");
        });

        var message = new Gh6181Message(Guid.NewGuid(), FailFirst: false);
        await host.MessageBus().ScheduleAsync(message, _clock.GetUtcNow().AddHours(1));

        // The queue's scheduled table was compared with the database's now()
        (await SpecAssert.ContinuallyAsync("Gh6181Handler.AttemptsFor(message.Id)", () => Gh6181Handler.AttemptsFor(message.Id), 0, SeveralPolls, cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("Gh6181Handler.AttemptsFor(message.Id) stays 0 for SeveralPolls");

        _clock.Advance(1.Hours());
        await Gh6181Handler.WaitForAttemptsAsync(message.Id, 1);
    }
}

public record Gh6181Message(Guid Id, bool FailFirst);

public class Gh6181Failure() : Exception("Failing so the message is retried on a schedule");

public static class Gh6181Handler
{
    private static readonly ConcurrentDictionary<Guid, int> _attempts = new();

    public static void Handle(Gh6181Message message)
    {
        var attempts = _attempts.AddOrUpdate(message.Id, 1, (_, count) => count + 1);
        if (message.FailFirst && attempts == 1) throw new Gh6181Failure();
    }

    public static int AttemptsFor(Guid id) => _attempts.TryGetValue(id, out var count) ? count : 0;

    public static async Task WaitForScheduledAsync(IHost host, int count)
    {
        var admin = host.Services.GetRequiredService<IWolverineRuntime>().Storage.Admin;
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while ((await admin.FetchCountsAsync()).Scheduled < count)
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Expected {count} scheduled envelope(s) in the store");
            }

            await Task.Delay(50);
        }
    }

    public static async Task WaitForAttemptsAsync(Guid id, int count)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (AttemptsFor(id) < count)
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Message {id} was attempted {AttemptsFor(id)} times, expected {count}");
            }

            await Task.Delay(50);
        }
    }
}
