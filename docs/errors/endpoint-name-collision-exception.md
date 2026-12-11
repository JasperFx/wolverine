# EndpointNameCollisionException <Badge type="tip" text="7.0" />

`Wolverine.Configuration.EndpointNameCollisionException` in the `WolverineFx` package.

<!-- Jeremy to review -->
Two endpoints configured on one transport have names that differ only in case, such as an SQS queue `Orders` and
another one `orders`. Wolverine identifies every endpoint by its `Uri`, and `System.Uri` lower cases the host part,
where several transports carry the queue or topic name. On a transport whose names are case-sensitive, the pair would
share one identity, and a message meant for one could go to the other. Wolverine checks for this while it starts, and
refuses to start rather than conflate the two. The message names each pair of endpoints and the transport.

It only applies to transports whose entity names are case-sensitive **and** carried in the `Uri` host: Amazon SQS and
SNS, NServiceBus or MassTransit over PostgreSQL, and shared memory. Transports that fold names to one case, or keep
the name in the `Uri` path, allow such names.

## What to do

- Rename one of the two endpoints so the names differ by more than case. Using the same name twice is fine, and
  configures one endpoint.
- Look for two places in your configuration (or a routing convention and an explicit listener) that spell the same
  queue or topic differently.
- If you wrote a custom transport whose entity names are case-insensitive, override `EndpointNamesAreCaseSensitive` on
  your `TransportBase<T>` subclass to return `false`.

## Related

- [Endpoint Names That Differ Only in Case](/guide/messaging/transports/#endpoint-names-that-differ-only-in-case)

<AiSkillCallout covers="Wolverine.Configuration.EndpointNameCollisionException" />
