using Shouldly;
using Wolverine.RabbitMQ.Internal;
using Xunit;

namespace Wolverine.RabbitMQ.Tests;

/// <summary>
/// GH-6065. Registering a named Rabbit MQ broker before UseRabbitMq() made UseRabbitMq() reconfigure the named broker
/// (replacing its connection settings) instead of creating the default broker, because the unnamed transport lookup
/// returned the first Rabbit MQ transport under any name. No broker is needed: this is all configuration.
/// </summary>
public class named_broker_registered_before_the_default_6065
{
    private readonly BrokerName theOtherBroker = new("other");

    [Fact]
    public void each_broker_keeps_its_own_connection_settings()
    {
        var options = new WolverineOptions();

        options.AddNamedRabbitMqBroker(theOtherBroker, f => f.VirtualHost = "vh-other");
        options.UseRabbitMq(f => f.VirtualHost = "vh-default");

        var transports = options.Transports.OfType<RabbitMqTransport>().ToArray();
        transports.Length.ShouldBe(2);

        var defaultBroker = transports.Single(x => x.Protocol == RabbitMqTransport.ProtocolName);
        var named = transports.Single(x => x.Protocol == theOtherBroker.Name);

        defaultBroker.ConnectionFactory!.VirtualHost.ShouldBe("vh-default");
        named.ConnectionFactory!.VirtualHost.ShouldBe("vh-other");
    }

    [Fact]
    public void unnamed_endpoints_bind_to_the_default_broker()
    {
        var options = new WolverineOptions();

        options.AddNamedRabbitMqBroker(theOtherBroker, f => f.VirtualHost = "vh-other");
        options.UseRabbitMq(f => f.VirtualHost = "vh-default");

        options.ListenToRabbitQueue("incoming-6065");
        options.PublishAllMessages().ToRabbitQueue("outgoing-6065");

        var defaultBroker = options.Transports.OfType<RabbitMqTransport>()
            .Single(x => x.Protocol == RabbitMqTransport.ProtocolName);
        var named = options.Transports.OfType<RabbitMqTransport>().Single(x => x.Protocol == theOtherBroker.Name);

        defaultBroker.Queues.Contains("incoming-6065").ShouldBeTrue();
        defaultBroker.Queues.Contains("outgoing-6065").ShouldBeTrue();
        named.Queues.Contains("incoming-6065").ShouldBeFalse();
        named.Queues.Contains("outgoing-6065").ShouldBeFalse();
    }

    [Fact]
    public void default_registered_first_still_works()
    {
        var options = new WolverineOptions();

        options.UseRabbitMq(f => f.VirtualHost = "vh-default");
        options.AddNamedRabbitMqBroker(theOtherBroker, f => f.VirtualHost = "vh-other");

        options.Transports.OfType<RabbitMqTransport>().Count().ShouldBe(2);
        options.Transports.OfType<RabbitMqTransport>().Single(x => x.Protocol == RabbitMqTransport.ProtocolName)
            .ConnectionFactory!.VirtualHost.ShouldBe("vh-default");
    }
}
