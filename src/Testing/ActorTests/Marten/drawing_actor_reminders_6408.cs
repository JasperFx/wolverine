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

// GH-6408. saga-flow draws an actor's reminders declared with [ActorReminder] the way it draws a saga's timeout: a
// hexagon with how often the reminder repeats, scheduled by the method that starts the actor. A reminder a handler
// schedules with ScheduleReminder() is in the method body, so it is not drawn, and the legend says so. The actor is
// the DeviceActor of the actors guide (sample_device_actor)
public class drawing_actor_reminders_6408 : IAsyncLifetime
{
    private static readonly PostgresqlActors Backend = new();
    private const string Schema = "draw_actors_6408";

    private IHost _host = null!;
    private ServiceCapabilities _capabilities = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<DrawnDeviceActor>();

                opts.Services.AddMarten(m =>
                {
                    m.DisableNpgsqlLogging = true;
                    m.Connection(Servers.PostgresConnectionString);
                    m.DatabaseSchemaName = Schema;
                }).IntegrateWithWolverine(x => x.TransportSchemaName = $"{Schema}_queues");

                opts.UseActors(actors => actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "actors", 2)));

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();

        await _host.ResetResourceState();

        _capabilities = await ServiceCapabilities.ReadFrom(_host.GetRuntime(), null, CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private SagaDescriptor device() =>
        _capabilities.Sagas.Single(x => x.StateType.FullName == typeof(DrawnDeviceActor).FullName);

    [Fact]
    public void the_declared_reminder_is_drawn_as_a_scheduled_message()
    {
        var mermaid = SagaFlowDiagram.ToMermaid(device());

        // A hexagon that says it is the recurring health-check reminder, scheduled by the method that starts the actor
        mermaid.ShouldContain("msg_DrawnCheckDeviceHealth{{\"DrawnCheckDeviceHealth<br/>reminder health-check, every minute\"}}");
        mermaid.ShouldContain("Start_DrawnRegisterDevice -.->|\"schedules\"| msg_DrawnCheckDeviceHealth");
        mermaid.ShouldContain("class msg_DrawnCheckDeviceHealth timeout");
    }

    [Fact]
    public void the_whole_flow_of_the_device_actor()
    {
        SagaFlowDiagram.ToMermaid(device()).ShouldBe(DeviceActorFlow);
    }

    private const string DeviceActorFlow = """
        flowchart TD
            %% The flow of DrawnDeviceActor, drawn by Wolverine from its saga metadata
            msg_DrawnRegisterDevice(["DrawnRegisterDevice"])
            msg_DrawnCheckDeviceHealth{{"DrawnCheckDeviceHealth<br/>reminder health-check, every minute"}}
            msg_DrawnDecommissionDevice(["DrawnDecommissionDevice"])
            msg_DrawnDeviceReading(["DrawnDeviceReading"])
            msg_DrawnDeviceWentQuiet(["DrawnDeviceWentQuiet"])
            subgraph saga_DrawnDeviceActor["DrawnDeviceActor"]
                Start_DrawnRegisterDevice["Start(DrawnRegisterDevice)"]
                Handle_DrawnCheckDeviceHealth["Handle(DrawnCheckDeviceHealth)"]
                Handle_DrawnDecommissionDevice["Handle(DrawnDecommissionDevice)"]
                Handle_DrawnDeviceReading["Handle(DrawnDeviceReading)"]
                Handle_DrawnDeviceWentQuiet["Handle(DrawnDeviceWentQuiet)"]
            end
            msg_DrawnRegisterDevice --> Start_DrawnRegisterDevice
            msg_DrawnCheckDeviceHealth --> Handle_DrawnCheckDeviceHealth
            msg_DrawnDecommissionDevice --> Handle_DrawnDecommissionDevice
            msg_DrawnDeviceReading --> Handle_DrawnDeviceReading
            msg_DrawnDeviceWentQuiet --> Handle_DrawnDeviceWentQuiet
            Start_DrawnRegisterDevice -.->|"schedules"| msg_DrawnCheckDeviceHealth
            subgraph legend["Legend"]
                legend_text["Rounded: a message<br/>Hexagon: a message scheduled for later, such as a timeout or a reminder<br/>Rectangle: a method of the saga<br/>Dashed: scheduled, a failure, or a message that finds no saga or a completed one<br/>Messages a method sends through IMessageBus, rather than returns, are shown only when it declares them with [Sends] or [Schedules]<br/>A reminder declared with [ActorReminder] is scheduled when the actor is created<br/>Reminders a method schedules with ScheduleReminder() are shown only when it declares them with [Schedules]"]
            end
            classDef message fill:#e8f1fb,stroke:#3b78c2,color:#10243e
            classDef timeout fill:#fff4dd,stroke:#c98a00,color:#3d2a00
            classDef event fill:#ffe2c6,stroke:#d9731a,color:#3d1f00
            classDef method fill:#f4f4f4,stroke:#6b6b6b,color:#1c1c1c
            classDef compensate fill:#fde8e8,stroke:#c53030,color:#3d0d0d
            classDef legend fill:#ffffff,stroke:#b0b0b0,color:#333333
            class msg_DrawnRegisterDevice,msg_DrawnDecommissionDevice,msg_DrawnDeviceReading,msg_DrawnDeviceWentQuiet message
            class msg_DrawnCheckDeviceHealth timeout
            class Start_DrawnRegisterDevice,Handle_DrawnCheckDeviceHealth,Handle_DrawnDecommissionDevice,Handle_DrawnDeviceReading,Handle_DrawnDeviceWentQuiet method
            class legend_text legend
        """ + "\n";
}

// Ignored by conventional discovery so the other hosts in this assembly, which do not use actors, start
[WolverineIgnore]
[Actor("drawn-device")]
[ActorReminder("health-check", typeof(DrawnCheckDeviceHealth), IntervalSeconds = 60)]
public class DrawnDeviceActor : Actor, IRevisioned
{
    public Guid Id { get; set; }
    public double LastReading { get; set; }
    public DateTimeOffset LastSeen { get; set; }
    public bool Offline { get; set; }

    public static DrawnDeviceActor Start(DrawnRegisterDevice command) => new() { Id = command.DeviceId };

    public void Handle(DrawnDeviceReading reading)
    {
        LastReading = reading.Value;
        LastSeen = DateTimeOffset.UtcNow;
        Offline = false;

        ScheduleReminder("went-quiet", new DrawnDeviceWentQuiet(), DateTimeOffset.UtcNow.AddMinutes(15));
    }

    public void Handle(DrawnDeviceWentQuiet quiet) => Offline = true;

    public void Handle(DrawnCheckDeviceHealth check)
    {
    }

    public void Handle(DrawnDecommissionDevice command) => MarkCompleted();
}

public record DrawnRegisterDevice(Guid DeviceId);

public record DrawnDeviceReading(Guid DeviceId, double Value);

public record DrawnDecommissionDevice(Guid DeviceId);

public class DrawnDeviceWentQuiet;

public class DrawnCheckDeviceHealth;
