# UnknownBrokerTenantException

`Wolverine.Transports.Sending.UnknownBrokerTenantException` in the `WolverineFx` package.

A message carried a tenant id that no tenant registered on a broker-per-tenant transport matches. Since Wolverine 7.0 a broker is a trust boundary, so the message was not sent to the default broker or any other tenant's broker. The message names the tenant id, the message type and the endpoint. The `MessageType` and `Endpoint` properties carry the same information.

What happens depends on the direction:

- **Sending.** The message is moved to dead letter storage in the main message store, with this exception as the reason. With no message store, the send throws it instead.
- **Receiving.** A message that reached a tenant-aware listener with an unregistered tenant id in its header is moved to the endpoint's dead letter queue instead of being handled.

Tenant ids match exactly: ordinal, case sensitive, no trimming. The usual causes:

- **The tenant was never registered** with `AddTenant()` on this transport, or not on this node.
- **The tenant id differs in case or spacing** from the registered one.
- **A rolling upgrade from 6.x**, where older nodes still send unknown tenant ids to the default broker.

## What to do

- Register the tenant on the transport, on every node. Or, if you want the 6.x behavior, send a message for an unknown tenant to the default broker:

```cs
opts.UseRabbitMq(new Uri(builder.Configuration.GetConnectionString("main")!))
    // Register every tenant the application sends to or receives from
    .AddTenant("one", "vh1")
    .AddTenant("two", "vh2")

    // Optional: the 6.x behavior for an unknown tenant id
    .TenantIdBehavior(TenantedIdBehavior.FallbackToDefault);
```

`ConfigureMultiTenancy(...)` takes the same setting on Redis and NATS, and `opts.RestoreV6Defaults()` restores it everywhere.

It derives from JasperFx's `UnknownTenantIdException`, so existing `catch (UnknownTenantIdException)` blocks still catch it.

## Related

- [Broker-per-tenant tenancy is strict in 7.0](/guide/migration#broker-per-tenant-tenancy-is-strict-in-7-0)
- [Multi-tenancy with RabbitMQ](/guide/messaging/transports/rabbitmq/multi-tenancy)

<AiSkillCallout covers="Wolverine.Transports.Sending.UnknownBrokerTenantException" />
