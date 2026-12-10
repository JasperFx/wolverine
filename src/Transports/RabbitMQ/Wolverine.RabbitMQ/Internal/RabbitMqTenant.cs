using JasperFx.Core;
using RabbitMQ.Client;
using Wolverine.Runtime;

namespace Wolverine.RabbitMQ.Internal;

internal class RabbitMqTenant
{
    public RabbitMqTenant(string tenantId, string virtualHostName)
    {
        TenantId = tenantId;
        VirtualHostName = virtualHostName ?? throw new ArgumentNullException(nameof(virtualHostName));
        Transport = new RabbitMqTransport();
    }

    public RabbitMqTenant(string tenantId, RabbitMqTransport transport)
    {
        TenantId = tenantId;
        Transport = transport ?? throw new ArgumentNullException(nameof(transport));
    }

    public string TenantId { get; }
    public RabbitMqTransport Transport { get; private set; }
    public string? VirtualHostName { get; set; }

    public RabbitMqTransport Compile(RabbitMqTransport parent)
    {
        if (VirtualHostName.IsNotEmpty())
        {
            var props = typeof(ConnectionFactory).GetProperties();

            Transport.ConfigureFactory(f =>
            {
                foreach (var prop in props)
                {
                    if (!prop.CanWrite) continue;

                    prop.SetValue(f, prop.GetValue(parent.ConnectionFactory));
                }

                f.VirtualHost = VirtualHostName;
            });

            // Inherit the parent's cluster endpoints so virtual-host tenants
            // share the broker topology declared on the parent transport.
            // Guard against duplicate appends if Compile() runs more than once
            // on the same tenant instance.
            if (Transport.AmqpTcpEndpoints.Count == 0)
            {
                foreach (var ep in parent.AmqpTcpEndpoints)
                {
                    Transport.AmqpTcpEndpoints.Add(ep);
                }
            }
        }

        CloneDeadLetterQueue(parent);
        Transport.UseEnhancedDeadLettering |= parent.UseEnhancedDeadLettering;

        // Channel creation options -- most importantly publisher confirmations and
        // confirmation tracking -- are declared on the parent transport, and there is
        // no public way to reach a tenant's transport to set them separately. Without
        // this, a tenant channel silently publishes without confirms, and a broker
        // refusal is never seen by the durable sending agent.
        Transport.ChannelCreationOptions ??= parent.ChannelCreationOptions;

        // GH-6395: likewise, refreshing expiring credentials is configured on the parent transport only
        Transport.CredentialRefresh.CopyFrom(parent.CredentialRefresh);

        return Transport!;
    }

    private void CloneDeadLetterQueue(RabbitMqTransport parent)
    {
        // Copy the parent dead letter queue configuration to the tenant
        Transport.DeadLetterQueue.Mode = parent.DeadLetterQueue.Mode;
        Transport.DeadLetterQueue.QueueName = parent.DeadLetterQueue.QueueName;
        Transport.DeadLetterQueue.ExchangeName = parent.DeadLetterQueue.ExchangeName;
        Transport.DeadLetterQueue.BindingName = parent.DeadLetterQueue.BindingName;
        Transport.DeadLetterQueue.ConfigureQueue = parent.DeadLetterQueue.ConfigureQueue;
        Transport.DeadLetterQueue.ConfigureExchange = parent.DeadLetterQueue.ConfigureExchange;
        Transport.DeadLetterQueue.KeepOriginalMessage = parent.DeadLetterQueue.KeepOriginalMessage;
        Transport.DeadLetterQueue.ConfigureMessageCopy = parent.DeadLetterQueue.ConfigureMessageCopy;
    }

    public Task ConnectAsync(RabbitMqTransport parent, IWolverineRuntime runtime)
    {
        Compile(parent);
        return Transport.ConnectAsync(runtime).AsTask();
    }
}
