using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using Wolverine.Postgresql;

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
}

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
