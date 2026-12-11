# Multi-Tenancy with Rabbit MQ <Badge type="tip" text="3.4" />

::: tip
For a holistic overview of multi-tenancy across all of Wolverine, see the [Multi-Tenancy Tutorial](/tutorials/multi-tenancy).
For more context on this feature, see the blog post [Message Broker per Tenant with Wolverine](https://jeremydmiller.com/2024/12/02/message-broker-per-tenant-with-wolverine/).
:::

Let's take a trip to the world of IoT where you might very well build a single cloud hosted service that needs
to communicate via Rabbit MQ with devices at your customers sites. You'd preferably like to keep traffic separate
so that one customer never accidentally receives information from another customer. In this case, Wolverine now
lets you register separate Rabbit MQ brokers -- or at least separate virtual hosts within a single Rabbit MQ broker --
for each tenant.

::: info
Definitely see [Multi-Tenancy with Wolverine](/guide/handlers/multi-tenancy) for more information about how
Wolverine tracks the tenant id across messages. 
:::

Let's just jump straight into a simple example of the configuration:

<!-- snippet: sample_configuring_rabbit_mq_for_tenancy -->
<a id='snippet-sample_configuring_rabbit_mq_for_tenancy'></a>
```cs
var builder = Host.CreateApplicationBuilder();

builder.UseWolverine(opts =>
{
    // At this point, you still have to have a *default* broker connection to be used for 
    // messaging. 
    opts.UseRabbitMq(new Uri(builder.Configuration.GetConnectionString("main")!))
        
        // This will be respected across *all* the tenant specific
        // virtual hosts and separate broker connections
        .AutoProvision()

        // This was the 6.x default: an outgoing message with no tenant id, or an
        // unrecognized one, uses the default broker. Since 7.0 the default is
        // DeadLetterUnknownTenants, which dead letters an unrecognized tenant id
        .TenantIdBehavior(TenantedIdBehavior.FallbackToDefault)

        // Or tell Wolverine instead to just quietly ignore messages sent
        // to unrecognized tenant ids
        .TenantIdBehavior(TenantedIdBehavior.IgnoreUnknownTenants)

        // Or be draconian and make Wolverine assert and throw an exception
        // if an outgoing message does not have a tenant id
        .TenantIdBehavior(TenantedIdBehavior.TenantIdRequired)

        // Add specific tenants for separate virtual host names
        // on the same broker as the default connection
        .AddTenant("one", "vh1")
        .AddTenant("two", "vh2")
        .AddTenant("three", "vh3")

        // Or, you can add a broker connection to something completel
        // different for a tenant
        .AddTenant("four", new Uri(builder.Configuration.GetConnectionString("rabbit_four")!));

    // This Wolverine application would be listening to a queue
    // named "incoming" on all virtual hosts and/or tenant specific message
    // brokers
    opts.ListenToRabbitQueue("incoming");

    opts.ListenToRabbitQueue("incoming_global")
        
        // This opts this queue out from being per-tenant, such that
        // there will only be the single "incoming_global" queue for the default
        // broker connection
        .GlobalListener();

    // This sender is tenant aware, so a message sent with a tenant id
    // goes to the "outgoing" queue on that tenant's virtual host
    opts.PublishMessage<Message1>()
        .ToRabbitQueue("outgoing");
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/RabbitMQ/Wolverine.RabbitMQ.Tests/multi_tenancy_through_virtual_hosts.cs#L489-L543' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_configuring_rabbit_mq_for_tenancy' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: warning
Wolverine has no way of creating new virtual hosts in Rabbit MQ for you. You will have to do that manually
through either the Rabbit MQ admin site, the Rabbit MQ HTTP API, or the Rabbit MQ command line. 
:::

::: info
Tenant connections aren't configured in isolation. `AutoProvision()`, the dead letter queue settings from
`CustomizeDeadLetterQueueing()`, and the channel options from `ConfigureChannelCreation()` are all declared
once on the parent and applied to every tenant connection -- including publisher confirms, which you very
likely do want on every virtual host and not just the default one. See
[publisher confirms](/guide/messaging/transports/rabbitmq/performance#publisher-confirms-are-off-by-default)
for why. Virtual host tenants also inherit the parent's cluster nodes, while tenants pointed at a separate
broker with `AddTenant(tenantId, Uri)` bring their own connection settings.
:::

In the code sample above, I'm setting up Rabbit MQ to "know" that there are four specific tenants identified as
"one", "two", "three", and "four". I've also told Wolverine how to connect to Rabbit MQ separately for each 
known tenant id. 

At runtime, if we send a message like so:

<!-- snippet: sample_send_message_to_specific_tenant -->
<a id='snippet-sample_send_message_to_specific_tenant'></a>
```cs
public static async Task send_message_to_specific_tenant(IMessageBus bus)
{
    // Send a message tagged to a specific tenant id
    await bus.PublishAsync(new Message1(), new DeliveryOptions { TenantId = "two" });
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/RabbitMQ/Wolverine.RabbitMQ.Tests/multi_tenancy_through_virtual_hosts.cs#L548-L555' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_send_message_to_specific_tenant' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

In the case above, in the Wolverine internals, it:

1. Routes the message to a Rabbit MQ queue named "outgoing"
2. Within the sender for that queue, Wolverine sees that `TenantId == "two"`, so it sends the message to the "outgoing" queue
   on the "vh2" virtual host

Likewise, see the listening set up against the "incoming" queue above. At runtime, this Wolverine application will be
listening to a queue named "incoming" on the default Rabbit MQ broker and a separate queue named "incoming" on the separate
virtual hosts or brokers for the known tenants. When a message is received at any of these queues, it's tagged with the 
`TenantId` that's appropriate for each separate tenant-specific listening endpoint. That helps Wolverine also track
tenant specific operations (with Marten maybe?) and tracks the tenant id across any outgoing messages or responses as well.


### Unknown tenant ids <Badge type="tip" text="7.0" />

`TenantIdBehavior(...)` controls what happens to a message whose tenant id is missing or isn't registered with
`AddTenant()`:

* `DeadLetterUnknownTenants` (the default since 7.0) -- a message with no tenant id goes to the default broker; a message for an unregistered tenant id is moved to dead letter storage and sent nowhere (with no message store, the send throws). A message *received* with a tenant id that no registered tenant matches is dead lettered too, with an [`UnknownBrokerTenantException`](/errors/unknown-broker-tenant-exception).
* `FallbackToDefault` (the 6.x default, restored by `RestoreV6Defaults()`) -- send it to the default broker, and handle a received one as that tenant.
* `TenantIdRequired` -- throw; every message must carry a known tenant id.
* `IgnoreUnknownTenants` -- silently drop the message.

See [Broker-per-tenant tenancy is strict in 7.0](/guide/migration#broker-per-tenant-tenancy-is-strict-in-7-0) in the migration guide. <!-- Jeremy to review -->

If you do not want to use the default virtual host, "/", you should use the UseRabbitMq with the detailed control, so that the initial host is set up as the one you wish to use:

```cs
opts.UseRabbitMq(rabbit =>
    {
        rabbit.HostName = builder.Configuration["rabbitmq_host"];
        rabbit.VirtualHost = builder.Configuration["rabbitmq_virtual_host"];
```

