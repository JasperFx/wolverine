using Shouldly;
using Wolverine.RabbitMQ.Internal;
using Xunit;

namespace Wolverine.RabbitMQ.Tests;

/// <summary>
/// Publishing to a named Rabbit MQ broker with an upper case letter in its name threw
/// "Unknown Transport scheme 'internal'", because the broker name is the Uri scheme of its endpoints and
/// <see cref="Uri" /> lower cases every scheme. No broker is needed: this is all configuration.
/// </summary>
public class named_broker_with_a_mixed_case_name
{
    private readonly WolverineOptions theOptions = new();

    public named_broker_with_a_mixed_case_name()
    {
        theOptions.AddNamedRabbitMqBroker(new BrokerName("Internal"), f => f.VirtualHost = "vh-internal");
    }

    private RabbitMqTransport theTransport => theOptions.Transports.OfType<RabbitMqTransport>().Single();

    [Theory]
    [InlineData("Internal")]
    [InlineData("internal")]
    public void publish_to_a_queue(string name)
    {
        theOptions.PublishAllMessages().ToRabbitQueueOnNamedBroker(new BrokerName(name), "orders");

        var queue = theTransport.Queues["orders"];
        queue.Uri.ShouldBe(new Uri("internal://queue/orders"));
        queue.Subscriptions.ShouldHaveSingleItem();
        theTransport.ConnectionFactory!.VirtualHost.ShouldBe("vh-internal");
    }

    [Theory]
    [InlineData("Internal")]
    [InlineData("internal")]
    public void listen_to_a_queue(string name)
    {
        theOptions.ListenToRabbitQueueOnNamedBroker(new BrokerName(name), "orders");

        // Listening never threw, but the listener's own Uri did not lead back to it
        var queue = theOptions.Transports.TryGetEndpoint(new Uri("internal://queue/orders"));
        queue.ShouldBeSameAs(theTransport.Queues["orders"]);
        queue!.IsListener.ShouldBeTrue();
    }
}
