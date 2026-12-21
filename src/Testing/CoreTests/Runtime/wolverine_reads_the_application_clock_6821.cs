using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Wolverine;
using Wolverine.Persistence.Sagas;
using Wolverine.Runtime.Agents;
using Wolverine.Tracking;
using Xunit;

namespace CoreTests.Runtime;

/// <summary>
///     GH-6821. Every "what time is it now" Wolverine reads goes through the registered TimeProvider. The fake clock here
///     is years away from the real one, so any read of the real clock along the way shows up as a wrong time. Scheduled
///     sends and the scheduled job poll are covered by scheduling_reads_the_application_clock_6174 and
///     retries_read_the_application_clock_6181; keep_until, dead letter expiry, the node heartbeat write and
///     deduplication windows against a real store by PostgresqlTests' persistence_reads_the_application_clock_6821.
/// </summary>
public class wolverine_reads_the_application_clock_6821
{
    private static readonly DateTimeOffset Frozen = new(2031, 3, 4, 5, 6, 7, TimeSpan.Zero);

    private static Task<IHost> startAsync(FakeTimeProvider clock, params Type[] handlers)
        => startAsync(clock, _ => { }, handlers);

    private static Task<IHost> startAsync(FakeTimeProvider clock, Action<WolverineOptions> configure,
        params Type[] handlers)
    {
        return Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                configure(opts);
                opts.Discovery.DisableConventionalDiscovery();
                foreach (var handler in handlers) opts.Discovery.IncludeType(handler);
                opts.Services.AddSingleton<TimeProvider>(clock);
            }).StartAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task an_outgoing_envelope_is_stamped_from_the_application_clock()
    {
        using var host = await startAsync(new FakeTimeProvider(Frozen), typeof(ClockedHandler6821));

        var session = await host.TrackActivity()
            .SendMessageAndWaitAsync(new Clocked6821(), new DeliveryOptions { DeliverWithin = 5.Minutes() });

        var envelope = session.Sent.SingleEnvelope<Clocked6821>();
        envelope.SentAt.ShouldBe(Frozen);
        envelope.DeliverBy.ShouldBe(Frozen.Add(5.Minutes()));
    }

    [Fact]
    public async Task expiry_is_judged_by_the_application_clock()
    {
        using var host = await startAsync(new FakeTimeProvider(Frozen), typeof(ClockedHandler6821));

        // Years in the past on the real clock, a minute in the future on the application's: still deliverable
        var session = await host.TrackActivity()
            .SendMessageAndWaitAsync(new Clocked6821(), new DeliveryOptions { DeliverBy = Frozen.AddMinutes(1) });

        session.Executed.SingleMessage<Clocked6821>().ShouldNotBeNull();
    }

    [Fact]
    public void an_envelope_the_runtime_touched_expires_by_its_clock()
    {
        var clock = new FakeTimeProvider(Frozen);
        var envelope = new Envelope(new Clocked6821()) { DeliverBy = Frozen.AddMinutes(1) };
        envelope.Clock = clock;

        envelope.IsExpired().ShouldBeFalse();
        clock.Advance(2.Minutes());
        envelope.IsExpired().ShouldBeTrue();
    }

    [Fact]
    public async Task a_middleware_now_argument_follows_the_application_clock()
    {
        var clock = new FakeTimeProvider(Frozen);
        using var host = await startAsync(clock, typeof(MiddlewareClockHandler6821));

        var seen = await host.MessageBus()
            .InvokeAsync<MiddlewareSaw6821>(new MiddlewareClock6821(), TestContext.Current.CancellationToken);
        seen.Before.ShouldBe(Frozen);
        seen.BeforeAsDateTime.ShouldBe(Frozen.UtcDateTime);

        var source = host.GetRuntime().Handlers.ChainFor<MiddlewareClock6821>()!.SourceCode!;
        source.ShouldNotContain("DateTimeOffset.UtcNow");
        source.ShouldNotContain("DateTime.UtcNow");
    }

    [Fact]
    public async Task a_saga_is_stamped_and_times_out_on_the_application_clock()
    {
        var clock = new FakeTimeProvider(Frozen);
        using var host = await startAsync(clock, typeof(ClockedSaga6821));
        var persistor = host.Services.GetRequiredService<InMemorySagaPersistor>();

        var id = Guid.NewGuid();
        var session = await host.TrackActivity().InvokeMessageAndWaitAsync(new StartClockedSaga6821(id));

        // Generated code stamps Saga.LastModified from the registered TimeProvider, never DateTimeOffset.UtcNow
        persistor.Load<ClockedSaga6821>(id).ShouldNotBeNull().LastModified.ShouldBe(Frozen);
        session.Scheduled.SingleMessage<ClockedSagaTimeout6821>().ShouldNotBeNull();

        // The ten minute timeout counts from the application's clock: not due a minute early...
        session = await session.PlayScheduledMessagesAsync(advanceBy: 9.Minutes());
        session.Executed.MessagesOf<ClockedSagaTimeout6821>().ShouldBeEmpty();

        // ...and handled, and stamped, once that clock reaches it
        session = await session.PlayScheduledMessagesAsync(advanceBy: 1.Minutes());
        session.Executed.SingleMessage<ClockedSagaTimeout6821>().ShouldNotBeNull();
        persistor.Load<ClockedSaga6821>(id).ShouldNotBeNull().LastModified.ShouldBe(Frozen.Add(10.Minutes()));

        foreach (var chain in host.GetRuntime().Handlers.Chains.Where(x => x.MessageType.Name.Contains("ClockedSaga")))
        {
            chain.SourceCode.ShouldNotBeNull().ShouldNotContain("DateTimeOffset.UtcNow");
        }
    }

    [Fact]
    public async Task node_heartbeats_and_stale_node_cutoffs_read_the_application_clock()
    {
        var clock = new FakeTimeProvider(Frozen);
        // Solo, so a node needs no control endpoint
        using var host = await startAsync(clock, opts => opts.Durability.Mode = DurabilityMode.Solo);
        var runtime = host.GetRuntime();

        WolverineNode.For(runtime.Options).LastHealthCheck.ShouldBe(Frozen);
        runtime.Options.Durability.Clock.ShouldBeSameAs(clock);

        if (runtime.NodeController is { } controller)
        {
            controller.TimeProvider.ShouldBeSameAs(clock);
            controller.Clock().ShouldBe(Frozen);
        }
    }

    [Fact]
    public void the_saga_stamp_helpers_read_the_clock_they_are_given()
    {
        var clock = new FakeTimeProvider(Frozen);
        var saga = new ClockedSaga6821();

        SagaTermination.MarkRetainedCompleted(saga, clock);
        saga.CompletedAt.ShouldBe(Frozen);
        saga.LastModified.ShouldBe(Frozen);
    }
}

