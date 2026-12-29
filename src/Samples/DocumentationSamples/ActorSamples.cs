using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using Wolverine.Postgresql;
using Wolverine.RabbitMQ;

namespace DocumentationSamples;

// GH-6261. The code samples of the actors docs. The actor types are ignored by conventional discovery so that the
// other samples in this assembly, which do not turn actors on, still start
public static class ActorSamples
{
    public static async Task configure_actors()
    {
        var connectionString = "Host=localhost;Port=5433;Database=postgres;Username=postgres;password=postgres";

        #region sample_using_actors

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                // Actor state, the registry and reminders live in the database,
                // and so do the slot queues in this sample
                opts.PersistMessagesWithPostgresql(connectionString, "myapp")
                    .EnableMessageTransport(x => x.AutoProvision());

                opts.UseActors(actors =>
                {
                    // Actors live on a global partitioned topology of their own.
                    // Eight slots, each owned by exactly one node at a time, on
                    // PostgreSQL queues here, but any transport's sharded queues work
                    actors.GlobalPartitioned(t => t.UseShardedPostgresqlQueues("actors", 8));

                    // How many different actors one slot may run at the same time
                    actors.MaxConcurrentActorsPerSlot = 50;

                    // Drop idle devices from memory after ten minutes
                    actors.ForActor<DeviceActor>(x => x.IdleTimeout = 10.Minutes());

                    // Heavy imports get slots of their own, one import running in each,
                    // and keep their completed runs for a month
                    actors.ForActor<ImportActor>(x =>
                    {
                        x.GlobalPartitioned(t => t.UseShardedPostgresqlQueues("imports", 4));
                        x.MaxConcurrentActorsPerSlot = 1;
                        x.KeepCompletedFor = 30.Days();
                    });
                });
            }).StartAsync();

        #endregion
    }

    public static async Task actors_with_broker_control_queues()
    {
        var connectionString = "Host=localhost;Port=5433;Database=postgres;Username=postgres;password=postgres";

        #region sample_actors_with_broker_control_queues

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.PersistMessagesWithPostgresql(connectionString, "myapp");

                // The nodes talk to each other through Rabbit MQ too. Without this call they use a
                // table in the database, even though the actors' slots are on Rabbit MQ
                opts.UseRabbitMq()
                    .AutoProvision()
                    .EnableWolverineControlQueues();

                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => t.UseShardedRabbitQueues("actors", 8));
                });
            }).StartAsync();

        #endregion
    }

    public static async Task use_the_actor_registry(IHost host, Guid deviceId)
    {
        #region sample_actor_registry_usage

        var registry = host.Services.GetRequiredService<IActorRegistry>();

        // Start an actor through its own slot, and get its identity back
        var device = await registry.StartAsync(new RegisterDevice(deviceId));

        // Look one up, or page through them
        var snapshot = await registry.FindAsync(device);
        var page = await registry.QueryAsync(new ActorQuery { Alias = "device", Status = ActorStatus.Active });

        // Stop it after the messages already in its mailbox, or just drop it from memory
        var stopped = await registry.StopAsync(device);
        var passivated = await registry.PassivateAsync(device);

        #endregion
    }

    public static async Task list_and_count_actors(IHost host)
    {
        var registry = host.Services.GetRequiredService<IActorRegistry>();

        #region sample_actor_registry_paging

        // The 50 actors that were registered or last changed status the longest ago, and which node owns each one
        var stale = await registry.QuerySnapshotsAsync(new ActorQuery
        {
            Alias = "import",
            Status = ActorStatus.Active,
            OrderBy = ActorQueryOrder.LastActivityAscending,
            PageSize = 50
        });

        foreach (var snapshot in stale.Actors)
        {
            Console.WriteLine($"{snapshot.Actor} is in slot {snapshot.Slot}, owned by node {snapshot.OwningNodeNumber}");
        }

        // Find one actor without knowing its whole id
        var found = await registry.QueryAsync(new ActorQuery { Alias = "device", IdPrefix = "sensor-42" });

        #endregion

        #region sample_actor_registry_counts

        // How many of each actor type have each status, Paused and Completed included
        IReadOnlyList<ActorCount> byType = await registry.CountAsync();

        // How many of each actor type and status are in each slot, with the slot's topology and owning node
        IReadOnlyList<ActorSlotCount> bySlot = await registry.CountBySlotAsync();

        // The same, added up by owning node: which node is carrying the most actors
        IReadOnlyList<ActorNodeCount> byNode = await registry.CountByNodeAsync(tenantId: "tenant1");

        #endregion
    }

    public static async Task pause_and_resume_an_actor(IHost host, Uri import)
    {
        var registry = host.Services.GetRequiredService<IActorRegistry>();

        #region sample_pausing_and_resuming_an_actor

        await registry.PauseAsync(import, "The billing API is down, INC-4211");

        // ...later
        await registry.ResumeAsync(import);

        #endregion
    }

    public static async Task control_an_actors_reminders(IHost host, Uri device)
    {
        var registry = host.Services.GetRequiredService<IActorRegistry>();

        #region sample_controlling_an_actors_reminders

        // Turn off the nightly sync of this one device, which is hitting a system that's down for the week
        await registry.CancelReminderAsync(device, "nightly-sync");

        // Move a one-time reminder that was scheduled for the wrong time
        await registry.RescheduleReminderAsync(device, "went-quiet", DateTimeOffset.UtcNow.AddHours(1));

        // Fire it now, to test a fix or catch up after an incident
        await registry.FireReminderNowAsync(device, "health-check");

        #endregion
    }
}

