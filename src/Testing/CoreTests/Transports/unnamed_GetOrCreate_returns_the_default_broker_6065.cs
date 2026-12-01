using Shouldly;
using Wolverine.Configuration;
using Wolverine.Transports;
using Xunit;

namespace CoreTests.Transports;

/// <summary>
/// GH-6065. With no broker name, <see cref="TransportCollection.GetOrCreate{T}"/> used to return the first transport of
/// type T registered under ANY name. When AddNamedXBroker("b") ran before UseX(), UseX() configured broker b and no
/// default broker was ever created. It now resolves the default broker: the T registered under the protocol a
/// parameterless T answers to.
/// </summary>
public class unnamed_GetOrCreate_returns_the_default_broker_6065
{
    private readonly TransportCollection theTransports = new();

    [Fact]
    public void named_broker_registered_first_does_not_answer_for_the_default()
    {
        var named = theTransports.GetOrCreate<MultiBrokerTransport>(new BrokerName("other"));

        var defaultBroker = theTransports.GetOrCreate<MultiBrokerTransport>();

        defaultBroker.ShouldNotBeSameAs(named);
        defaultBroker.Protocol.ShouldBe(MultiBrokerTransport.ProtocolName);
        named.Protocol.ShouldBe("other");

        theTransports.OfType<MultiBrokerTransport>().Count().ShouldBe(2);
    }

    [Fact]
    public void unnamed_lookup_is_stable_once_the_default_exists()
    {
        theTransports.GetOrCreate<MultiBrokerTransport>(new BrokerName("other"));
        var first = theTransports.GetOrCreate<MultiBrokerTransport>();

        theTransports.GetOrCreate<MultiBrokerTransport>().ShouldBeSameAs(first);
        theTransports.GetOrCreate<MultiBrokerTransport>(new BrokerName("other")).ShouldNotBeSameAs(first);
        theTransports.OfType<MultiBrokerTransport>().Count().ShouldBe(2);
    }

    [Fact]
    public void default_registered_first_is_still_the_default()
    {
        var defaultBroker = theTransports.GetOrCreate<MultiBrokerTransport>();
        var named = theTransports.GetOrCreate<MultiBrokerTransport>(new BrokerName("other"));

        theTransports.GetOrCreate<MultiBrokerTransport>().ShouldBeSameAs(defaultBroker);
        theTransports.GetOrCreate<MultiBrokerTransport>(new BrokerName("other")).ShouldBeSameAs(named);
    }

    [Fact]
    public void a_default_added_directly_is_found_by_the_unnamed_lookup()
    {
        theTransports.GetOrCreate<MultiBrokerTransport>(new BrokerName("other"));
        var added = new MultiBrokerTransport();
        theTransports.Add(added);

        theTransports.GetOrCreate<MultiBrokerTransport>().ShouldBeSameAs(added);
    }

    [Fact]
    public void built_in_transports_still_resolve()
    {
        var local = theTransports.GetOrCreate<Wolverine.Transports.Local.LocalTransport>();
        theTransports.GetOrCreate<Wolverine.Transports.Local.LocalTransport>().ShouldBeSameAs(local);
        theTransports.ForScheme("local").ShouldBeSameAs(local);
    }
}

public class MultiBrokerTransport : TransportBase<Endpoint>
{
    public const string ProtocolName = "multibroker";

    public MultiBrokerTransport() : this(ProtocolName)
    {
    }

    public MultiBrokerTransport(string protocol) : base(protocol, "Multi Broker Test Transport", [protocol])
    {
    }

    protected override IEnumerable<Endpoint> endpoints() => [];

    protected override Endpoint findEndpointByUri(Uri uri) => throw new NotSupportedException();
}
