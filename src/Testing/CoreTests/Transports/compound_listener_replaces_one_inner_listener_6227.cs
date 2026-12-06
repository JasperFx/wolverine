using NSubstitute;
using Shouldly;
using Wolverine.Transports;
using Xunit;

namespace CoreTests.Transports;

/// <summary>
/// GH-6227. Under Kafka broker-per-tenant, one tenant's listener whose consumer stopped for good is rebuilt inside the
/// endpoint's compound listener alone, rather than by restarting every cluster's listener.
/// </summary>
public class compound_listener_replaces_one_inner_listener_6227
{
    private readonly CompoundListener theCompound = new(new Uri("kafka://topic/orders"));
    private readonly IListener theDefault = Substitute.For<IListener>();
    private readonly IListener theTenant = Substitute.For<IListener>();
    private readonly IListener theReplacement = Substitute.For<IListener>();

    public compound_listener_replaces_one_inner_listener_6227()
    {
        theCompound.Inner.Add(theDefault);
        theCompound.Inner.Add(theTenant);
    }

    [Fact]
    public async Task the_replacement_takes_the_listener_s_place_and_is_the_one_stopped()
    {
        theCompound.TryReplace(theTenant, theReplacement).ShouldBeTrue();

        theCompound.Inner.ShouldBe([theDefault, theReplacement]);

        await theCompound.StopAsync();

        await theReplacement.Received(1).StopAsync();
        await theTenant.DidNotReceive().StopAsync();
    }

    [Fact]
    public async Task nothing_is_replaced_once_the_compound_stops()
    {
        await theCompound.StopAsync();

        theCompound.TryReplace(theTenant, theReplacement).ShouldBeFalse();
        theCompound.Inner.ShouldBe([theDefault, theTenant]);
    }

    [Fact]
    public async Task nothing_is_replaced_once_the_compound_is_disposed()
    {
        await theCompound.DisposeAsync();

        theCompound.TryReplace(theTenant, theReplacement).ShouldBeFalse();
    }

    [Fact]
    public void a_listener_that_is_not_inside_is_not_replaced()
    {
        theCompound.TryReplace(Substitute.For<IListener>(), theReplacement).ShouldBeFalse();
        theCompound.Inner.ShouldBe([theDefault, theTenant]);
    }
}
