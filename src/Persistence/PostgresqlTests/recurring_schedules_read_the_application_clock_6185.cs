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
using Wolverine.Postgresql;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Wolverine.Runtime.Recurring;
using Xunit;

namespace PostgresqlTests;

/// <summary>
/// GH-6185. Since GH-6181 the durable scheduled message poller decides what is due from the application's clock, but
/// the recurring agent computed each occurrence from the real clock. Under a test clock frozen at a date in the real
/// past, the pre-scheduled occurrence sat years ahead of the application's clock and never came due.
/// </summary>
public class recurring_schedules_read_the_application_clock_6185 : IAsyncLifetime
{
    // A date in the real past, at a quarter past the hour, so the hourly schedule's next occurrence is 13:00
    private static readonly DateTimeOffset Start = new(2025, 1, 15, 12, 15, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _clock = new(Start);
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        Gh6185Handler.Handled.Clear();

        await using (var conn = new NpgsqlConnection(Servers.PostgresConnectionString))
        {
            await conn.OpenAsync();
            await conn.DropSchemaAsync("gh6185");
        }

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(Gh6185Handler));

                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.ScheduledJobFirstExecution = 0.Seconds();
                opts.Durability.ScheduledJobPollingTime = 250.Milliseconds();

                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "gh6185");

                // Hourly, on the scheduled-message path: the next occurrence is pre-scheduled in the inbox
                opts.Schedules.ScheduleRecurring<Gh6185Tick>("0 * * * *").UseScheduledMessages();

                opts.Services.AddSingleton<TimeProvider>(_clock);
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public void the_recurring_agent_reads_the_registered_clock()
    {
        var agent = _host.Services.GetServices<IAgentFamily>().OfType<RecurringMessageAgent>().Single();
        agent.TimeProvider.ShouldBeSameAs(_clock);
    }

    [Fact]
    public async Task the_occurrence_comes_due_when_the_application_clock_reaches_it()
    {
        // The occurrence is 13:00 on the application's clock. Before GH-6185 it was the next hour on the real clock
        (await SpecAssert.ContinuallyAsync(() => Gh6185Handler.Handled.IsEmpty, 2.Seconds(), cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("Gh6185Handler.Handled stays empty for 2.Seconds()");

        _clock.Advance(46.Minutes());

        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (Gh6185Handler.Handled.IsEmpty && DateTime.UtcNow < deadline)
        {
            await Task.Delay(100.Milliseconds(), TestContext.Current.CancellationToken);
        }

        Gh6185Handler.Handled.ShouldNotBeEmpty();
    }
}

public class Gh6185Tick;

public static class Gh6185Handler
{
    public static readonly ConcurrentQueue<Gh6185Tick> Handled = new();

    public static void Handle(Gh6185Tick tick) => Handled.Enqueue(tick);
}
