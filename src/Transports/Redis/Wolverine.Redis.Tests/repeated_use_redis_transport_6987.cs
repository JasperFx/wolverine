using System.Linq;
using NSubstitute;
using Shouldly;
using StackExchange.Redis;
using Wolverine.Redis.Internal;
using Xunit;

namespace Wolverine.Redis.Tests;

// GH-6987. UseRedisTransport() used to add a new transport on every call, and the transport collection keeps one per
// protocol, so a second call threw away the first transport and everything configured on it: a stream an actor topology
// or a module had already put on the first one belonged to a transport that was never started. Repeated calls now
// configure one transport, as UseRabbitMq() does, and the last connection named wins, as with UseRabbitMq(configure)
public class repeated_use_redis_transport_6987
{
    [Fact]
    public void a_second_call_with_the_same_connection_configures_the_same_transport()
    {
        var options = new WolverineOptions();

        options.UseRedisTransport("localhost:6379").AutoProvision();
        options.PublishAllMessages().ToRedisStream("first-module");

        options.UseRedisTransport("localhost:6379");
        options.PublishAllMessages().ToRedisStream("second-module");

        var transport = options.Transports.OfType<RedisTransport>().ShouldHaveSingleItem();
        transport.AutoProvision.ShouldBeTrue();
        transport.Endpoints().OfType<RedisStreamEndpoint>().Select(x => x.StreamKey)
            .ShouldBe(["first-module", "second-module"], ignoreOrder: true);
    }

    [Fact]
    public void a_stream_configured_before_the_first_call_stays_on_the_transport()
    {
        var options = new WolverineOptions();

        // Finds or creates the default transport first
        options.ListenToRedisStream("early-stream", "group");
        options.UseRedisTransport("localhost:6379");

        var transport = options.Transports.OfType<RedisTransport>().ShouldHaveSingleItem();
        transport.Endpoints().OfType<RedisStreamEndpoint>().Select(x => x.StreamKey).ShouldContain("early-stream");
    }

    [Fact]
    public void the_last_connection_string_wins()
    {
        var options = new WolverineOptions();

        options.UseRedisTransport("localhost:6379");
        options.UseRedisTransport("otherhost:6380");

        var transport = options.Transports.OfType<RedisTransport>().ShouldHaveSingleItem();
        transport.ConnectionString.ShouldBe("otherhost:6380");
    }

    [Fact]
    public void the_last_connection_source_wins_whatever_its_kind()
    {
        var options = new WolverineOptions();
        var multiplexer = Substitute.For<IConnectionMultiplexer>();

        options.UseRedisTransport("localhost:6379");
        options.UseRedisTransport(multiplexer);

        var transport = options.Transports.OfType<RedisTransport>().ShouldHaveSingleItem();
        transport.ConnectionString.ShouldBeNull();
        transport.GetConnection().ShouldBeSameAs(multiplexer);
        transport.ConnectionSummary.ShouldBe("caller-managed IConnectionMultiplexer");
    }

    [Fact]
    public void a_named_connection_reuses_the_transport_too()
    {
        var options = new WolverineOptions();

        options.UseRedisTransport("localhost:6379");
        options.PublishAllMessages().ToRedisStream("configured-first");
        options.UseRedisTransportUsingNamedConnection("redis");

        var transport = options.Transports.OfType<RedisTransport>().ShouldHaveSingleItem();
        transport.Endpoints().OfType<RedisStreamEndpoint>().Select(x => x.StreamKey).ShouldContain("configured-first");
    }
}