public record Clocked6821;

public static class ClockedHandler6821
{
    public static void Handle(Clocked6821 message)
    {
    }
}

public record MiddlewareClock6821;

public record MiddlewareSaw6821(DateTimeOffset Before, DateTime BeforeAsDateTime);

public static class MiddlewareClockHandler6821
{
    private static DateTimeOffset _before;
    private static DateTime _beforeDate;

    // A Before method on the handler type is middleware: its 'now' arguments come from the same TimeProvider
    public static void Before(MiddlewareClock6821 message, DateTimeOffset now, DateTime today)
    {
        _before = now;
        _beforeDate = today;
    }

    public static MiddlewareSaw6821 Handle(MiddlewareClock6821 message)
    {
        return new MiddlewareSaw6821(_before, _beforeDate);
    }
}

public record StartClockedSaga6821(Guid Id);

public record ClockedSagaTimeout6821(Guid Id) : TimeoutMessage(10.Minutes());

public class ClockedSaga6821 : Saga
{
    public Guid Id { get; set; }

    public static (ClockedSaga6821, ClockedSagaTimeout6821) Start(StartClockedSaga6821 command)
    {
        return (new ClockedSaga6821 { Id = command.Id }, new ClockedSagaTimeout6821(command.Id));
    }

    public void Handle(ClockedSagaTimeout6821 timeout)
    {
    }
}
