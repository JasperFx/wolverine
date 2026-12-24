The third 7.0 release candidate, for CritterWatch 2.0. Everything merged since 7.0.0-rc.2.

**What's in rc.3** (everything merged since rc.2):
- **7.0 milestone (#6062):**
  - `IEventSubscriptionAgent.RebuildIdentityAsync` (#6055)
  - opt-in `TagHttpMetricsWithServiceName()` (#6056)
  - the DCB boundary on the handler's activity (#6054)
  - Example Mapping rules, questions and inferred hints in the Mermaid and EM Spec exports (#6052)
  - a #6024 regression test
- **`write-specs` (#6081):** binds a command's own identity member, and writes examples that can't pass as pending (#6075, #6077).
- **Named brokers (#6060, #6068):**
  - Dead letter queue recovery runs per broker on RabbitMQ, Azure Service Bus and SQS (#6049, #6063, #6066).
  - A Kafka retry-topic failure on a named broker stays on that broker (#6064).
  - Unnamed `TransportCollection.GetOrCreate<T>()` returns the default broker (#6065). **Behaviour change:** an app that registers only a named broker and then calls `UseX()` now gets a separate default broker.
- **Tenant dead letters (#6078):**
  - Recovery drains per-tenant namespaces, vhosts and accounts on ASB, RabbitMQ and SQS (#6070, #6072, #6073).
  - SQS buffered tenant listeners dead-letter into the tenant's own queue (#6080).
- **Fixes:**
  - A second Marten save on a durable inbox is no longer refused (#6053, thanks @svenclaesson).
  - The RabbitMQ resource check uses the declared exchange name (#6071, thanks @santiag00).
- **Dependencies:** JasperFx 3.20.1 (#6076).

