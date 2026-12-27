using Shouldly;
using Xunit;

namespace Wolverine.Pulsar.Tests;

/// <summary>
/// GH-6065. Pulsar replay took no broker name, so topics on a named Pulsar broker could not be replayed, and the
/// unnamed lookup returned whichever Pulsar transport was registered first. No Pulsar broker needed.
/// </summary>
public class pulsar_replay_finds_the_named_broker_6065
{
    private readonly WolverineOptions theOptions = new();

    public pulsar_replay_finds_the_named_broker_6065()
    {
        // Named broker first, so a "first instance" lookup would pick it
        theOptions.AddNamedPulsarBroker(new BrokerName("other"), _ => { });
        theOptions.UsePulsar(_ => { });
    }

    [Fact]
    public void no_broker_name_resolves_the_default_broker()
    {
        PulsarReplayExtensions.FindTransport(theOptions.Transports, null).Protocol
            .ShouldBe(PulsarTransport.ProtocolName);
    }

    [Fact]
    public void a_broker_name_resolves_that_broker()
    {
        PulsarReplayExtensions.FindTransport(theOptions.Transports, "other").Protocol.ShouldBe("other");
    }

    [Theory]
    [InlineData("Internal")]
    [InlineData("internal")]
    public void a_mixed_case_broker_name_is_found_in_any_casing(string name)
    {
        theOptions.AddNamedPulsarBroker(new BrokerName("Internal"), _ => { });

        PulsarReplayExtensions.FindTransport(theOptions.Transports, name).Protocol.ShouldBe("internal");
    }

    [Fact]
    public void an_unknown_broker_name_is_refused()
    {
        Should.Throw<ArgumentOutOfRangeException>(() =>
            PulsarReplayExtensions.FindTransport(theOptions.Transports, "missing"));
    }
}
