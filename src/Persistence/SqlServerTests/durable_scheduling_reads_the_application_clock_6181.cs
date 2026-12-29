using System.Collections.Concurrent;
using Bobcat;
using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Runtime;
using Wolverine.SqlServer;

namespace SqlServerTests;

/// <summary>
/// GH-6181. The SQL Server message store's scheduled message poller compares stored times with the application's
/// clock, the one they were computed from, and Wolverine's own scheduled retries are timed from that clock too.
/// See the PostgreSQL twin of this test for the story.
/// </summary>
public class durable_scheduling_reads_the_application_clock_6181 : IAsyncLifetime
{
    // A date in the real past, as a spec's GivenTheTimeIs(...) often is
    private static readonly DateTimeOffset Start = new(2025, 1, 15, 12, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan SeveralPolls = 2.Seconds();

    private readonly FakeTimeProvider _clock = new(Start);
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.PersistMessagesWithSqlServer(Servers.SqlServerConnectionString, "gh6181");
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.ScheduledJobFirstExecution = 0.Seconds();
                opts.Durability.ScheduledJobPollingTime = 250.Milliseconds();

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(Gh6181SqlServerHandler));

                opts.OnException<Gh6181SqlServerFailure>().ScheduleRetry(1.Hours());

                opts.PublishMessage<Gh6181SqlServerMessage>().ToLocalQueue("gh6181").UseDurableInbox();

                opts.Services.AddSingleton<TimeProvider>(_clock);
            }).StartAsync();

        await _host.Services.GetRequiredService<IWolverineRuntime>().Storage.Admin.ClearAllAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task a_durable_scheduled_message_waits_for_the_application_clock()
    {
        var message = new Gh6181SqlServerMessage(Guid.NewGuid(), FailFirst: false);
        await _host.MessageBus().ScheduleAsync(message, _clock.GetUtcNow().AddHours(1));

        (await SpecAssert.ContinuallyAsync("Gh6181SqlServerHandler.AttemptsFor(message.Id)", () => Gh6181SqlServerHandler.AttemptsFor(message.Id), 0, SeveralPolls, cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("Gh6181SqlServerHandler.AttemptsFor(message.Id) stays 0 for SeveralPolls");

        _clock.Advance(1.Hours());
        await Gh6181SqlServerHandler.WaitForAttemptsAsync(message.Id, 1);
    }

    [Fact]
    public async Task a_durable_scheduled_retry_comes_due_when_the_application_clock_advances()
    {
        var message = new Gh6181SqlServerMessage(Guid.NewGuid(), FailFirst: true);
        await _host.MessageBus().PublishAsync(message);

        await Gh6181SqlServerHandler.WaitForAttemptsAsync(message.Id, 1);

        // The handler counts its attempt before it throws, so the attempt is visible before the failure is handled.
        // Wait until the retry is stored: its time is computed from the clock as it is scheduled, and advancing the
        // clock before then times the retry from the advanced clock, an hour after the advance
        await Gh6181SqlServerHandler.WaitForScheduledAsync(_host, 1);

        _clock.Advance(59.Minutes());
        (await SpecAssert.ContinuallyAsync("Gh6181SqlServerHandler.AttemptsFor(message.Id)", () => Gh6181SqlServerHandler.AttemptsFor(message.Id), 1, SeveralPolls, cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("Gh6181SqlServerHandler.AttemptsFor(message.Id) stays 1 for SeveralPolls");

        _clock.Advance(1.Minutes());
        await Gh6181SqlServerHandler.WaitForAttemptsAsync(message.Id, 2);
    }
}

public record Gh6181SqlServerMessage(Guid Id, bool FailFirst);

public class Gh6181SqlServerFailure() : Exception("Failing so the message is retried on a schedule");

public static class Gh6181SqlServerHandler
{
    private static readonly ConcurrentDictionary<Guid, int> _attempts = new();

    public static void Handle(Gh6181SqlServerMessage message)
    {
        var attempts = _attempts.AddOrUpdate(message.Id, 1, (_, count) => count + 1);
        if (message.FailFirst && attempts == 1) throw new Gh6181SqlServerFailure();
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
