using Bobcat;
using Bobcat.Xunit;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.Transports;

namespace ActorTests.Specs;

/// <summary>
///     The application of <see cref="ActorSpecHost" />, with small buffering limits on its slot listeners: a listener
///     stops taking in messages at 5 waiting, and starts again at 2
/// </summary>
public class BackPressureSpecHost : ActorSpecHost
{
    protected override string Schema => "actor_specs_back_pressure";

    protected override void Configure(WolverineOptions opts) =>
        opts.Policies.Add(new LambdaEndpointPolicy<Endpoint>((e, _) =>
        {
            if (e.Uri.Scheme != "local" && e.IsListener) e.BufferingLimits = new BufferingLimits(5, 2);
        }));
}

// GH-6950. Back pressure is per listener, and a slot has one listener for all of its actors. So one actor that is sent
// messages faster than it handles them fills its slot's buffers, and the whole slot stops taking in messages: an idle
// actor in the same slot waits with it. The limit is checked on a timer, so a slot can take in more than its maximum
// before it stops
[BobcatFeature("One hot actor and its slot")]
[BobcatRule("An actor that receives faster than it handles fills its slot's buffers, and back pressure then holds up the whole slot")]
public class one_hot_actor_and_its_slot : ActorSpec, IClassFixture<BackPressureSpecHost>, IAsyncDisposable
{
    private readonly Guid theGauge = Guid.NewGuid();
    private readonly Guid theIdleGauge;

    public one_hot_actor_and_its_slot(BackPressureSpecHost app) : base(app)
    {
        theIdleGauge = IdInTheSameSlotAs(typeof(Gauge), theGauge);
    }

    public ValueTask DisposeAsync() => CleanUpLongRunningWorkAsync();

    [BobcatSpec]
    public async Task one_hot_actor_applies_back_pressure_to_its_slot()
    {
        await GivenReceived(new InstallGauge(theGauge));
        await GivenReceived(new InstallGauge(theIdleGauge));
        GivenGaugesInTheSameSlot(theGauge, theIdleGauge);
        await GivenInTheMiddleOfASlowRecording(theGauge, 1.0);

        await WhenManyPressuresAreSent(12, 2.0, theGauge);

        await ThenSlotListenerIs(theGauge, ListeningStatus.TooBusy);

        await WhenSentAndTimePasses(new RecordPressure(theIdleGauge, 50.0), "2 seconds");

        await ThenNoPressures(theIdleGauge);

        WhenTheValveOpens(theGauge);

        await ThenSlotListenerIs(theGauge, ListeningStatus.Accepting);
        await ThenGoesOnToStorePressures(theIdleGauge, "50.0");
        await ThenGoesOnToStorePressures(theGauge,
            "1.0, 2.0, 3.0, 4.0, 5.0, 6.0, 7.0, 8.0, 9.0, 10.0, 11.0, 12.0, 13.0");
    }
}
