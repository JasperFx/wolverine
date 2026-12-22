using Bobcat.Engine;
using Bobcat.Runtime;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine.Actors;
using Wolverine.Marten;
using Wolverine.Persistence.Sagas;
using Wolverine.Postgresql;

namespace Wolverine.Bobcat.Tests.ActorReminders6900;

// GH-6900. WhenTimePasses plays an actor's reminders with the scheduled messages (GH-6410), but only did so when the
// application's clock was the very clock the step moves. services.ShareClock() registers another object, one that reads
// that clock, so the step returned before the reminder was handled and the slot's own poll fired it afterwards

public record OpenBarTab([property: SagaIdentity] Guid Id);
public record BarTabOpened(Guid Id);
public record CloseOverdueBarTab;
public record BarTabClosed(Guid Id);

#region sample_bobcat_time_passing_plays_an_actors_reminder

// Opening a tab sets its reminder, due in 15 minutes
[Actor("bar-tab")]
[ActorReminder("close", typeof(CloseOverdueBarTab), IntervalSeconds = 900)]
public class BarTab : EventSourcedActor
{
    public Guid Id { get; set; }

    public static BarTabOpened Start(OpenBarTab command) => new(command.Id);

    public BarTabClosed Handle(CloseOverdueBarTab reminder) => new(Id);

    public void Apply(BarTabOpened e) => Id = e.Id;
    public void Apply(BarTabClosed e) { }
}

#endregion

internal static class BarTabHosts
{
    // A host of its own for each test, in a schema of its own
    public static async Task<IHost> StartAsync(string schema, Action<IServiceCollection> addClock)
    {
        var host = await Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<BarTab>();
                addClock(opts.Services);

                opts.Services.AddMarten(m =>
                {
                    m.Connection(Servers.PostgresConnectionString);
                    m.DatabaseSchemaName = schema;
                    m.DisableNpgsqlLogging = true;
                }).IntegrateWithWolverine(x => x.MessageStorageSchemaName = schema);

                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => t.UseShardedPostgresqlQueues(schema, 2));

                    // Only the step delivers a reminder, so a reminder the step leaves behind is not fired by the
                    // slot's own poll a moment later
                    actors.ReminderPollingTime = 1.Hours();
                });

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();

        await host.ResetResourceState();
        return host;
    }
}

public class time_passing_plays_actor_reminders_6900 : IAsyncLifetime
{
    private IHost? _host;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        BobcatClock.Reset();
        if (_host == null) return;
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task a_reminder_is_handled_when_time_passes_on_a_host_that_calls_ShareClock()
    {
        _host = await BarTabHosts.StartAsync("bobcat_actors_6900_shared", services => services.ShareClock());
        await new BarTabSpec(_host).TheReminderIsHandledInsideTheStepAsync();
    }

    [Fact]
    public async Task a_reminder_is_handled_when_time_passes_on_a_host_that_registers_the_clock_itself()
    {
        var clock = BobcatClock.Controllable();
        _host = await BarTabHosts.StartAsync("bobcat_actors_6900_itself",
            services => services.AddSingleton<TimeProvider>(clock));
        BobcatClock.Set(clock);
        await new BarTabSpec(_host).TheReminderIsHandledInsideTheStepAsync();
    }
}

public class BarTabSpec(IHost host) : WolverineSpec(host)
{
    public async Task TheReminderIsHandledInsideTheStepAsync()
    {
        // The clock is process-wide, so each specification fixes its own start
        GivenTheTimeIs(DateTimeOffset.UtcNow);
        await WhenReceived(new OpenBarTab(Guid.NewGuid()));
        await WhenTimePasses(16.Minutes());
        ThenHandled<CloseOverdueBarTab>();
    }
}
