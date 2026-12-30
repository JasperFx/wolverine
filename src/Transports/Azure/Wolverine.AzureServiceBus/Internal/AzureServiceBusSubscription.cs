using System.Diagnostics;
using System.Text;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Descriptors;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Newtonsoft;
using Wolverine.Runtime.Interop.MassTransit;
using Wolverine.Transports;
using Wolverine.Transports.Sending;
using Wolverine.Util;

namespace Wolverine.AzureServiceBus.Internal;

public class AzureServiceBusSubscription : AzureServiceBusEndpoint, IBrokerQueue, IMassTransitInteropEndpoint
{
    private bool _hasInitialized;

    public AzureServiceBusSubscription(AzureServiceBusTransport parent, AzureServiceBusTopic topic,
        string subscriptionName) : base(parent,
        new Uri($"{parent.Protocol}://topic/{Uri.EscapeDataString(topic.TopicName)}/{subscriptionName}"),
        EndpointRole.Application)
    {
        if (parent == null)
        {
            throw new ArgumentNullException(nameof(parent));
        }

        SubscriptionName = EndpointName = subscriptionName;
        Topic = topic ?? throw new ArgumentNullException(nameof(topic));

        Options = new CreateSubscriptionOptions(Topic.TopicName, SubscriptionName);

        // default is a simple 1=1 filter
        // This is the same rule as the one used if you
        // use CreateSubscriptionAsync() without specifying a rule
        RuleOptions = new CreateRuleOptions();
        BrokerRole = "subscription";
    }

    [ChildDescription]
    public CreateSubscriptionOptions Options { get; }

    [ChildDescription]
    public CreateRuleOptions RuleOptions { get; }

    public string SubscriptionName { get; }

    // No attribute needed — AzureServiceBusTopic.ToString() returns TopicName,
    // so this property renders as the topic name string (per audit decision).
    public AzureServiceBusTopic Topic { get; }

    // Subscriptions dead-letter to their native $DeadLetterQueue sub-queue. EnableDeadLetterQueueRecovery()
    // promotes that to NativeWithRecovery when the recovery listener drains this subscription's sub-queue,
    // by the same rule as AzureServiceBusDeadLetterQueueListener.resolveSources() (GH-5313).
    public override DeadLetterStorageMode DeadLetterStorage
    {
        get
        {
            var recovery = Parent.DeadLetterQueueRecovery;
            return recovery != null && IsListener && recovery.Drains(Parent, SubscriptionName)
                ? DeadLetterStorageMode.NativeWithRecovery
                : DeadLetterStorageMode.Native;
        }
    }

    // GH-5809. A requeue or native scheduled retry from this subscription sends its copy to the retry queue, which
    // only exists while system queues are enabled. Without it, AzureServiceBusTransport.buildListenerForSubscription
    // falls back to publishing the copy to the topic, and every subscription on the topic receives it again.
    protected internal override IEnumerable<string> validateModeConfiguration()
    {
        foreach (var message in base.validateModeConfiguration())
        {
            yield return message;
        }

        if (!Parent.SystemQueuesEnabled && Parent.AssertsSubscriptionRequeuesDoNotFanOut)
        {
            yield return requeuesFanOutMessage() +
                         " AssertSubscriptionRequeuesDoNotFanOut() was configured, so Wolverine refuses to start.";
        }
    }

    protected internal override IEnumerable<string> listenerConfigurationWarnings()
    {
        foreach (var message in base.listenerConfigurationWarnings())
        {
            yield return message;
        }

        if (!Parent.SystemQueuesEnabled && !Parent.AssertsSubscriptionRequeuesDoNotFanOut)
        {
            yield return requeuesFanOutMessage();
        }
    }

    private string requeuesFanOutMessage()
    {
        return
            $"Azure Service Bus subscription '{Uri}' is listening with system queues disabled (SystemQueuesAreEnabled(false)), " +
            $"so there is no retry queue. A Requeue(), a native scheduled retry, or a buffered listener that stops with messages waiting in memory will publish its copies " +
            $"to topic '{Topic.TopicName}', which fans them out to every subscription on that topic, including other services' " +
            "subscriptions. Use SystemQueuesAreEnabled(true) so the copies go to this service's own retry queue.";
    }

    public override ValueTask<IListener> BuildListenerAsync(IWolverineRuntime runtime, IReceiver receiver)
    {
        return Parent.BuildListenerForSubscription(runtime, receiver, this);
    }

    // GH-4510. Structural, not just a throw: a sticky handler binding used to make LocalTransport treat this
    // receive-only subscription as a local send target, and building the sender took host startup down from
    // inside PrepopulateRoutingCache. Answering false here keeps it out of routing entirely.
    protected internal override bool supportsSending => false;

