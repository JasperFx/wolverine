using System.Globalization;
using System.Reflection;
using NSubstitute;
using RabbitMQ.Client;
using Shouldly;
using Wolverine.RabbitMQ.Internal;
using Xunit;

namespace Wolverine.RabbitMQ.Tests.Internals;

/// <summary>
/// Under tr-TR an upper case "I" lower cases to the dotless "ı" (U+0131), so names and connection string keys
/// that are lower cased for the broker or for a lookup have to use the invariant culture.
/// </summary>
public class culture_invariant_naming
{
    private static async Task UnderTurkishCultureAsync(Func<Task> action)
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("tr-TR");
            await action();
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Theory]
    [InlineData("Invoices-Exchange", "Invoices-Exchange", true)]
    [InlineData("Missing-Exchange", "Missing-Exchange", false)]
    [InlineData("default", "", true)]
    public async Task exchange_check_uses_the_declared_broker_name(string name, string declaredName, bool exists)
    {
        var channel = Substitute.For<IChannel>();
        if (!exists)
        {
            channel.ExchangeDeclarePassiveAsync(declaredName, Arg.Any<CancellationToken>())
                .Returns(Task.FromException(new InvalidOperationException("Exchange is absent")));
        }

        var connection = Substitute.For<IConnection>();
        connection.CreateChannelAsync(Arg.Any<CreateChannelOptions>(), Arg.Any<CancellationToken>())
            .Returns(channel);

        var transport = new RabbitMqTransport();
        var monitor = new ConnectionMonitor(transport, ConnectionRole.Listening);
        typeof(ConnectionMonitor).GetField("_connection", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(monitor, connection);
        typeof(RabbitMqTransport).GetField("_listenerConnection", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(transport, monitor);

        var exchange = new RabbitMqExchange(name, transport);

        bool found = false;
        await UnderTurkishCultureAsync(async () => found = await exchange.CheckAsync());

        found.ShouldBe(exists);
        await channel.Received().ExchangeDeclarePassiveAsync(declaredName, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task connection_string_keys_are_matched_culture_invariantly()
    {
        var factory = new ConnectionFactory();

        await UnderTurkishCultureAsync(() =>
        {
            ConnectionStringParser.Apply("VIRTUALHOST=weird", factory);
            return Task.CompletedTask;
        });

        factory.VirtualHost.ShouldBe("weird");
    }
}
