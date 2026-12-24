Wolverine 6.65.1 is a patch release on the 6.x maintenance line (the `6.0` branch). It carries four fixes that merged after 6.65.0 was published. None of them is a breaking change.

## Transports

- **Claim check and encryption headers** (#5889): an outgoing envelope is now serialized before its headers are mapped.
  - **The bug:** a claim-check token or an encryption key id is only added to the headers when the body is serialized. Several non-durable senders mapped the headers before that happened, so the header never reached the broker. An auto-offloaded body arrived empty, and the receiver failed with a `JsonException`.
  - **Affected senders:** RabbitMQ, inline Azure Service Bus, NATS, Pulsar, inline Redis and inline GCP Pub/Sub.
  - **Unchanged:** durable endpoints and batched senders already serialized first.
  - **Thanks** to @YvesBandi for the report and the diagnosis.

## Durability and persistence

- **#5840**: a running node can deregister a removed tenant's message store. Its durability agent and its database queue listeners stop, and nothing starts again through that store. A PostgreSQL queue listener also now waits for its scheduled-message worker when it stops, so the worker can no longer use a tenant's data source after the tenant is removed.

## HTTP

- **#5890**: a member of an `[AsParameters]` type's `[FromBody]` body can be audited. Thanks to @uniquelau for the fix.
- **#5892**: a synchronous endpoint whose `[AsParameters]` type has a `[FromBody]` constructor parameter now generates an async handler. The generated handler used to await the body read without being async, so it didn't compile. Thanks to @uniquelau for the report.

Full list of 6.0 pull requests since 6.65.0: #5887, #5895, #5896, #5899, #5900.