[WolverineIgnore]
#region sample_actor_step_expects_progress

[Actor("watched-backfill")]
public class WatchedBackfillActor : Actor
{
    public string Id { get; set; } = null!;

    public static WatchedBackfillActor Start(StartWatchedBackfill command) => new() { Id = command.Id };

    public async Task Handle(RunWatchedBackfill command, ActorStep step)
    {
        // A page should never take longer than this
        step.ExpectProgressWithin(2.Minutes());

        for (var page = 0; page < command.Pages; page++)
        {
            if (step.IsCancellationRequested) return;

            await Task.Delay(50, step.Cancellation);
            step.Report(page + 1, command.Pages);
        }

        MarkCompleted();
    }
}

#endregion

public record StartWatchedBackfill(string Id);

public record RunWatchedBackfill(string Id, int Pages);

[WolverineIgnore]
#region sample_actor_reminder_on_the_application_clock

[Actor("watched-device")]
public class WatchedDeviceActor : Actor
{
    public Guid Id { get; set; }

    public static WatchedDeviceActor Start(StartWatchingDevice command) => new() { Id = command.DeviceId };

    // TimeProvider is injected from the container: TimeProvider.System unless the application registers its own,
    // like a FakeTimeProvider in a test
    public void Handle(WatchDevice command, TimeProvider time)
    {
        ScheduleReminder("went-quiet", new WatchedDeviceWentQuiet(), time.GetUtcNow().AddMinutes(15));
    }

    public void Handle(WatchedDeviceWentQuiet quiet)
    {
        // The device has been quiet for 15 minutes by the application's clock
    }
}

#endregion

public record StartWatchingDevice(Guid DeviceId);

public record WatchDevice(Guid DeviceId);

public class WatchedDeviceWentQuiet;

[WolverineIgnore]
#region sample_actor_activated_by_its_first_message

[Actor("visitor")]
public class VisitorActor : Actor
{
    public Guid Id { get; set; }
    public int Visits { get; set; }

    // Called whether or not the actor exists yet
    public void StartOrHandle(Visit visit)
    {
        Id = visit.Id;
        Visits++;
    }
}

public record Visit(Guid Id);

#endregion

[WolverineIgnore]
public static class KeyedReminderSample
{
    #region sample_keyed_reminder_outside_an_actor

    public static async Task Handle(DeviceWentQuietOutside quiet, IMessageBus bus, IMessageStore store,
        CancellationToken token)
    {
        var groupId = $"device/{quiet.DeviceId}";

        // Drop any earlier "check on this device" reminder...
        await store.ScheduledMessages.CancelAsync(new ScheduledMessageQuery { GroupId = groupId }, token);

        // ...and schedule a new one
        await bus.ScheduleAsync(new CheckDevice(quiet.DeviceId), 15.Minutes(), new DeliveryOptions { GroupId = groupId });
    }

    #endregion
}

public record DeviceWentQuietOutside(Guid DeviceId);

public record CheckDevice(Guid DeviceId);

#region sample_device_actor

[Actor("device")]
[ActorReminder("health-check", typeof(CheckDeviceHealth), IntervalSeconds = 60)]
public class DeviceActor : Actor
{
    public Guid Id { get; set; }
    public double LastReading { get; set; }
    public DateTimeOffset LastSeen { get; set; }
    public bool Offline { get; set; }

    public static DeviceActor Start(RegisterDevice command) => new() { Id = command.DeviceId };

