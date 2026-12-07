# Azure Service Bus Tests

## Prerequisites

These tests run against the [Azure Service Bus Emulator](https://learn.microsoft.com/en-us/azure/service-bus-messaging/overview-emulator), which is started via `docker-compose` alongside the other Wolverine test infrastructure (PostgreSQL, RabbitMQ, Kafka, etc.).

```bash
docker compose up -d
```

This starts two containers for the emulator:

| Service | Image | Purpose | Host Port |
|---------|-------|---------|-----------|
| `asb-sql` | `mcr.microsoft.com/azure-sql-edge` | Backing database for the emulator | (internal only) |
| `asb-emulator` | `mcr.microsoft.com/azure-messaging/servicebus-emulator:latest` | The emulator itself | **5673** (AMQP), **5300** (HTTP management) |

Port 5673 is used instead of the default 5672 to avoid conflicting with the RabbitMQ container.

## Dual Connection Strings

The emulator exposes two separate endpoints:

- **AMQP (port 5673)** -- Used by `ServiceBusClient` for sending and receiving messages
- **HTTP (port 5300)** -- Used by `ServiceBusAdministrationClient` for managing queues, topics, and subscriptions

Because of this, `AzureServiceBusTransport` has a `ManagementConnectionString` property that allows the administration client to target the HTTP endpoint independently. The test helper `UseAzureServiceBusTesting()` configures both automatically.

## Emulator Configuration

The emulator config lives at `docker/asb/Config.json` and defines a single namespace (`sbemulatorns`). Queues, topics, and subscriptions are created dynamically by the tests via `AutoProvision()`.

## Emulator Limitations

- **50 entity limit** -- The emulator supports a maximum of 50 queues, topics, and subscriptions combined per namespace. Each test class cleans up all entities in its `DisposeAsync` / `AfterDisposeAsync` to stay under this limit.
- **No partitioned entities** -- `EnablePartitioning` is not supported.
- **One namespace per instance** -- Multi-namespace scenarios would require separate emulator containers.

## Running the Tests

```bash
# Single target framework for faster runs
dotnet test --project src/Transports/Azure/Wolverine.AzureServiceBus.Tests/Wolverine.AzureServiceBus.Tests.csproj \
  --framework net10.0

# Run a specific test class
dotnet test --project src/Transports/Azure/Wolverine.AzureServiceBus.Tests/Wolverine.AzureServiceBus.Tests.csproj \
  --framework net10.0 \
  --filter "FullyQualifiedName~end_to_end"
```

## Test Cleanup Pattern

Tests run serially (see `NoParallelization.cs`). To stay within the 50 entity limit, every test class deletes all emulator objects after it finishes:

- **Compliance fixtures** override `AfterDisposeAsync()` in the base `TransportComplianceFixture`
- **Leader election tests** override `AfterDisposeAsync()` in `LeadershipElectionCompliance`
- **Other test classes** implement `IAsyncLifetime` and call `AzureServiceBusTesting.DeleteAllEmulatorObjectsAsync()` in `DisposeAsync`

## Writing New Tests

Use the `UseAzureServiceBusTesting()` extension method to configure a Wolverine host for the emulator:

```csharp
var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.UseAzureServiceBusTesting()
            .AutoProvision()
            .AutoPurgeOnStartup();

        opts.ListenToAzureServiceBusQueue("my-queue");
        opts.PublishMessage<MyMessage>().ToAzureServiceBusQueue("my-queue");
    }).StartAsync();
```

Make sure your test class cleans up emulator objects on disposal to avoid hitting the 50 entity limit for subsequent test classes:

```csharp
public class my_tests : IAsyncLifetime
{
    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => AzureServiceBusTesting.DeleteAllEmulatorObjectsAsync();

    // tests...
}
```

Avoid defining message record types as nested classes inside test classes. C# nested types have `+` in their CLR name (e.g. `my_tests+MyMessage`), and Azure Service Bus rejects `+` in entity names.

## Verifying against real Azure

The emulator (2.0.1) takes a cancelled scheduled message off the queue but still delivers it when its time comes, so
the emulator tests for `EnableNativeScheduledCancellation()` (GH-3475, `native_scheduled_cancellation_3475.cs`) can
only check that a cancelled message left the queue. `native_scheduled_cancellation_against_real_azure.cs` checks that
it is never delivered, against a real Azure Service Bus namespace.

Every case skips, with the reason, unless `WOLVERINE_ASB_REAL_CONNECTION` is set, so it never runs in CI or the local
gate. Set the variables in your own terminal first:

| Variable | What it is |
|----------|------------|
| `WOLVERINE_ASB_REAL_CONNECTION` | Required. Connection string of a real namespace with **Manage** rights: the cases create their own queues and delete them |
| `WOLVERINE_ASB_REAL_TENANT_CONNECTION` | Optional. A second namespace, used as a tenant's own namespace (`AddTenantByConnectionString()`). Without it, case 6 skips |
| `WOLVERINE_ASB_REAL_LEAD_SECONDS` | Optional. How far out the messages are scheduled: 60 by default, 30 at the least |

The handle table (`wolverine_native_scheduled`) lives in the docker-compose PostgreSQL on port 5433
(`docker compose up -d postgresql`), in a schema of each case's own that is dropped afterwards. Each case names its
queue `wvnsc-{utc timestamp}-{random}-q` and deletes it afterwards, also when the case fails. Queues with that prefix
that are more than two hours old, left behind by a run that was killed, are deleted at the start of each case. Only
queues are used, no topics.

```bash
docker compose up -d postgresql

export WOLVERINE_ASB_REAL_CONNECTION='Endpoint=sb://<namespace>.servicebus.windows.net/;SharedAccessKeyName=<policy>;SharedAccessKey=<key>'
# optional, case 6
export WOLVERINE_ASB_REAL_TENANT_CONNECTION='Endpoint=sb://<other-namespace>.servicebus.windows.net/;SharedAccessKeyName=<policy>;SharedAccessKey=<key>'

dotnet test --project src/Transports/Azure/Wolverine.AzureServiceBus.Tests -f net10.0 --filter-class "*native_scheduled_cancellation_against_real_azure*" --show-live-output on
```

`--show-live-output on` prints each case's timeline as it runs: what was scheduled for when, the sequence numbers kept
in `wolverine_native_scheduled`, what Azure Service Bus holds as scheduled before and after the cancel, and when each
message arrived.

Every case that proves non-delivery also schedules a control message for the same time, in the same queue, and never
cancels it. The control has to arrive, which proves the listener works and the wait was long enough, and the cancelled
message must still not have arrived 15 seconds later.

| # | Case | What it proves | Time (default lead) |
|---|------|----------------|---------------------|
| 1 | `a_cancelled_message_is_never_delivered` | Cancelled by id with `CancelScheduledAsync`, the answer is `Cancelled`, it leaves the queue, and it is never delivered | ~85s |
| 2 | `a_rescheduled_message_is_delivered_once_at_the_new_time` | Rescheduled 30s later with `RescheduleScheduledAsync`, it is not delivered at the original time, and is delivered once, near the new time, as the same envelope | ~85s |
| 3 | `cancelling_a_group_cancels_only_that_group` | `CancelScheduledGroupAsync` cancels the three messages of one `GroupId`, none of them arrive, and a message in another group still does | ~85s |
| 4 | `another_node_cancels_it` | Node A schedules, node B (same PostgreSQL store and namespace, never saw the message) cancels it with the sequence number from `wolverine_native_scheduled`, and it is never delivered | ~90s |
| 5 | `the_same_service_cancels_it_after_a_restart` | Schedule, stop the host, start a new one, cancel with the sequence number from `wolverine_native_scheduled`, and it is never delivered | ~90s |
| 6 | `a_tenants_message_is_cancelled_in_the_tenants_namespace` | A tenant's message is scheduled in the tenant's namespace and not the main one, is cancelled there, and is never delivered | ~85s |
| 7 | `the_listing_shows_natively_scheduled_messages_until_they_are_cancelled` | `QueryScheduledAsync` lists the messages with `Source = Native` and `IsCancellable = true`, and doesn't list them after the cancel | ~15s |

The class takes about 7 minutes, 8 to 9 with the tenant namespace, almost all of it waiting for scheduled times.
`WOLVERINE_ASB_REAL_LEAD_SECONDS=30` brings that down to about 5. When a case fails, the message says what was seen: a
cancelled message that arrived anyway names the time it arrived, and a control that never arrived means the run proved
nothing either way.
