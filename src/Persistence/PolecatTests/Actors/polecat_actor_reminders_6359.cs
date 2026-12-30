using System.Collections.Concurrent;
using JasperFx;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Polecat;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Polecat;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace PolecatTests.Actors;

// GH-6359, the Polecat twin of GH-6257. A Polecat document actor's reminders are written in the Polecat session that
// saves the actor, so a reminder advances in the same commit as the actor's state
public class polecat_actor_reminders_6359 : IAsyncLifetime
{
    private const string Schema = "polecat_reminders_6359";

    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        PolecatBeaconActor.Counts.Clear();

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType<PolecatBeaconActor>();
                PolecatActorHost.Configure(opts, Schema, "beacons", 1,
                    actors => actors.ReminderPollingTime = 100.Milliseconds());
            }).StartAsync();

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private IActorRegistry theRegistry => _host.Services.GetRequiredService<IActorRegistry>();

    [Fact]
    public async Task a_declared_reminder_fires_and_advances_with_the_document()
    {
        var id = Guid.NewGuid();
        await _host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
            .SendMessageAndWaitAsync(new StartPolecatBeacon(id));

        var before = (await theRegistry.RemindersAsync(new Uri($"actor://polecat-beacon/{id}"),
                TestContext.Current.CancellationToken))
            .Single();

        var deadline = DateTimeOffset.UtcNow.AddSeconds(20);
        while (PolecatBeaconActor.Counts.GetValueOrDefault(id) < 2)
        {
            DateTimeOffset.UtcNow.ShouldBeLessThan(deadline);
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }

        await Task.Delay(300, TestContext.Current.CancellationToken);

        var store = _host.Services.GetRequiredService<IDocumentStore>();
        await using var session = store.QuerySession();
        var beacon = await session.LoadAsync<PolecatBeaconActor>(id, TestContext.Current.CancellationToken);
        beacon!.Pulses.ShouldBeGreaterThanOrEqualTo(2);

        var after = (await theRegistry.RemindersAsync(new Uri($"actor://polecat-beacon/{id}"),
                TestContext.Current.CancellationToken))
            .Single();
        after.NextDue.ShouldBeGreaterThan(before.NextDue);
    }

    private static ActorReminder reminderFor(string actorUri) => new()
    {
        ActorUri = actorUri,
        Name = "pulse",
        Alias = "polecat-beacon",
        PlacementHash = ActorIdentity.PlacementHash(actorUri),
        MessageType = typeof(PolecatPulse).FullName!,
        Body = "{}",
        NextDue = DateTimeOffset.UtcNow.AddHours(1),
        Interval = 1.Hours()
    };

    [Fact]
    public async Task reminder_changes_commit_with_the_polecat_session()
    {
        var id = Guid.NewGuid();
        var uri = $"actor://polecat-beacon/{id}";

        var store = _host.Services.GetRequiredService<IDocumentStore>();
        await using var session = store.LightweightSession();
        var transaction = new PolecatEnvelopeTransaction(session, new MessageContext(_host.GetRuntime()));

        (await transaction.TryApplyActorReminderChangesAsync([ActorReminderChange.Replace(reminderFor(uri))],
            TestContext.Current.CancellationToken)).ShouldBeTrue();

        // Nothing is written until the session commits
        (await theRegistry.RemindersAsync(new Uri(uri), TestContext.Current.CancellationToken)).ShouldBeEmpty();

        session.Store(new PolecatBeaconActor { Id = id });
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);

        (await theRegistry.RemindersAsync(new Uri(uri), TestContext.Current.CancellationToken)).Single().Name
            .ShouldBe("pulse");
    }

    [Fact]
    public async Task reminder_changes_roll_back_with_the_polecat_session()
    {
        var id = Guid.NewGuid();
        var uri = $"actor://polecat-beacon/{id}";

        var store = _host.Services.GetRequiredService<IDocumentStore>();
        await using (var first = store.LightweightSession())
        {
            first.Insert(new PolecatBeaconActor { Id = id });
            await first.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await using var session = store.LightweightSession();
        var transaction = new PolecatEnvelopeTransaction(session, new MessageContext(_host.GetRuntime()));
        (await transaction.TryApplyActorReminderChangesAsync([ActorReminderChange.Replace(reminderFor(uri))],
            TestContext.Current.CancellationToken)).ShouldBeTrue();

        // The second insert of the same document fails the commit, and the reminder goes with it
        session.Insert(new PolecatBeaconActor { Id = id });
        await Should.ThrowAsync<Exception>(() => session.SaveChangesAsync(TestContext.Current.CancellationToken));

        (await theRegistry.RemindersAsync(new Uri(uri), TestContext.Current.CancellationToken)).ShouldBeEmpty();
    }

    // Two nodes that own a slot for a short time both deliver a due reminder, and only one of them can move it on
    [Fact]
    public async Task a_reminder_that_another_node_moved_on_fails_the_polecat_session()
    {
        var id = Guid.NewGuid();
        var uri = $"actor://polecat-beacon/{id}";
        var reminder = reminderFor(uri);
        var actors = _host.GetRuntime().Storage.Actors;
        await actors.ApplyReminderChangesAsync([ActorReminderChange.Replace(reminder)],
            TestContext.Current.CancellationToken);

        var store = _host.Services.GetRequiredService<IDocumentStore>();
        var next = ActorReminderChange.Replace(reminder with { NextDue = reminder.NextDue + 1.Hours() }) with
        {
            IfStillDueAt = reminder.NextDue
        };

        async Task handleAsync(int pulses)
        {
            await using var session = store.LightweightSession();
            var transaction = new PolecatEnvelopeTransaction(session, new MessageContext(_host.GetRuntime()));
            (await transaction.TryApplyActorReminderChangesAsync([next], TestContext.Current.CancellationToken))
                .ShouldBeTrue();
            session.Store(new PolecatBeaconActor { Id = id, Pulses = pulses });
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await handleAsync(1);
        var refused = await Should.ThrowAsync<Exception>(() => handleAsync(2));
        StaleActorReminderException.IsCauseOf(refused).ShouldBeTrue(refused.ToString());

        // Nothing of the second one is saved
        await using var query = store.QuerySession();
        (await query.LoadAsync<PolecatBeaconActor>(id, TestContext.Current.CancellationToken))!.Pulses.ShouldBe(1);
        (await theRegistry.RemindersAsync(new Uri(uri), TestContext.Current.CancellationToken)).Single().NextDue
            .ShouldBe(next.Upsert!.NextDue, 1.Milliseconds());
    }
}

// Ignored by conventional discovery so the other hosts in this assembly, which do not use actors, start
[WolverineIgnore]
[Actor("polecat-beacon")]
[ActorReminder("pulse", typeof(PolecatPulse), IntervalSeconds = 1)]
public class PolecatBeaconActor : Actor, IRevisioned
{
    public static readonly ConcurrentDictionary<Guid, int> Counts = new();

    public Guid Id { get; set; }

    // The stored count, as opposed to the static one the test polls
    public int Pulses { get; set; }

    public static PolecatBeaconActor Start(StartPolecatBeacon command) => new() { Id = command.Id };

    public void Handle(PolecatPulse pulse)
    {
        Pulses++;
        Counts.AddOrUpdate(Id, 1, (_, n) => n + 1);
    }
}

public record StartPolecatBeacon(Guid Id);

public class PolecatPulse;
