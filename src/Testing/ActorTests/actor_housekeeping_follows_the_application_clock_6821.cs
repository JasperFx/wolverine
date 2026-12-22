using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Tracking;

using ActorTests.Backends;

namespace ActorTests;

// GH-6821. Actor housekeeping runs on the application's clock (the registered TimeProvider), as reminders do since
// GH-6410: an actor's last activity, its idle passivation and its registry timestamps. The test clock is frozen at a date
// in the real past, and the idle timeout is far longer than the test runs, so only the application's clock moving past
// it can passivate the actor
public abstract class actor_housekeeping_follows_the_application_clock_6821<TBackend> : IAsyncLifetime
    where TBackend : IActorBackend, new()
{
    protected static readonly TBackend Backend = new();

    private static readonly string Schema = Backend.SchemaFor("actors_6821");

    private static readonly DateTimeOffset Start = new(2025, 1, 15, 12, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _clock = new(Start);
    private IHost? _host;

    public async ValueTask InitializeAsync()
    {
        LifecycleActor.Reset();

        // Every test's clock starts at the same instant, so leave nothing of an earlier run behind
        await Backend.DropSchemasAsync(Schema, $"{Schema}_queues");

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<LifecycleActor>();
                opts.Services.AddSingleton<TimeProvider>(_clock);

                Backend.PersistMessages(opts, Schema);
                opts.AddSagaType<LifecycleActor>();

                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "lifecycle", 2));

                    // The slots look for idle actors often in real time; whether one is idle is judged on the
                    // application's clock
                    actors.PassivationPollingTime = 50.Milliseconds();
                    actors.ForActor<LifecycleActor>(x => x.IdleTimeout = 10.Minutes());
                });
            }).StartAsync();

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        if (_host == null) return;
        await _host.StopAsync();
        _host.Dispose();
    }

    private WolverineRuntime theRuntime => _host!.GetRuntime();

    private IActorRegistry theRegistry => _host!.Services.GetRequiredService<IActorRegistry>();

    private Task sendAsync(object message) => _host!.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
        .SendMessageAndWaitAsync(message);

    private ActorSlot slotOf(string identity)
    {
        theRuntime.ActorRuntime()!.TryResolve(identity, out var type, out _, out var tenant).ShouldBeTrue();
        return theRuntime.ActorRuntime()!.SlotFor(type, identity, tenant);
    }

    // Many passivation passes of the slots, so an actor judged idle on the wrong clock would be gone
    private static Task severalPassesAsync() => Task.Delay(500.Milliseconds(), TestContext.Current.CancellationToken);

    [Fact]
    public async Task an_actor_is_passivated_when_the_application_clock_passes_its_idle_timeout_and_not_before()
    {
        var name = "clocked-idle-" + Guid.NewGuid().ToString("N");
        var identity = $"actor://lifecycle/{name}";
        await sendAsync(new StartLifecycle(name));

        slotOf(identity).TryFind(identity, out var activation).ShouldBeTrue();
        activation.LastActivity.ShouldBe(Start);

        // Registered on the application's clock
        var registered = await theRegistry.FindAsync(new Uri(identity), TestContext.Current.CancellationToken);
        registered.ShouldNotBeNull();
        registered.Record.Created.ShouldBe(Start, 1.Milliseconds());

        // Just short of the idle timeout on the application's clock: still resident
        _clock.Advance(10.Minutes() - 1.Seconds());
        await severalPassesAsync();
        slotOf(identity).TryFind(identity, out _).ShouldBeTrue();

        // The next pass notices the clock moved past it
        _clock.Advance(1.Seconds());
        await Poll.UntilAsync(() => !slotOf(identity).TryFind(identity, out _), 10.Seconds());

        // The actor leaves the slot's memory first and its registry row is marked after, so wait for the row
        await Poll.UntilAsync(async () =>
            (await theRegistry.FindAsync(new Uri(identity), TestContext.Current.CancellationToken))?.Record.Status ==
            ActorStatus.Passivated, 10.Seconds());

        var passivated = await theRegistry.FindAsync(new Uri(identity), TestContext.Current.CancellationToken);
        passivated!.Record.Status.ShouldBe(ActorStatus.Passivated);
        passivated.Record.LastActivity.ShouldBe(Start.Add(10.Minutes()), 1.Milliseconds());
    }

    [Fact]
    public async Task a_message_stamps_the_actors_last_activity_on_the_application_clock()
    {
        var name = "clocked-activity-" + Guid.NewGuid().ToString("N");
        var identity = $"actor://lifecycle/{name}";
        await sendAsync(new StartLifecycle(name));

        _clock.Advance(7.Minutes());
        await sendAsync(new PingLifecycle(name));

        slotOf(identity).TryFind(identity, out var activation).ShouldBeTrue();
        activation.LastActivity.ShouldBe(Start.Add(7.Minutes()));

        // Idle is measured from that activity: nine more minutes is still inside the timeout
        _clock.Advance(9.Minutes());
        await severalPassesAsync();
        slotOf(identity).TryFind(identity, out _).ShouldBeTrue();
    }
}

public class actor_housekeeping_follows_the_application_clock_6821_on_postgresql
    : actor_housekeeping_follows_the_application_clock_6821<PostgresqlActors>;

public class actor_housekeeping_follows_the_application_clock_6821_on_sqlserver
    : actor_housekeeping_follows_the_application_clock_6821<SqlServerActors>;
