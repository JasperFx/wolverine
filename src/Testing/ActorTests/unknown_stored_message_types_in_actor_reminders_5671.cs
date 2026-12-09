using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Persistence.Durability;
using Wolverine.RDBMS;
using Wolverine.Tracking;
using Wolverine.Util;

using ActorTests.Backends;

namespace ActorTests;

// GH-5671. A durable actor reminder keeps its message type name, so renaming that type strands the reminder
public abstract class unknown_stored_message_types_in_actor_reminders_5671<TBackend> : IAsyncLifetime
    where TBackend : IActorBackend, new()
{
    private const string RenamedReminder = "Alarms.Messages.Snooze";

    protected static readonly TBackend Backend = new();

    private static readonly string Schema = Backend.SchemaFor("actors_5671");

    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<AlarmActor>();

                Backend.PersistMessages(opts, Schema);
                opts.AddSagaType<AlarmActor>();

                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "alarms", 2));
                });
            }).StartAsync();

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    // Under an actor type alias no slot loads, so nothing fires them during the specification
    private static ActorReminder reminder(string messageType) => new()
    {
        ActorUri = $"actor://retired/{Guid.NewGuid():N}",
        Name = "snooze",
        Alias = "retired",
        MessageType = messageType,
        Body = "{}",
        NextDue = DateTimeOffset.UtcNow.AddDays(1)
    };

    [Fact]
    public async Task reports_actor_reminders_whose_message_type_is_unknown()
    {
        var actors = _host.GetRuntime().Storage.Actors;
        actors.Enabled.ShouldBeTrue();

        await actors.InsertRemindersIfAbsentAsync([
            reminder(RenamedReminder),
            reminder(RenamedReminder),
            reminder(typeof(Heartbeat).ToMessageTypeName())
        ], TestContext.Current.CancellationToken);

        var report = await _host.FindUnknownStoredMessageTypesAsync(30.Seconds(), TestContext.Current.CancellationToken);

        report.Failures.ShouldBeEmpty();
        var unknown = report.UnknownTypes.ShouldHaveSingleItem();
        unknown.MessageType.ShouldBe(RenamedReminder);
        unknown.Location.ShouldBe(StoredMessageLocation.ActorReminder);
        unknown.Count.ShouldBe(2);

        report.DescribeUnknownTypes().Single().ShouldContain($"'{RenamedReminder}': 2 actor reminders in store");
    }
}

public class unknown_stored_message_types_in_actor_reminders_5671_on_postgresql
    : unknown_stored_message_types_in_actor_reminders_5671<PostgresqlActors>;

public class unknown_stored_message_types_in_actor_reminders_5671_on_sqlserver
    : unknown_stored_message_types_in_actor_reminders_5671<SqlServerActors>;