    protected override ISender CreateSender(IWolverineRuntime runtime)
    {
        throw new NotSupportedException(
            $"The Azure Service Bus subscription '{SubscriptionName}' ({Uri}) is a listen-only endpoint. Azure Service Bus subscriptions cannot be sent to directly. Publish to the parent topic '{Topic.TopicName}' instead with ToAzureServiceBusTopic(\"{Topic.TopicName}\"), and the broker will fan the message out to this subscription.");
    }

    public override async ValueTask<bool> CheckAsync()
    {
        var exists = true;

        await Parent.WithManagementClientAsync(async client =>
            exists = exists && await client.SubscriptionExistsAsync(Topic.TopicName, SubscriptionName));

        return exists;
    }

    public override ValueTask TeardownAsync(ILogger logger)
    {
        return new ValueTask(Parent.WithManagementClientAsync(client =>
            client.DeleteSubscriptionAsync(Topic.TopicName, SubscriptionName)));
    }

    public override async ValueTask SetupAsync(ILogger logger)
    {
        await setupInEveryNamespaceAsync(logger);
    }

    /// <summary>
    /// Provisions the subscription in this namespace and every tenant's. True only when this call created it in every
    /// one of them, so it is known to be empty
    /// </summary>
    private async Task<bool> setupInEveryNamespaceAsync(ILogger logger)
    {
        var namespaces = 0;
        var created = 0;

        await Parent.WithManagementClientAsync(async (client, transport) =>
        {
            namespaces++;
            if (await SetupAsync(client, logger, createFirstIn(transport))) created++;
        });

        return namespaces > 0 && created == namespaces;
    }

    internal async ValueTask SetupAsync(ServiceBusAdministrationClient client, ILogger logger)
    {
        await SetupAsync(client, logger, createFirstIn(Parent));
    }

    /// <summary>
    /// Create first only on the emulator, and only when this process just created the topic there, so the subscription
    /// cannot exist yet. Unlike a queue or a topic, a create of a subscription that already exists is not cheap on the
    /// emulator: the 409 takes about a second, the same as an existence check that answers "missing", while one that
    /// answers "present" takes a few milliseconds
    /// </summary>
    private bool createFirstIn(AzureServiceBusTransport transport)
        => transport.TargetsEmulator && Topic.WasCreatedIn(transport);

    /// <summary>
    /// Creates the subscription if it does not exist, or brings an existing one's rules in line with the configuration.
    /// Answers whether this call created it.
    /// </summary>
    /// <param name="createFirst">
    /// Create without checking for existence first, and take "already exists" (409) as the answer. See
    /// <see cref="createFirstIn" /> for when. On the emulator an existence check for a subscription that is not there
    /// takes about a second and a create about 0.1 to 0.25 seconds
    /// </param>
    internal async Task<bool> SetupAsync(ServiceBusAdministrationClient client, ILogger logger, bool createFirst)
    {
        try
        {
            if (Topic.IsExternallyOwned && !(await client.TopicExistsAsync(Topic.TopicName)).Value)
            {
                throw new InvalidOperationException(
                    $"The Azure Service Bus topic '{Topic.TopicName}' is marked as externally owned, so Wolverine will not create it, but it does not exist. Subscription '{SubscriptionName}' cannot be provisioned until the topic's owner creates it.");
            }

            if (createFirst || !(await client.SubscriptionExistsAsync(Topic.TopicName, SubscriptionName)).Value)
            {
                Options.SubscriptionName = SubscriptionName;
                Options.TopicName = Topic.TopicName;

                try
                {
                    await client.CreateSubscriptionAsync(Options, RuleOptions);
                    return true;
                }
                catch (ServiceBusException e) when (createFirst && e.Reason == ServiceBusFailureReason.MessagingEntityAlreadyExists)
                {
                    // It exists, so its rules are reconciled below exactly as when the existence check says so
                }
            }

            // Adjust existing rules to match configuration
            var rules = await client.GetRulesAsync(Topic.TopicName, SubscriptionName).ToListAsync();

            // GH-5682. The configured rule is created when it is missing, before any other rule is deleted below, so
            // the subscription is never left without a rule and receiving nothing
            if (rules.All(x => x.Name != RuleOptions.Name))
            {
                await client.CreateRuleAsync(Topic.TopicName, SubscriptionName, RuleOptions);
            }

            foreach (var rule in rules)
            {
                if (rule.Name == RuleOptions.Name)
                {
                    if (!Equals(rule.Filter, RuleOptions.Filter) || !Equals(rule.Action, RuleOptions.Action))
                    {
                        // Update the rule to match the configuration
                        rule.Filter = RuleOptions.Filter;
                        rule.Action = RuleOptions.Action;

                        await client.UpdateRuleAsync(Topic.TopicName, SubscriptionName, rule);
                    }

                    continue;
                }

                // Unknown rule, delete it
                await client.DeleteRuleAsync(Topic.TopicName, SubscriptionName, rule.Name);
            }

            return false;
        }
        catch (Exception e)
        {
            logger.LogError(e, "Error trying to initialize subscription {Name} to topic {Topic}", SubscriptionName, Topic.TopicName);

            throw;
        }
    }

