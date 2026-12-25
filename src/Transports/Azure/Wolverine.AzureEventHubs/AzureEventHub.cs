using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Producer;
using JasperFx.Core;
using JasperFx.Descriptors;
using Microsoft.Extensions.Logging;
using Wolverine.AzureEventHubs.Internal;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Transports;
using Wolverine.Transports.Sending;

namespace Wolverine.AzureEventHubs;

/// <summary>
/// One Azure event hub
/// </summary>
public class AzureEventHub : Endpoint<IEventHubEnvelopeMapper, EventHubEnvelopeMapper>, IBrokerEndpoint
{
    public AzureEventHub(AzureEventHubsTransport parent, string hubName, EndpointRole role = EndpointRole.Application)
        : base(new Uri($"{parent.Protocol}://{AzureEventHubsTransport.HubHost}/{hubName}"), role)
    {
        Parent = parent;
        HubName = hubName;
        EndpointName = hubName;
        BrokerRole = "hub";
    }

    [IgnoreDescription]
    public AzureEventHubsTransport Parent { get; }

    public string HubName { get; }

    // See EventHubSending.PartitionKeyFor
    internal override bool KeysSendsByGroupId => true;

    protected override EventHubEnvelopeMapper buildMapper(IWolverineRuntime runtime)
    {
        return new EventHubEnvelopeMapper(this);
    }

    public override ValueTask<IListener> BuildListenerAsync(IWolverineRuntime runtime, IReceiver receiver)
    {
        throw new NotSupportedException(
            $"The Azure Event Hubs transport can only send for now, so Wolverine cannot listen to {Uri}");
    }

    protected override ISender CreateSender(IWolverineRuntime runtime)
    {
        EnvelopeMapper ??= BuildMapper(runtime);

        var producer = Parent.ProducerFor(HubName);
        if (SendsInline)
        {
            return new InlineEventHubSender(this, EnvelopeMapper, producer, runtime.Cancellation);
        }

        var logger = runtime.LoggerFactory.CreateLogger<EventHubSenderProtocol>();
        return new BatchedSender(this,
            new EventHubSenderProtocol(this, EnvelopeMapper, producer, logger, runtime.Cancellation),
            runtime.Cancellation, logger);
    }

    /// <summary>
    /// Does this hub exist? Opens a link to it without sending anything, which needs only the right to send
    /// </summary>
    public async ValueTask<bool> CheckAsync()
    {
        // Not the shared producer: once that has a link it answers without asking the service
        await using var producer = Parent.CreateProducer(HubName, new EventHubProducerClientOptions
        {
            ConnectionOptions = Parent.ProducerOptions.ConnectionOptions,
            RetryOptions = new EventHubsRetryOptions { MaximumRetries = 1, TryTimeout = 15.Seconds() }
        });

        try
        {
            using var batch = await producer.CreateBatchAsync();
            return true;
        }
        catch (EventHubsException e) when (e.Reason == EventHubsException.FailureReason.ResourceNotFound)
        {
            return false;
        }
    }

    // Wolverine never creates or deletes an event hub. That takes Azure Resource Manager, not an Event Hubs connection
    public ValueTask SetupAsync(ILogger logger) => ValueTask.CompletedTask;
    public ValueTask TeardownAsync(ILogger logger) => ValueTask.CompletedTask;
}
