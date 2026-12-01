using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using Wolverine.RabbitMQ.Internal;
using Wolverine.Runtime;

namespace Wolverine.RabbitMQ;

public static class DynamicObjectCreationExtensions
{
    /// <summary>
    /// Runtime creation of Rabbit MQ queues, exchanges, and bindings.
    /// </summary>
    /// <param name="runtime"></param>
    /// <param name="creation"></param>
    /// <exception cref="ArgumentNullException"></exception>
    public static Task ModifyRabbitMqObjects(this IWolverineRuntime runtime, Action<RabbitMqObjects> creation)
    {
        return runtime.ModifyRabbitMqObjects(creation, null);
    }

    /// <summary>
    /// Runtime creation of Rabbit MQ queues, exchanges, and bindings on a specific broker. Pass the
    /// <paramref name="brokerName"/> of a broker registered with <c>AddNamedRabbitMqBroker()</c>, or null for the
    /// default broker. GH-6065.
    /// </summary>
    /// <param name="runtime"></param>
    /// <param name="creation"></param>
    /// <param name="brokerName">The named broker, or null for the default Rabbit MQ broker</param>
    /// <exception cref="ArgumentNullException"></exception>
    public static async Task ModifyRabbitMqObjects(this IWolverineRuntime runtime, Action<RabbitMqObjects> creation,
        BrokerName? brokerName)
    {
        if (runtime == null)
        {
            throw new ArgumentNullException(nameof(runtime));
        }

        if (creation == null)
        {
            throw new ArgumentNullException(nameof(creation));
        }

        var transport = findTransport(runtime, brokerName);
        var objects = new RabbitMqObjects(transport, runtime.LoggerFactory.CreateLogger<RabbitMqObjects>());

        creation(objects);

        await objects.DeclareAllAsync();
    }

    /// <summary>
    /// Will un-bind a queue to an exchange
    /// </summary>
    /// <param name="queueName"></param>
    /// <param name="exchangeName"></param>
    /// <param name="routingKey">Binding key name</param>
    public static Task UnBindRabbitMqQueue(this IWolverineRuntime runtime, string queueName, string exchangeName, string routingKey)
    {
        return runtime.UnBindRabbitMqQueue(queueName, exchangeName, routingKey, null);
    }

    /// <summary>
    /// Will un-bind a queue to an exchange on a specific broker. GH-6065.
    /// </summary>
    /// <param name="queueName"></param>
    /// <param name="exchangeName"></param>
    /// <param name="routingKey">Binding key name</param>
    /// <param name="brokerName">The named broker, or null for the default Rabbit MQ broker</param>
    public static async Task UnBindRabbitMqQueue(this IWolverineRuntime runtime, string queueName, string exchangeName, string routingKey,
        BrokerName? brokerName)
    {
        var transport = findTransport(runtime, brokerName);
        await transport.WithAdminChannelAsync(model => model.QueueUnbindAsync(queueName, exchangeName, routingKey));
    }

    /// <summary>
    /// Will un-bind an exchange-to-exchange binding
    /// </summary>
    /// <param name="runtime"></param>
    /// <param name="destinationExchangeName">The destination exchange name</param>
    /// <param name="sourceExchangeName">The source exchange name</param>
    /// <param name="routingKey">Binding key name</param>
    public static Task UnBindRabbitMqExchange(this IWolverineRuntime runtime, string destinationExchangeName, string sourceExchangeName, string routingKey)
    {
        return runtime.UnBindRabbitMqExchange(destinationExchangeName, sourceExchangeName, routingKey, null);
    }

    /// <summary>
    /// Will un-bind an exchange-to-exchange binding on a specific broker. GH-6065.
    /// </summary>
    /// <param name="runtime"></param>
    /// <param name="destinationExchangeName">The destination exchange name</param>
    /// <param name="sourceExchangeName">The source exchange name</param>
    /// <param name="routingKey">Binding key name</param>
    /// <param name="brokerName">The named broker, or null for the default Rabbit MQ broker</param>
    public static async Task UnBindRabbitMqExchange(this IWolverineRuntime runtime, string destinationExchangeName, string sourceExchangeName, string routingKey,
        BrokerName? brokerName)
    {
        var transport = findTransport(runtime, brokerName);
        await transport.WithAdminChannelAsync(model => model.ExchangeUnbindAsync(destinationExchangeName, sourceExchangeName, routingKey));
    }

    private static RabbitMqTransport findTransport(IWolverineRuntime runtime, BrokerName? brokerName)
    {
        if (brokerName == null)
        {
            return runtime.Options.Transports.GetOrCreate<RabbitMqTransport>();
        }

        // A named broker has to be registered already: creating one here, after startup, would yield an
        // unconnected transport
        return runtime.Options.Transports.OfType<RabbitMqTransport>().FirstOrDefault(x => x.Protocol == brokerName.Name)
               ?? throw new ArgumentOutOfRangeException(nameof(brokerName),
                   $"No Rabbit MQ broker named '{brokerName.Name}' is registered. Use AddNamedRabbitMqBroker() to register it.");
    }
}

public class RabbitMqObjects
{
    private readonly RabbitMqTransport _transport;
    private readonly ILogger<RabbitMqObjects> _logger;

    private readonly List<RabbitMqExchange> _exchanges = new();
    private readonly List<RabbitMqQueue> _queues = new();

    internal RabbitMqObjects(RabbitMqTransport transport, ILogger<RabbitMqObjects> logger)
    {
        _transport = transport;
        _logger = logger;
    }

    /// <summary>
    /// Declare a new exchange. Will not be created if it already exists
    /// on the Rabbit MQ broker. Will throw an exception if the declared configuration
    /// is different from the existing exchange
    /// </summary>
    /// <param name="exchangeName"></param>
    /// <returns></returns>
    public RabbitMqExchange DeclareExchange(string exchangeName)
    {
        var exchange = _transport.Exchanges[exchangeName];
        _exchanges.Add(exchange);
        return exchange;
    }

    /// <summary>
    /// Declare a new queue. Will not be created it it already exists on
    /// the Rabbit MQ broker. Will throw an exception if the declared configuration
    /// is different from the existing queue
    /// </summary>
    /// <param name="queueName"></param>
    /// <returns></returns>
    public RabbitMqQueue DeclareQueue(string queueName)
    {
        var queue = _transport.Queues[queueName];
        _queues.Add(queue);

        return queue;
    }

    internal async Task DeclareAllAsync()
    {
        await _transport.WithAdminChannelAsync(async model =>
        {
            foreach (var exchange in _exchanges)
            {
                await exchange.DeclareAsync(model, _logger);
            }

            foreach (var queue in _queues)
            {
                await queue.DeclareAsync(model, _logger);

                foreach (var binding in queue.Bindings())
                {
                    await binding.DeclareAsync(model, _logger);
                }
            }
        });
    }
}