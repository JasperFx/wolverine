using NSubstitute;
using Shouldly;
using Wolverine;
using Wolverine.Runtime;
using Wolverine.Transports;
using Xunit;

namespace CoreTests.Transports;

/// <summary>
/// GH-7118. With a broker connection per tenant, one endpoint has a listener for every broker inside a compound
/// listener. Back pressure pauses all of them in place if every one can do it, as it does for a single listener.
/// </summary>
public class compound_listener_pauses_in_place_7118
{
    private readonly CompoundListener theCompound = new(new Uri("kafka://topic/orders"));
    private readonly FlagListener theDefault = new();
    private readonly FlagListener theTenant = new();

    private IPausesForBackPressure pausable => theCompound;

    public compound_listener_pauses_in_place_7118()
    {
        theCompound.Inner.Add(theDefault);
        theCompound.Inner.Add(theTenant);
    }

    [Fact]
    public void pauses_in_place_only_if_every_inner_listener_does()
    {
        pausable.PausesForBackPressure.ShouldBeTrue();

        theTenant.PausesForBackPressure = false;
        pausable.PausesForBackPressure.ShouldBeFalse();
    }

    [Fact]
    public void a_listener_that_cannot_pause_keeps_the_compound_from_pausing()
    {
        theCompound.Inner.Add(Substitute.For<IListener>());
        pausable.PausesForBackPressure.ShouldBeFalse();

        ((IPausesForBackPressure)new CompoundListener(new Uri("kafka://topic/empty"))).PausesForBackPressure
            .ShouldBeFalse();
    }

    [Fact]
    public async Task pause_and_resume_reach_every_inner_listener()
    {
        await pausable.PauseForBackPressureAsync();
        theDefault.IsPaused.ShouldBeTrue();
        theTenant.IsPaused.ShouldBeTrue();

        await pausable.ResumeAfterBackPressureAsync();
        theDefault.IsPaused.ShouldBeFalse();
        theTenant.IsPaused.ShouldBeFalse();
        theDefault.Stopped.ShouldBeFalse();
    }

    [Fact]
    public async Task a_listener_swapped_in_while_paused_waits_for_the_resume_too()
    {
        await pausable.PauseForBackPressureAsync();

        var replacement = new FlagListener();
        theCompound.TryReplace(theTenant, replacement).ShouldBeTrue();
        replacement.IsPaused.ShouldBeTrue();

        await pausable.ResumeAfterBackPressureAsync();
        replacement.IsPaused.ShouldBeFalse();
    }

    [Fact]
    public async Task a_listener_swapped_in_after_the_resume_is_not_paused()
    {
        await pausable.PauseForBackPressureAsync();
        await pausable.ResumeAfterBackPressureAsync();

        var replacement = new FlagListener();
        theCompound.TryReplace(theTenant, replacement).ShouldBeTrue();
        replacement.IsPaused.ShouldBeFalse();
    }

    private class FlagListener : IPausesForBackPressure
    {
        public bool IsPaused { get; private set; }
        public bool Stopped { get; private set; }
        public bool PausesForBackPressure { get; set; } = true;

        public ValueTask PauseForBackPressureAsync()
        {
            IsPaused = true;
            return ValueTask.CompletedTask;
        }

        public ValueTask ResumeAfterBackPressureAsync()
        {
            IsPaused = false;
            return ValueTask.CompletedTask;
        }

        public Uri Address { get; } = new("kafka://topic/orders");
        public IHandlerPipeline? Pipeline => null;
        public ValueTask CompleteAsync(Envelope envelope) => ValueTask.CompletedTask;
        public ValueTask DeferAsync(Envelope envelope) => ValueTask.CompletedTask;

        public ValueTask StopAsync()
        {
            Stopped = true;
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
