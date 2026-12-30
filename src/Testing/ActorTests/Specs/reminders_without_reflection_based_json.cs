using System.Text.Json.Serialization;
using Bobcat;
using Bobcat.Engine;
using Bobcat.Xunit;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Bobcat;

namespace ActorTests.Specs;

/// <summary>
///     GH-7106. The device in an application whose JSON comes from a source-generated context, with reflection-based JSON
///     off, as it is in a Native AOT publish
/// </summary>
public class DeviceJsonSpecHost : ActorSpecHost
{
    protected override string Schema => "actor_specs_json";

    protected override void ConfigureActors(WolverineOptions opts, ActorOptions actors) =>
        actors.ReflectionBasedJsonIsOffForTesting = true;

    protected override void Configure(WolverineOptions opts)
    {
        base.Configure(opts);
        opts.UseSystemTextJsonForSerialization(DeviceJsonContext.Default);
    }
}

[JsonSerializable(typeof(RegisterDevice))]
[JsonSerializable(typeof(DeviceReading))]
[JsonSerializable(typeof(DeviceWentQuiet))]
[JsonSerializable(typeof(CheckDeviceHealth))]
internal partial class DeviceJsonContext : JsonSerializerContext;

[BobcatFeature("Actor reminders without reflection-based JSON")]
public class reminders_without_reflection_based_json(DeviceJsonSpecHost app)
    : ActorSpec(app), IClassFixture<DeviceJsonSpecHost>
{
    private const string FromTheContext =
        "Where reflection-based JSON is off, a reminder's message is written and read with the application's source-generated context";

    private readonly Guid theDevice = Guid.NewGuid();

    [BobcatSpec(Rule = FromTheContext)]
    public async Task a_reminder_a_handler_schedules_is_delivered()
    {
        GivenTheClockReads("09:00");
        await GivenReceived(new RegisterDevice(theDevice));
        await GivenReceived(new DeviceReading(theDevice, 20.5));

        await WhenElapsed("15 minutes");

        await ThenDeviceIsOffline(theDevice);
        await ThenNoReminder(typeof(Device), theDevice, "went-quiet");
    }

    [BobcatSpec(Rule = FromTheContext)]
    public async Task a_reminder_the_actor_type_declares_is_delivered()
    {
        GivenTheClockReads("09:00");
        await GivenReceived(new RegisterDevice(theDevice));

        await WhenElapsed("5 minutes");

        await ThenHealthChecks(theDevice, 5);
    }

    [BobcatSpec(Rule = "An operator's controls need no JSON metadata from the application: Wolverine.Actors brings its own")]
    public async Task an_operator_cancels_a_reminder()
    {
        GivenTheClockReads("09:00");
        await GivenReceived(new RegisterDevice(theDevice));

        await WhenReminderCancelled(typeof(Device), theDevice, "health-check");

        ThenRegistryAnswers(ActorControlOutcome.Accepted);
        await ThenNoReminder(typeof(Device), theDevice, "health-check");
    }
}