    public async ValueTask PurgeAsync(ILogger logger)
    {
        await Parent.WithServiceBusClientAsync(async client =>
        {
            try
            {
                if (Options.RequiresSession)
                {
                    await purgeWithSessions(client);
                }
                else
                {
                    await purgeWithoutSessions(client);
                }
            }
            catch (Exception e)
            {
                logger.LogDebug(e, "Error trying to purge Azure Service Bus subscription {SubscriptionName} for topic {TopicName}", SubscriptionName, Topic.TopicName);
            }
        });
    }

    private async Task purgeWithSessions(ServiceBusClient client)
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.CancelAfter(2000);

        var stopwatch = new Stopwatch();
        stopwatch.Start();
        while (stopwatch.ElapsedMilliseconds < 2000)
        {
            var session = await client.AcceptNextSessionAsync(Topic.TopicName, SubscriptionName, cancellationToken: cancellation.Token);

            var messages = await session.ReceiveMessagesAsync(25, 1.Seconds(), cancellation.Token);
            foreach (var message in messages) await session.CompleteMessageAsync(message, cancellation.Token);
            while (messages.Any())
            {
                messages = await session.ReceiveMessagesAsync(25, 1.Seconds(), cancellation.Token);
                foreach (var message in messages) await session.CompleteMessageAsync(message, cancellation.Token);
            }
        }
    }

    private async Task purgeWithoutSessions(ServiceBusClient client)
    {
        var receiver = client.CreateReceiver(Topic.TopicName, SubscriptionName);

        var stopwatch = new Stopwatch();
        stopwatch.Start();
        while (stopwatch.ElapsedMilliseconds < 2000)
        {
            var messages = await receiver.ReceiveMessagesAsync(25, 1.Seconds());
            if (!messages.Any())
            {
                return;
            }

            foreach (var message in messages) await receiver.CompleteMessageAsync(message);
        }
    }

    public async ValueTask<Dictionary<string, string>> GetAttributesAsync()
    {
        var dict = new Dictionary<string, string>
        {
            { "TopicName", Topic.TopicName },
            { "SubscriptionName", SubscriptionName }
        };

        await Parent.WithManagementClientAsync(async client =>
        {
            var props = await client.GetSubscriptionAsync(Topic.TopicName, SubscriptionName);
            dict[nameof(SubscriptionProperties.Status)] = props.Value.Status.ToString();
        });
        
        return dict;
    }

    public override async ValueTask InitializeAsync(ILogger logger)
    {
        if (_hasInitialized)
        {
            return;
        }

        var created = false;
        if (Parent.AutoProvision)
        {
            created = await setupInEveryNamespaceAsync(logger);
        }

        // A subscription created a moment ago is empty, and purging an empty one still waits a second on the receive
        // (two on a session subscription), so a subscription this startup created is not purged
        if (Parent.AutoPurgeAllQueues && !created)
        {
            await PurgeAsync(logger);
        }

        _hasInitialized = true;
    }

    public override bool IsPartitioned { get => Topic.IsPartitioned; }

    internal override bool RequiresSessions => Options.RequiresSession;

    /// <summary>
    /// GH-4051. Declared here rather than inherited from <see cref="AzureServiceBusEndpoint" /> on purpose, so that
    /// <see cref="AzureServiceBusTopic" /> -- which shares that base and is only ever published to -- cannot pick
    /// native acks up by accident.
    ///
    /// <para>
    /// The analysis is the same one that qualifies <see cref="AzureServiceBusQueue" />, and it genuinely does carry
    /// over: a subscription is consumed through an ordinary <c>ServiceBusReceiver</c> built over
    /// (topic, subscription) instead of (queue), settled through the same per-message peek-lock calls, and served by
    /// the same <see cref="BatchedAzureServiceBusListener" />. Nothing about fanning out to several subscriptions
    /// couples their settlement: each subscription gets its own copy of the message with its own lock.
    /// </para>
    /// </summary>
    protected override bool supportsNativeAck => true;

    /// <summary>
    /// GH-4048. A subscription's unsettled delivery expires on the subscription's own <c>LockDuration</c>, exactly
    /// as a queue's does.
    /// </summary>
    protected internal override bool holdsExpiringLease => true;

    internal override TimeSpan LockDuration => Options.LockDuration;

    internal async ValueTask InitializeAsync(ServiceBusAdministrationClient client, ILogger logger)
    {
        if (Parent.AutoProvision)
        {
            await SetupAsync(client, logger);
        }

        if (Parent.AutoPurgeAllQueues)
        {
            await PurgeAsync(logger);
        }
    }

    // Type resolution from the NServiceBus.EnclosedMessageTypes header is not AOT-clean; the reflection and
    // its IL2057 suppression live in NServiceBusInterop.ResolveMessageType, next to the call.
    internal void UseNServiceBusInterop()
    {
        // GH-5244: XML bodies are read too, and sent instead of JSON when the endpoint\'s default serializer is
        // an NServiceBusXmlSerializer
        NServiceBusInterop.UseNServiceBusSerializers(this, new NewtonsoftSerializer(new JsonSerializerSettings()));
        customizeMapping((m, _) =>
        {
            m.MapPropertyToHeader(x => x.ConversationId, "NServiceBus.ConversationId");
            m.MapPropertyToHeader(x => x.SentAt, "NServiceBus.TimeSent");
            m.MapPropertyToHeader(x => x.CorrelationId!, "NServiceBus.CorrelationId");

            var replyAddress = new Lazy<string>(() =>
            {
                var replyEndpoint = Parent.ReplyEndpoint() as AzureServiceBusQueue;
                return replyEndpoint?.QueueName ?? string.Empty;
            });

            void WriteReplyToAddress(Envelope e, ServiceBusMessage props)
            {
                props.ApplicationProperties["NServiceBus.ReplyToAddress"] = replyAddress.Value;
            }

            void ReadReplyUri(Envelope e, ServiceBusReceivedMessage serviceBusReceivedMessage)
            {
                if (serviceBusReceivedMessage.ApplicationProperties.TryGetValue("NServiceBus.ReplyToAddress",
                        out var raw))
                {
                    var queueName = (raw is byte[] b ? Encoding.UTF8.GetString(b) : raw.ToString())!;
                    e.ReplyUri = new Uri($"{Parent.Protocol}://queue/{queueName}");
                }
            }

            m.MapProperty(x => x.ReplyUri!, ReadReplyUri, WriteReplyToAddress);

            // NServiceBus picks its deserializer from the NServiceBus.ContentType header, so stamp it next to
            // the native content type, and prefer it on the way in
            m.MapProperty(x => x.ContentType!, (e, msg) =>
                {
                    e.ContentType = msg.ApplicationProperties.TryGetValue(NServiceBusInterop.ContentTypeHeader, out var raw) && raw != null
                        ? raw is byte[] b ? Encoding.UTF8.GetString(b) : raw.ToString()
                        : msg.ContentType;
                },
                (e, msg) =>
                {
                    msg.ContentType = e.ContentType;
                    if (e.ContentType != null)
                    {
                        msg.ApplicationProperties[NServiceBusInterop.ContentTypeHeader] = e.ContentType;
                    }
                });

            m.MapProperty(x => x.MessageType!, (e, msg) =>
            {
                if (msg.ApplicationProperties.TryGetValue(NServiceBusInterop.EnclosedMessageTypesHeader, out var raw))
                {
                    var header = raw is byte[] b ? Encoding.UTF8.GetString(b) : raw?.ToString();
                    if (NServiceBusInterop.ResolveMessageType(header) is string messageType)
                    {
                        e.MessageType = messageType;
                    }
                }
            },
                (e, msg) =>
            {
                msg.ApplicationProperties[NServiceBusInterop.EnclosedMessageTypesHeader] = e.Message!.GetType().ToMessageTypeName();
            });
        });
    }

    Uri? IMassTransitInteropEndpoint.MassTransitUri()
    {
        return new Uri($"sb://{Parent.HostName}/topic/{Topic.TopicName}/{SubscriptionName}");
    }

    Uri? IMassTransitInteropEndpoint.MassTransitReplyUri()
    {
        return Parent.ReplyEndpoint()!.As<IMassTransitInteropEndpoint>().MassTransitUri();
    }

    Uri? IMassTransitInteropEndpoint.TranslateMassTransitToWolverineUri(Uri uri)
    {
        var lastSegment = uri.Segments.Last();
        return Parent.Queues[lastSegment].Uri;
    }

    internal void UseMassTransitInterop(Action<IMassTransitInterop>? configure = null)
    {
        customizeMapping((m, _) => m.InteropWithMassTransit(configure));
    }
}