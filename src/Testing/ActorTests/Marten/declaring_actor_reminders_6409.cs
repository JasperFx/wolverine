using IntegrationTests;
using JasperFx;
using JasperFx.Resources;
using Marten;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Configuration.Capabilities;
using Wolverine.Marten;
using Wolverine.Tracking;

using ActorTests.Backends;

namespace ActorTests.Marten;

// GH-6409. A reminder an actor schedules with ScheduleReminder() is in the method body, so the method declares it with
// [Schedules(..., Reminder = "...")]. Diagnostic only: saga-flow draws it, SagaMethodDescriptor.Reminders carries it,
// and a declared reminder whose message the actor doesn't handle is refused at startup, as [ActorReminder] is
public class declaring_actor_reminders_6409 : IAsyncLifetime
{
    private static readonly PostgresqlActors Backend = new();
    private const string Schema = "declare_actors_6409";

    private IHost _host = null!;
    private ServiceCapabilities _capabilities = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await hostFor<DeclaredDeviceActor>("actors").StartAsync();
        await _host.ResetResourceState();

        _capabilities = await ServiceCapabilities.ReadFrom(_host.GetRuntime(), null, CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private static IHostBuilder hostFor<T>(string slots) => Host.CreateDefaultBuilder()
        .UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Discovery.DisableConventionalDiscovery().IncludeType<T>();

            opts.Services.AddMarten(m =>
            {
                m.DisableNpgsqlLogging = true;
                m.Connection(Servers.PostgresConnectionString);
                m.DatabaseSchemaName = Schema;
            }).IntegrateWithWolverine(x => x.TransportSchemaName = $"{Schema}_queues");

            opts.UseActors(actors => actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, slots, 1)));

            opts.Services.AddResourceSetupOnStartup();
        });

    private SagaDescriptor device() =>
        _capabilities.Sagas.Single(x => x.StateType.FullName == typeof(DeclaredDeviceActor).FullName);

    [Fact]
    public void the_saga_method_descriptor_carries_the_declared_reminder()
    {
        var reading = device().Messages.Single(x => x.MessageType.Name == nameof(DeclaredDeviceReading)).Methods.Single();

        var reminder = reading.Reminders.ShouldHaveSingleItem();
        reminder.Name.ShouldBe("went-quiet");
        reminder.MessageType.FullName.ShouldBe(typeof(DeclaredDeviceWentQuiet).FullName);

        // A scheduled message too, for a reader that doesn't know about reminders
        reading.Scheduled.Select(x => x.Name).ShouldBe([nameof(DeclaredDeviceWentQuiet)]);
    }

    [Fact]
    public void saga_flow_draws_both_the_type_and_the_method_reminders()
    {
        SagaFlowDiagram.ToMermaid(device()).ShouldBe(DeclaredDeviceActorFlow);
    }

    [Fact]
    public async Task a_declared_reminder_whose_message_the_actor_does_not_handle_is_refused()
    {
        var ex = await Should.ThrowAsync<InvalidActorException>(async () =>
        {
            using var host = await hostFor<MisdeclaredReminderActor>("misdeclared").StartAsync();
        });

        ex.Message.ShouldContain("reminder 'nudge'");
        ex.Message.ShouldContain(nameof(UnhandledNudge));
        ex.Message.ShouldContain("which it does not handle");
    }

    [Fact]
    public async Task a_declared_reminder_names_exactly_one_message()
    {
        var ex = await Should.ThrowAsync<InvalidActorException>(async () =>
        {
            using var host = await hostFor<TwoMessageReminderActor>("two-messages").StartAsync();
        });

        ex.Message.ShouldContain("reminder 'both'");
        ex.Message.ShouldContain("names exactly one");
    }

    private const string DeclaredDeviceActorFlow = """
        flowchart TD
            %% The flow of DeclaredDeviceActor, drawn by Wolverine from its saga metadata
            msg_DeclaredRegisterDevice(["DeclaredRegisterDevice"])
            msg_DeclaredCheckDeviceHealth{{"DeclaredCheckDeviceHealth<br/>reminder health-check, every minute"}}
            msg_DeclaredDeviceReading(["DeclaredDeviceReading"])
            msg_DeclaredDeviceWentQuiet{{"DeclaredDeviceWentQuiet<br/>reminder went-quiet"}}
            subgraph saga_DeclaredDeviceActor["DeclaredDeviceActor"]
                Start_DeclaredRegisterDevice["Start(DeclaredRegisterDevice)"]
                Handle_DeclaredCheckDeviceHealth["Handle(DeclaredCheckDeviceHealth)"]
                Handle_DeclaredDeviceReading["Handle(DeclaredDeviceReading)"]
                Handle_DeclaredDeviceWentQuiet["Handle(DeclaredDeviceWentQuiet)"]
            end
            msg_DeclaredRegisterDevice --> Start_DeclaredRegisterDevice
            msg_DeclaredCheckDeviceHealth --> Handle_DeclaredCheckDeviceHealth
            msg_DeclaredDeviceReading --> Handle_DeclaredDeviceReading
            Handle_DeclaredDeviceReading -.->|"schedules"| msg_DeclaredDeviceWentQuiet
            msg_DeclaredDeviceWentQuiet --> Handle_DeclaredDeviceWentQuiet
            Start_DeclaredRegisterDevice -.->|"schedules"| msg_DeclaredCheckDeviceHealth
            subgraph legend["Legend"]
                legend_text["Rounded: a message<br/>Hexagon: a message scheduled for later, such as a timeout or a reminder<br/>Rectangle: a method of the saga<br/>Dashed: scheduled, a failure, or a message that finds no saga or a completed one<br/>Messages a method sends through IMessageBus, rather than returns, are shown only when it declares them with [Sends] or [Schedules]<br/>A reminder declared with [ActorReminder] is scheduled when the actor is created<br/>Reminders a method schedules with ScheduleReminder() are shown only when it declares them with [Schedules]"]
            end
            classDef message fill:#e8f1fb,stroke:#3b78c2,color:#10243e
            classDef timeout fill:#fff4dd,stroke:#c98a00,color:#3d2a00
            classDef event fill:#ffe2c6,stroke:#d9731a,color:#3d1f00
            classDef method fill:#f4f4f4,stroke:#6b6b6b,color:#1c1c1c
            classDef compensate fill:#fde8e8,stroke:#c53030,color:#3d0d0d
            classDef legend fill:#ffffff,stroke:#b0b0b0,color:#333333
            class msg_DeclaredRegisterDevice,msg_DeclaredDeviceReading message
            class msg_DeclaredCheckDeviceHealth,msg_DeclaredDeviceWentQuiet timeout
            class Start_DeclaredRegisterDevice,Handle_DeclaredCheckDeviceHealth,Handle_DeclaredDeviceReading,Handle_DeclaredDeviceWentQuiet method
            class legend_text legend
        """ + "\n";
}

