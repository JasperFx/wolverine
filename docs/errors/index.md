# Error Reference

Wolverine's own exceptions link to a page here. Each one sets `Exception.HelpLink` to its page, and the last line of its message reads `See https://wolverinefx.io/errors/<name>`. Each page explains what went wrong, the usual causes, and how to fix it.

<!-- Jeremy to review -->
The link stays out of what an API client sees <Badge type="tip" text="7.0" />: the `Detail` of a `ProblemDetails` written by Wolverine.HTTP, and the message of a gRPC status, carry the exception's message without its `See ...` line, while the exception itself and every log line keep it.

## Configuration and startup

- [InvalidListenerConfigurationException](./invalid-listener-configuration-exception)
- [InvalidServiceLocationException](./invalid-service-location-exception)
- [MissingNamedConnectionStringsException](./missing-named-connection-strings-exception)
- [MissingPreBuiltTypesException](./missing-pre-built-types-exception)

## Handlers and code generation

- [AmbiguousHandlerChainException](./ambiguous-handler-chain-exception)
- [ApplyItemException](./apply-item-exception)
- [HandlerInvocationException](./handler-invocation-exception)
- [InvalidEntityLoadUsageException](./invalid-entity-load-usage-exception)
- [InvalidHandlerException](./invalid-handler-exception)
- [RequiredDataMissingException](./required-data-missing-exception)
- [UnknownAggregateException](./unknown-aggregate-exception)

## Messaging and routing

- [IndeterminateRoutesException](./indeterminate-routes-exception)
- [MissingDeduplicationIdException](./missing-deduplication-id-exception)
- [RecurringSchedulePausedException](./recurring-schedule-paused-exception)
- [UnknownPartitionedHandlerTypeException](./unknown-partitioned-handler-type-exception)
- [WolverineRequestReplyException](./wolverine-request-reply-exception)

## HTTP endpoints <Badge type="tip" text="7.2" />

Wolverine.HTTP refuses an endpoint or configuration that cannot work at startup, with one of these. Before 7.2 most
of these refusals threw a plain `InvalidOperationException`, and every type below except
`InvalidHttpErrorPolicyException` (new in 7.2) still derives from it. Some refusals threw something else, so a
`catch` written for the old type no longer matches them:

| Refusal | Before 7.2 | From 7.2 |
| --- | --- | --- |
| A `[FromQuery]` type with more than one public constructor | `ArgumentOutOfRangeException` | `InvalidHttpBindingException` |
| Some `[DeduplicatedWithResponse]` refusals | `NotSupportedException` | `InvalidHttpDeduplicationException` |
| Some union response refusals | `NotSupportedException` | `InvalidUnionResponseException` |


- [InvalidApiVersioningException](./invalid-api-versioning-exception)
- [InvalidHttpBindingException](./invalid-http-binding-exception)
- [InvalidHttpDeduplicationException](./invalid-http-deduplication-exception)
- [InvalidHttpEndpointException](./invalid-http-endpoint-exception)
- [InvalidHttpErrorPolicyException](./invalid-http-error-policy-exception)
- [InvalidOperationStatusEndpointException](./invalid-operation-status-endpoint-exception)
- [InvalidUnionResponseException](./invalid-union-response-exception)
- [InvalidWolverineHttpConfigurationException](./invalid-wolverine-http-configuration-exception)

## Sagas

- [IndeterminateSagaStateIdException](./indeterminate-saga-state-id-exception)
- [InvalidActorException](./invalid-actor-exception)
- [InvalidSagaException](./invalid-saga-exception)
- [LightweightSagaStorageException](./lightweight-saga-storage-exception)
- [SagaConcurrencyException](./saga-concurrency-exception)
- [UnknownSagaException](./unknown-saga-exception)

## Persistence and multi-tenancy

- [AncillaryStoreBrakedException](./ancillary-store-braked-exception)
- [CrossTenantWriteException](./cross-tenant-write-exception)
- [DatabaseBatchCommandException](./database-batch-command-exception)
- [TenantDatabaseBrakedException](./tenant-database-braked-exception)
- [TenantedInboxWriteException](./tenanted-inbox-write-exception)
- [TenantPartitionException](./tenant-partition-exception)
- [UnpartitionedTenantTableException](./unpartitioned-tenant-table-exception)
- [WolverineSchemaException](./wolverine-schema-exception)

## Transports

- [EndpointNameCollisionException](./endpoint-name-collision-exception)
- [InvalidPulsarUriException](./invalid-pulsar-uri-exception)
- [InvalidWolverineSignalROperationException](./invalid-wolverine-signalr-operation-exception)
- [MessageTooLargeException](./message-too-large-exception)
- [SendRejectedException](./send-rejected-exception)
- [SqsMessageTooLargeException](./sqs-message-too-large-exception)
- [UnknownBrokerTenantException](./unknown-broker-tenant-exception)
- [WolverineSnsTransportException](./wolverine-sns-transport-exception)
- [WolverineSqsTransportException](./wolverine-sqs-transport-exception)

## HTTP

- [WolverineRequiredException](./wolverine-required-exception)

## Specifications with Bobcat

- [ProjectionCatchUpTimeoutException](./projection-catch-up-timeout-exception)

Exceptions from the shared JasperFx libraries have their own pages in the JasperFx documentation, for example [ConcurrencyException](https://shared-libs.jasperfx.net/errors/concurrency-exception).