    // Declares the reminder this method schedules, so saga-flow and describe-event-model can see it
    [Schedules(typeof(DeviceWentQuiet), Reminder = "went-quiet")]
    public void Handle(DeviceReading reading)
    {
        LastReading = reading.Value;
        LastSeen = DateTimeOffset.UtcNow;
        Offline = false;

        // One reminder per device under one name: scheduling it again replaces it
        ScheduleReminder("went-quiet", new DeviceWentQuiet(), DateTimeOffset.UtcNow.AddMinutes(15));
    }

    public void Handle(DeviceWentQuiet quiet) => Offline = true;

    public void Handle(CheckDeviceHealth check)
    {
        // Runs every minute on the node that owns this device
    }

    public void Handle(DecommissionDevice command) => MarkCompleted();
}

public record RegisterDevice(Guid DeviceId);

public record DeviceReading(Guid DeviceId, double Value);

public record DecommissionDevice(Guid DeviceId);

// A reminder's message is always for the actor whose reminder it is, so it needs no id of its own
public class DeviceWentQuiet;

public class CheckDeviceHealth;

#endregion

[WolverineIgnore]
#region sample_stepped_import_actor

[Actor("import")]
public class ImportActor : Actor
{
    public Guid Id { get; set; }
    public int Cursor { get; set; }
    public int Total { get; set; }
    public bool Paused { get; set; }
    public bool HasParkedStep { get; set; }

    // One chunk per message: the cursor is saved in the same transaction as the chunk's work,
    // and the next step is a message the actor sends itself through the outbox
    public static (ImportActor, ImportChunk) Start(StartImport command) =>
        (new ImportActor { Id = command.Id, Total = command.Chunks }, new ImportChunk(command.Id));

    // Pause and resume wait in the same mailbox, between two steps
    public void Handle(PauseImport command) => Paused = true;

    public ImportChunk? Handle(ResumeImport command)
    {
        Paused = false;
        if (!HasParkedStep) return null;

        HasParkedStep = false;
        return new ImportChunk(Id);
    }

    public ImportChunk? Handle(ImportChunk chunk)
    {
        if (Paused)
        {
            HasParkedStep = true;
            return null;
        }

        // Import one chunk of the file here...
        Cursor++;

        if (Cursor < Total) return new ImportChunk(Id);

        MarkCompleted();
        return null;
    }
}

public record StartImport(Guid Id, int Chunks);

public record ImportChunk(Guid Id);

public record PauseImport(Guid Id);

public record ResumeImport(Guid Id);

#endregion

[WolverineIgnore]
#region sample_long_running_step

[Actor("backfill")]
public class BackfillActor : Actor
{
    public string Id { get; set; } = null!;

    public static BackfillActor Start(StartBackfill command) => new() { Id = command.Id };

    // A long-running step: one handler call with checkpoints of its own. IActorRegistry.CancelStepAsync()
    // cancels step.Cancellation from outside the mailbox, and step.Report() publishes progress while it runs
    public async Task Handle(RunBackfill command, ActorStep step)
    {
        for (var page = 0; page < command.Pages; page++)
        {
            if (step.IsCancellationRequested) return;

            // Do one page of the work, passing step.Cancellation along, then say how far along it is
            await Task.Delay(50, step.Cancellation);
            step.Report(page + 1, command.Pages, $"page {page}");
        }

        MarkCompleted();
    }
}

public record StartBackfill(string Id);

public record RunBackfill(string Id, int Pages);

#endregion

public interface IKioskPriceList
{
    Task<IReadOnlyDictionary<string, decimal>> ReadAsync(CancellationToken cancellation);
}

[WolverineIgnore]
#region sample_actor_on_activated

[Actor("kiosk")]
public class KioskActor : Actor
{
    public Guid Id { get; set; }
    public decimal Takings { get; set; }

    // Not part of the kiosk's state. A private field is never saved, whatever the storage
    private IReadOnlyDictionary<string, decimal>? _prices;

    public static KioskActor Start(OpenKiosk command) => new() { Id = command.KioskId };

    // Runs each time a copy of this kiosk comes into memory, before the next message that copy handles.
    // Its parameters are services, as a handler's are
    public async Task OnActivatedAsync(IKioskPriceList prices, CancellationToken cancellation)
    {
        _prices = await prices.ReadAsync(cancellation);
    }

    public void Handle(SellItem command)
    {
        // OnActivated has run on this copy by now, so the prices are there
        Takings += _prices![command.Item];
    }

    // Runs when the kiosk leaves memory in an orderly way. It's best effort: it never runs after a crash
    // or a failed message, so nothing here may be needed for the kiosk to be right
    public void OnPassivating()
    {
        _prices = null;
    }
}

public record OpenKiosk(Guid KioskId);

public record SellItem(Guid KioskId, string Item);

#endregion
