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
using Xunit;

namespace PostgresqlTests;

/// <summary>
/// GH-6758. A custom error action reschedules a message with
/// <c>lifecycle.ReScheduleAsync(envelope.ScheduleDelayed(delay).ScheduledTime!.Value)</c>. The message store's poller
/// compares the stored time with the application's clock (GH-6181), but ScheduleDelayed counted from the real clock, so
/// under a test clock frozen in the real past the rescheduled message was due a year and more after anything the test
/// moved the clock to, and never ran.
/// </summary>
public class rescheduling_from_a_handled_envelope_reads_the_application_clock_6758 : IAsyncLifetime
{
    // A date in the real past, as a spec's GivenTheTimeIs(...) often is
    private static readonly DateTimeOffset Start = new(2025, 1, 15, 12, 0, 0, TimeSpan.Zero);

    // Long enough for several scheduled job polls at the polling time below
    private static readonly TimeSpan SeveralPolls = 2.Seconds();

    private const string SchemaName = "gh6758";

    private readonly FakeTimeProvider _clock = new(Start);
    private IHost? _host;

    public async ValueTask InitializeAsync()
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await conn.DropSchemaAsync(SchemaName);
    }

    public async ValueTask DisposeAsync()
    {
        if (_host != null)
        {
            await _host.StopAsync();
            _host.Dispose();
        }
    }

    [Fact]
    public async Task a_message_rescheduled_by_a_custom_action_runs_when_the_application_clock_passes_the_delay()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(Gh6758Handler));

                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.ScheduledJobFirstExecution = 0.Seconds();
                opts.Durability.ScheduledJobPollingTime = 250.Milliseconds();

                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, SchemaName);
                opts.PublishMessage<Gh6758Message>().ToLocalQueue("gh6758").UseDurableInbox();

                opts.OnException<Gh6758Failure>().CustomActionIndefinitely(
                    async (_, lifecycle, _) =>
                        await lifecycle.ReScheduleAsync(lifecycle.Envelope!.ScheduleDelayed(1.Seconds()).ScheduledTime!.Value),
                    "Reschedule a second from now");

                opts.Services.AddSingleton<TimeProvider>(_clock);
            }).StartAsync(TestContext.Current.CancellationToken);

        var message = new Gh6758Message(Guid.NewGuid());
        await _host.MessageBus().PublishAsync(message);

        // The first attempt fails and the custom action puts the message back in the inbox a second from now
        await Gh6758Handler.WaitForAttemptsAsync(message.Id, 1);

        (await SpecAssert.ContinuallyAsync("Gh6758Handler.AttemptsFor(message.Id)", () => Gh6758Handler.AttemptsFor(message.Id), 1, SeveralPolls, cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("Gh6758Handler.AttemptsFor(message.Id) stays 1 for SeveralPolls");

        // The scheduled time was a second past the real clock, which this clock never reaches
        _clock.Advance(1.Minutes());
        await Gh6758Handler.WaitForAttemptsAsync(message.Id, 2);
    }
}

public record Gh6758Message(Guid Id);

public class Gh6758Failure() : Exception("Failing so the custom action reschedules the message");

public static class Gh6758Handler
{
    private static readonly ConcurrentDictionary<Guid, int> _attempts = new();

    public static void Handle(Gh6758Message message)
    {
        var attempts = _attempts.AddOrUpdate(message.Id, 1, (_, count) => count + 1);
        if (attempts == 1) throw new Gh6758Failure();
    }

    public static int AttemptsFor(Guid id) => _attempts.TryGetValue(id, out var count) ? count : 0;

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