[WolverineIgnore]
[Actor("declared-device")]
[ActorReminder("health-check", typeof(DeclaredCheckDeviceHealth), IntervalSeconds = 60)]
public class DeclaredDeviceActor : Actor, IRevisioned
{
    public Guid Id { get; set; }
    public bool Offline { get; set; }

    public static DeclaredDeviceActor Start(DeclaredRegisterDevice command) => new() { Id = command.DeviceId };

    [Schedules(typeof(DeclaredDeviceWentQuiet), Reminder = "went-quiet")]
    public void Handle(DeclaredDeviceReading reading)
    {
        Offline = false;
        ScheduleReminder("went-quiet", new DeclaredDeviceWentQuiet(), DateTimeOffset.UtcNow.AddMinutes(15));
    }

    public void Handle(DeclaredDeviceWentQuiet quiet) => Offline = true;

    public void Handle(DeclaredCheckDeviceHealth check)
    {
    }
}

public record DeclaredRegisterDevice(Guid DeviceId);

public record DeclaredDeviceReading(Guid DeviceId, double Value);

public class DeclaredDeviceWentQuiet;

public class DeclaredCheckDeviceHealth;

[WolverineIgnore]
[Actor("misdeclared")]
public class MisdeclaredReminderActor : Actor, IRevisioned
{
    public Guid Id { get; set; }

    public static MisdeclaredReminderActor Start(StartMisdeclared command) => new() { Id = command.Id };

    // The actor has no handler for UnhandledNudge, so the reminder could never be delivered
    [Schedules(typeof(UnhandledNudge), Reminder = "nudge")]
    public void Handle(PokeMisdeclared command)
    {
    }
}

public record StartMisdeclared(Guid Id);

public record PokeMisdeclared(Guid Id);

public class UnhandledNudge;

[WolverineIgnore]
[Actor("two-messages")]
public class TwoMessageReminderActor : Actor, IRevisioned
{
    public Guid Id { get; set; }

    public static TwoMessageReminderActor Start(StartTwoMessages command) => new() { Id = command.Id };

    [Schedules(typeof(FirstTwoMessageTick), typeof(SecondTwoMessageTick), Reminder = "both")]
    public void Handle(PokeTwoMessages command)
    {
    }

    public void Handle(FirstTwoMessageTick tick)
    {
    }

    public void Handle(SecondTwoMessageTick tick)
    {
    }
}

public record StartTwoMessages(Guid Id);

public record PokeTwoMessages(Guid Id);

public class FirstTwoMessageTick;

public class SecondTwoMessageTick;
