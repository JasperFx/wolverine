A 6.x release of transport and persistence fixes, backported from the 7.0 line.

## Fixes

- **Marten:** a second save of a session on a durable inbox is no longer refused as "handled elsewhere" and discarded (#6059, backport of #6053; thanks @svenclaesson, found by @JonasHedinForsberg).
- **RabbitMQ:**
  - Dead letter queue recovery runs per broker. A named broker (`AddNamedRabbitMqBroker`) reads its dead letter queues over its own connection, one failing queue no longer stops recovery for the others, and a failed consumer retries with backoff (#6061, backport of #6060; thanks @RandomTIP for the analysis and design).
  - `resources check` looks up an exchange by the name it was declared with, so a mixed-case exchange is no longer reported as missing, and the default exchange is found (#6074, backport of #6071; thanks @santiag00).
- **Azure Service Bus and Amazon SQS:** dead letter queue recovery runs per broker, as it now does on RabbitMQ (#6069; #6063, #6066).
- **Kafka:** a failure on a named broker under the retry-topic policy is retried on that broker. Before, it was produced to the first broker's cluster and lost (#6069; #6064).
- **Named brokers:** with no name, `TransportCollection.GetOrCreate<T>()` resolves the default broker rather than the first broker registered. Also new: optional broker-name overloads of `ModifyRabbitMqObjects`, `UnBindRabbitMqQueue`, `UnBindRabbitMqExchange` and `ReplayPulsarTopicAsync` (#6069; #6065).
- **Tenant dead letters:**
  - Dead letter queue recovery drains per-tenant Azure Service Bus namespaces, RabbitMQ virtual hosts and SQS accounts or regions, and recovered dead letters carry their `TenantId` (#6079; #6070, #6072, #6073).
  - An SQS buffered tenant-aware listener dead-letters a tenant's message into the tenant's own queue (#6079; #6080).

## Behaviour change

- **Named broker registered first:** an application that registers a named broker first (`AddNamedXBroker(...)`) and then makes an unnamed call (`UseX()`, `ListenToX…`, `ToX…`, `ConfigureX`) now gets a separate **default** broker. Before, that call silently configured, and overwrote, the named broker. If you relied on that by accident, pass the broker name explicitly.
- **SNS:** the default SNS broker now pairs with the default SQS broker, not whichever SQS broker was registered first (#6065).
