using JasperFx.Core.Reflection;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.Transports;

namespace FolderTransport;

#region sample_folder_configuration_extensions

public static class FolderTransportExtensions
{
    public static FolderTransportExpression UseFolderTransport(this WolverineOptions options, string rootDirectory)
    {
        var transport = options.Transports.GetOrCreate<FolderTransport>();
        transport.RootDirectory = rootDirectory;
        return new FolderTransportExpression(transport, options);
    }

    public static FolderListenerConfiguration ListenToFolder(this WolverineOptions options, string queueName)
    {
        var endpoint = options.Transports.GetOrCreate<FolderTransport>().QueueFor(queueName);
        endpoint.IsListener = true;
        return new FolderListenerConfiguration(endpoint);
    }

    public static FolderSubscriberConfiguration ToFolder(this IPublishToExpression publishing, string queueName)
    {
        var transports = publishing.As<PublishingExpression>().Parent.Transports;
        var endpoint = transports.GetOrCreate<FolderTransport>().QueueFor(queueName);

        // This is what adds the subscription to the endpoint
        publishing.To(endpoint.Uri);
        return new FolderSubscriberConfiguration(endpoint);
    }
}

#endregion

#region sample_folder_fluent_interface

// Adds AutoProvision(), AutoPurgeOnStartup(), PrefixIdentifiers(), ConfigureListeners(), ConfigureSenders()
public class FolderTransportExpression : BrokerExpression<FolderTransport, FolderEndpoint, FolderEndpoint,
    FolderListenerConfiguration, FolderSubscriberConfiguration, FolderTransportExpression>
{
    public FolderTransportExpression(FolderTransport transport, WolverineOptions options) : base(transport, options)
    {
    }

    protected override FolderListenerConfiguration createListenerExpression(FolderEndpoint listenerEndpoint)
        => new(listenerEndpoint);

    protected override FolderSubscriberConfiguration createSubscriberExpression(FolderEndpoint subscriberEndpoint)
        => new(subscriberEndpoint);
}

// Adds ProcessInline(), BufferedInMemory(), UseDurableInbox(), ListenerCount(), Sequential() and so on
public class FolderListenerConfiguration : ListenerConfiguration<FolderListenerConfiguration, FolderEndpoint>
{
    public FolderListenerConfiguration(FolderEndpoint endpoint) : base(endpoint)
    {
    }

    /// <summary>
    /// How long a message may stay unsettled before another consumer gets it
    /// </summary>
    public FolderListenerConfiguration LeaseDuration(TimeSpan duration)
    {
        // Not applied here, but when the endpoint compiles. Your own configuration then wins over endpoint policies
        add(endpoint => endpoint.LeaseDuration = duration);
        return this;
    }

    /// <summary>
    /// Leave dead letters to Wolverine's message store instead of the queue's errors folder
    /// </summary>
    public FolderListenerConfiguration DisableDeadLetterQueueing()
    {
        add(endpoint => endpoint.DeadLetterQueueEnabled = false);
        return this;
    }
}

// Adds SendInline(), BufferedInMemory(), UseDurableOutbox(), CustomizeOutgoing(), CircuitBreaking() and so on
public class FolderSubscriberConfiguration : SubscriberConfiguration<FolderSubscriberConfiguration, FolderEndpoint>
{
    public FolderSubscriberConfiguration(FolderEndpoint endpoint) : base(endpoint)
    {
    }
}

#endregion
