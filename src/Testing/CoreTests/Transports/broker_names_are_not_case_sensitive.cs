using JasperFx.Core;
using Shouldly;
using Wolverine.Configuration;
using Wolverine.Transports;
using Xunit;

namespace CoreTests.Transports;

/// <summary>
/// The name of a named broker is the Uri scheme of its endpoints, and <see cref="Uri" /> lower cases every scheme. A
/// broker registered as "Internal" was stored under that exact key, so no endpoint Uri ever led back to it and
/// publishing to it threw "Unknown Transport scheme 'internal'".
/// </summary>
public class broker_names_are_not_case_sensitive
{
    private readonly TransportCollection theTransports = new();

    [Fact]
    public void a_lower_case_name_is_unchanged()
    {
        var transport = theTransports.GetOrCreate<NamedQueueTransport>(new BrokerName("internal"));

        new BrokerName("internal").Name.ShouldBe("internal");
        transport.Protocol.ShouldBe("internal");
        transport.Queues["orders"].Uri.OriginalString.ShouldBe("internal://orders");
    }

    [Fact]
    public void names_that_differ_only_in_case_are_the_same_name()
    {
        new BrokerName("Internal").ShouldBe(new BrokerName("INTERNAL"));
        (new BrokerName("other") with { Name = "Internal" }).ShouldBe(new BrokerName("internal"));
    }

    [Theory]
    [InlineData("Internal")]
    [InlineData("internal")]
    [InlineData("INTERNAL")]
    public void the_same_broker_is_found_in_any_casing(string name)
    {
        var transport = theTransports.GetOrCreate<NamedQueueTransport>(new BrokerName("Internal"));

        theTransports.GetOrCreate<NamedQueueTransport>(new BrokerName(name)).ShouldBeSameAs(transport);
        theTransports.ForScheme(name).ShouldBeSameAs(transport);
        theTransports.OfType<NamedQueueTransport>().Count().ShouldBe(1);
    }

    [Fact]
    public void the_uri_of_an_endpoint_leads_back_to_that_endpoint()
    {
        var transport = theTransports.GetOrCreate<NamedQueueTransport>(new BrokerName("Internal"));
        var endpoint = transport.Queues["orders"];

        theTransports.GetOrCreateEndpoint(endpoint.Uri).ShouldBeSameAs(endpoint);
        theTransports.TryGetEndpoint(endpoint.Uri).ShouldBeSameAs(endpoint);
    }

    public class NamedQueueTransport : TransportBase<FakeEndpoint>
    {
        public NamedQueueTransport() : this("namedqueue")
        {
        }

        public NamedQueueTransport(string protocol) : base(protocol, "Named Queue Test Transport", [protocol])
        {
            Queues = new(name => new FakeEndpoint(new Uri($"{Protocol}://{name}"), EndpointRole.Application));
        }

        public LightweightCache<string, FakeEndpoint> Queues { get; }

        protected override IEnumerable<FakeEndpoint> endpoints() => Queues;

        protected override FakeEndpoint findEndpointByUri(Uri uri) => Queues[uri.Host];
    }
}
