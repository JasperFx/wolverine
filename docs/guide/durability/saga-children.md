# Parent and Child Sagas <Badge type="tip" text="7.2" />

<!-- Jeremy to review -->
Sometimes one workflow starts other workflows and waits for their results. A rollout provisions every device, but
provisioning one device is a workflow in its own right. Temporal calls these child workflows, and Durable Functions
calls them sub-orchestrations. In Wolverine, the parent and each child are ordinary [sagas](/guide/durability/sagas),
and Wolverine keeps the links between them:

* The parent starts a child with `StartChild<TChild>(message)`.
* When the child completes, Wolverine sends the parent `ChildSagaCompleted<TChild>` or `ChildSagaFailed<TChild>`. The
  report carries the child's final state.
* The parent can cancel the children it still has running, and a parent that completes cancels them anyway.

You don't need a parent id on any message, a result message per outcome, or a set of pending children of your own.
Wolverine keeps all of that in each saga's own state, so nothing changes in your database schema. An
[event-sourced saga](/guide/durability/event-sourced-sagas) keeps it as events of Wolverine's own in its stream, and
can be a parent or a child of a document saga too: see
[event-sourced parents and children](#event-sourced-parents-and-children).

## Starting child sagas

Here's the parent from Durable Functions' sub-orchestrations sample, rebuilt as a saga:

<!-- snippet: sample_parent_saga_starting_children -->
<a id='snippet-sample_parent_saga_starting_children'></a>
```cs
public record RollOutDevices(Guid DeviceRolloutId, string[] DeviceIds);
public record RolloutCompleted(Guid RolloutId, string[] Provisioned, string[] Failed);

// The parent: start a child saga per device, then wait for all of them
public class DeviceRollout : Saga
{
    public Guid Id { get; set; }

    public List<string> Provisioned { get; set; } = [];
    public List<string> Failed { get; set; } = [];

    public static (DeviceRollout, OutgoingMessages) Start(RollOutDevices command)
    {
        var rollout = new DeviceRollout { Id = command.DeviceRolloutId };

        // StartChild() wraps each child's starting message. Wolverine sends it with the parent's identity,
        // and remembers that the rollout is waiting for that child
        var children = new OutgoingMessages();
        children.AddRange(command.DeviceIds.Select(device =>
            rollout.StartChild<DeviceProvisioning>(new ProvisionDevice(Guid.NewGuid(), device))));

        return (rollout, children);
    }

    // Each child reports back exactly once, with its final state
    public RolloutCompleted? Handle(ChildSagaCompleted<DeviceProvisioning> child)
    {
        Provisioned.Add(child.Child.DeviceId);
        return completeWhenAllAreBack();
    }

    public RolloutCompleted? Handle(ChildSagaFailed<DeviceProvisioning> child)
    {
        Failed.Add(child.Child.DeviceId);
        return completeWhenAllAreBack();
    }

    private RolloutCompleted? completeWhenAllAreBack()
    {
        // Wolverine keeps the set of running children for you
        if (HasRunningChildren()) return null;

        MarkCompleted();
        return new RolloutCompleted(Id, [..Provisioned], [..Failed]);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaWorkflows/ChildSagas.cs#L10-L59' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_parent_saga_starting_children' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`StartChild<TChild>(message)` takes one of the child saga's starting messages, the message its `Start` method takes. It
returns a `ChildSagaStart`. Return that from the parent's handler, or add it to an `OutgoingMessages`, as you would any
other cascading message. Wolverine then:

* adds the child to the parent's running children, saved with the parent's state, and
* sends the starting message with the parent's identity in its envelope headers. The child keeps that link in its own
  state when it starts.

Two rules apply:

* **The starting message carries the child's id.** The parent has to know which children it's waiting for, so the
  child's saga id must be on its starting message, found by the usual
  [saga identity rules](/guide/durability/sagas#saga-message-identity). Make the id up in the parent, as
  `Guid.NewGuid()` does above. `StartChild()` throws an `InvalidOperationException` for a message without one.
* **The parent has its own id first.** Set the parent's id before it starts any children, as `Start` does above.

## The child

The child is an ordinary saga. It doesn't know about its parent, and it has no result messages of its own: how it
completes is its result.

<!-- snippet: sample_child_saga_device_provisioning -->
<a id='snippet-sample_child_saga_device_provisioning'></a>
```cs
public record ProvisionDevice(Guid DeviceProvisioningId, string DeviceId);

public record CreateInstallationPackage(Guid DeviceProvisioningId, string DeviceId);
public record PackageCreated(Guid DeviceProvisioningId, Uri PackageUrl);
public record SendPackageUrlToDevice(Guid DeviceProvisioningId, string DeviceId, Uri PackageUrl);
public record DownloadAcknowledged(Guid DeviceProvisioningId);
public record DownloadTimedOut(Guid DeviceProvisioningId) : TimeoutMessage(1.Hours());

// The child workflow is an ordinary saga. It doesn't know its parent, and has no result messages of its own:
// completing it is the result
public class DeviceProvisioning : CompensatingSaga
{
    public Guid Id { get; set; }
    public string DeviceId { get; set; } = "";

    public static (DeviceProvisioning, CreateInstallationPackage) Start(ProvisionDevice command)
        => (new DeviceProvisioning { Id = command.DeviceProvisioningId, DeviceId = command.DeviceId },
            new CreateInstallationPackage(command.DeviceProvisioningId, command.DeviceId));

    public (SendPackageUrlToDevice, DownloadTimedOut) Handle(PackageCreated created)
        => (new SendPackageUrlToDevice(Id, DeviceId, created.PackageUrl), new DownloadTimedOut(Id));

    // The parent hears ChildSagaCompleted<DeviceProvisioning>
    public void Handle(DownloadAcknowledged _) => MarkCompleted();

    // The parent hears ChildSagaFailed<DeviceProvisioning>, with this reason
    public void Handle(DownloadTimedOut _) => MarkFailed("The device never acknowledged the download");

    // A step that failed for good is a result for the parent too, not an exception that crosses into it
    public void Compensate(CreateInstallationPackage failed, ExceptionInfo ex) => MarkFailed(ex.Message);

    // An acknowledgement after the child already timed out
    public static void NotFound(DownloadAcknowledged _) { }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaWorkflows/ChildSagas.cs#L61-L98' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_child_saga_device_provisioning' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

* `MarkCompleted()` reports `ChildSagaCompleted<TChild>` to the parent.
* `MarkFailed(reason)` completes the child as a failure, and reports `ChildSagaFailed<TChild>` with that reason.
  `MarkFailed()` is on every saga. A saga that isn't anyone's child treats it like `MarkCompleted()`.
* A [`CompensatingSaga`](/guide/durability/sagas#compensating-failed-steps) that completes after a compensation, with
  `Status` of `Compensated` or `CompensationFailed`, reports a failure too. Its reason names the step that failed.

The report goes out from the child's last message, in the same unit of work that deletes, or
[keeps](/guide/durability/sagas#keeping-completed-sagas), the child. With a transactional outbox configured for that
message, the child's completion and its report commit together. Whether to use the durable outbox for these messages
is your call, as for any other saga message.

A child saga type can still be started on its own by sending its starting message without `StartChild()`. That child
has no parent, and its completion reports to nobody.

## Hearing back from children

The parent handles both reports for each child type:

| Message | When | Members |
|---|---|---|
| `ChildSagaCompleted<TChild>` | the child completed | `ChildId`, the child's id as text, and `Child`, its final state |
| `ChildSagaFailed<TChild>` | the child called `MarkFailed()`, or compensated and completed | `ChildId`, `Child`, and `Reason` |

Both derive from `ChildSagaReport`. They're addressed to the parent by the saga id header, so you don't need any member
naming the parent. Wolverine also takes care of three things:

* **The running children.** Before the parent's handler runs, Wolverine removes the reporting child from the parent's
  running children. `HasRunningChildren()` tells the parent whether any child is still running, as
  `completeWhenAllAreBack()` uses it above.
* **Duplicates.** A report for a child the parent isn't waiting for, such as a second delivery of the same report,
  reaches neither the parent's handler nor its storage.
* **A parent that's gone.** A report for a parent that has completed is discarded quietly.

Many children can finish at the same moment, so a parent is a [fan-in](/guide/durability/saga-fan-in). Use what that
page recommends to keep the reports from fighting over the parent's state: make the parent an
[actor](/guide/durability/actors), partition its messages by saga id with `UseInferredMessageGrouping()`, or retry the
optimistic concurrency failures of a [revisioned](/guide/durability/sagas#optimistic-concurrency-with-revisioning) saga.

### Which sagas are parents

Wolverine finds the parent and child saga types from the parent's handlers. A saga that handles
`ChildSagaCompleted<TChild>` and `ChildSagaFailed<TChild>` is a parent of `TChild`. You don't need an attribute or any
registration. Wolverine checks the links when the application starts, and when a child starts:

* A saga that handles only one of the two reports for a child type fails at startup with an `InvalidSagaException`.
  Otherwise it could wait forever for a child that failed.
* `StartChild<TChild>()` from a saga that doesn't handle the reports of `TChild` fails with an `InvalidSagaException`
  when its message goes out.

The parent and child saga types show up in the saga's description, as `ChildSagaTypes` and `ParentSagaTypes` of
`SagaDescriptor`, for `describe` and CritterWatch. Each saga's own parent and running children are in its stored state,
under `SagaLinks`.

## Cancelling children

A parent cancels the children it still has running with `CancelChildren(reason)`:

<!-- snippet: sample_cancelling_child_sagas -->
<a id='snippet-sample_cancelling_child_sagas'></a>
```cs
public record ExportCatalog(Guid CatalogExportId, string[] Regions);
public record CancelCatalogExport(Guid CatalogExportId, string Reason);

public class CatalogExport : Saga
{
    public Guid Id { get; set; }
    public int Exported { get; set; }

    public static (CatalogExport, OutgoingMessages) Start(ExportCatalog command)
    {
        var export = new CatalogExport { Id = command.CatalogExportId };
        var regions = new OutgoingMessages();
        regions.AddRange(command.Regions.Select(region =>
            export.StartChild<RegionExport>(new ExportRegion(Guid.NewGuid(), region))));

        return (export, regions);
    }

    public void Handle(ChildSagaCompleted<RegionExport> region)
    {
        Exported++;
        if (!HasRunningChildren()) MarkCompleted();
    }

    public void Handle(ChildSagaFailed<RegionExport> region) => MarkFailed(region.Reason);

    // Every region still running gets a CancelChildSaga<RegionExport>, and is no longer waited for.
    // Just calling MarkCompleted() would cancel them too
    public OutgoingMessages Handle(CancelCatalogExport command)
    {
        MarkCompleted();
        return CancelChildren(command.Reason);
    }
}

public record ExportRegion(Guid RegionExportId, string Region);
public record RegionExported(Guid RegionExportId);
public record DeleteExportFiles(string Region);

public class RegionExport : Saga
{
    public Guid Id { get; set; }
    public string Region { get; set; } = "";

    public static RegionExport Start(ExportRegion command) => new() { Id = command.RegionExportId, Region = command.Region };

    public void Handle(RegionExported _) => MarkCompleted();

    // Optional: what cancelling means for this child. Without it, a cancelled child simply completes.
    // Either way it does not report back, and any children of its own still running are cancelled in turn
    public DeleteExportFiles Handle(CancelChildSaga<RegionExport> cancel)
    {
        MarkCompleted();
        return new DeleteExportFiles(Region);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaWorkflows/ChildSagas.cs#L110-L169' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_cancelling_child_sagas' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`CancelChildren()` returns an `OutgoingMessages` with a `CancelChildSaga<TChild>` for each running child, and the
parent stops waiting for them. A parent that completes with children still running cancels them too, with no reason.
So `MarkCompleted()` alone is enough when you don't need to say why.

What a cancelled child does:

* If it declares `Handle(CancelChildSaga<TChild>)`, that method decides what cancelling means, like deleting the
  export files above. It usually completes the child.
* If it doesn't, it simply completes.
* Either way, a cancelled child doesn't report back. The parent asked.
* A cancellation for a child that has already completed is discarded quietly.

## Grandchildren

A child can be a parent too. It starts children of its own with `StartChild()` and handles their reports. Reports go
up one generation at a time: a grandchild reports to its parent, which reports to its own parent when it completes.

Cancelling goes down the same way. A cancelled child that completes has children of its own still running, so
Wolverine cancels them, and so on down every generation. A child that fails with `MarkFailed()` cancels its running
children too.

## Where the links live

The links are kept in one member of every saga, `Saga.SagaLinks`, saved with the rest of the saga's state:

| Member | What it holds |
|---|---|
| `SagaLinks.Parent` | A `SagaParentLink(Id, SagaType)` naming the saga that started this one, or null |
| `SagaLinks.Children` | A `ChildSagaLink(Id, SagaType)` for each child this saga started and hasn't heard back from |

`SagaLinks` is null for a saga that has neither. Wolverine writes it, and your code can read it. Saga storage keeps it
as follows:

| Saga storage | Keeps the links |
|---|---|
| Marten, Polecat, Fisher, RavenDB, CosmosDB | Yes, in the saga document |
| Lightweight saga tables (PostgreSQL, SQL Server, MySQL, SQLite) | Yes, in the saga's JSON body |
| In memory | Yes, for as long as the process runs |
| EF Core | Once the saga's mapping calls `MapSagaLinks()`, see below |
| Actors | Yes, through the actor's own storage |
| [Event-sourced sagas](/guide/durability/event-sourced-sagas) | Yes, as Wolverine's own events in the saga's stream, applied to `SagaLinks`. See [below](#event-sourced-parents-and-children) |

Because the links are part of each saga's state, they survive a restart of the application like the rest of it.

### EF Core

Wolverine doesn't own your EF Core model, so add one line to the mapping of each parent and child saga. It keeps the
links as JSON in one text column:

<!-- snippet: sample_mapping_saga_links_with_ef_core -->
<a id='snippet-sample_mapping_saga_links_with_ef_core'></a>
```cs
public class LinkedSagaDbContext : DbContext
{
    public LinkedSagaDbContext(DbContextOptions<LinkedSagaDbContext> options) : base(options)
    {
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<LinkedParentSaga>(map =>
        {
            map.ToTable("LinkedParentSaga", "saga_children");
            map.HasKey(x => x.Id);

            // The children this parent is waiting for
            map.MapSagaLinks();
        });

        modelBuilder.Entity<LinkedChildSaga>(map =>
        {
            map.ToTable("LinkedChildSaga", "saga_children");
            map.HasKey(x => x.Id);

            // The parent this child reports to
            map.MapSagaLinks();
        });
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/EfCoreTests/Sagas/saga_children_5669.cs#L12-L40' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_mapping_saga_links_with_ef_core' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Without `MapSagaLinks()`, EF Core doesn't keep the links. A parent forgets which children it's waiting for, and a child
never reports back. Add the column to your migration like any other change to the mapping.

<Badge type="tip" text="7.3" /> Wolverine refuses a linked saga without the mapping with an
[`InvalidSagaException`](/errors/invalid-saga-exception) naming the saga, the `DbContext` and the fix, when it builds the
saga's handlers, rather than letting the workflow stall with no error. Before 7.3 nothing failed.

## Event-sourced parents and children <Badge type="tip" text="7.2" />

An [event-sourced saga](/guide/durability/event-sourced-sagas) can be a parent, a child, or both, with document sagas
or other event-sourced sagas on the other side. Everything above works the same way: `StartChild()`,
`HasRunningChildren()`, `CancelChildren()`, `MarkFailed()`, the two reports and the cancellations. What differs is
where the links live. An event-sourced saga's state comes only from its stream, so the links are events too, events of
Wolverine's own that the `EventSourcedSaga` base type applies to `SagaLinks`:

| Event | Alias in the store | Appended to | When |
|---|---|---|---|
| `SagaChildStarted(ChildId, SagaType)` | `wolverine_saga_child_started` | the parent's stream | after the handler that called `StartChild()` |
| `SagaChildFinished(ChildId, Outcome) { Reason }` | `wolverine_saga_child_finished` | the parent's stream | before the handler of the child's report, with `Outcome` `Completed` or `Failed`; or when the parent cancels the child, with `Outcome` `Cancelled` |
| `SagaParentLinked(ParentId, SagaType)` | `wolverine_saga_parent_linked` | the child's stream | after the child's `Start` |

Wolverine registers them with Marten, Polecat or Fisher along with its other saga events. Because the links are in the
stream, a rebuilt snapshot has them, and the [history and time travel](/guide/durability/event-sourced-sagas#history-and-time-travel)
reads show them as they were at every step: `ReadSagaAtAsync()` at any version returns the children the parent was
still waiting for at that point.

Here's a workflow adapted from the order and shipment workflows of Temporal's
[Order Management System reference application](https://github.com/temporalio/reference-app-orders-go) (see its
[technical description](https://github.com/temporalio/reference-app-orders-go/blob/main/docs/technical-description.md)).
An order is split into fulfillments, each shipped on its own. The order starts one shipment child per fulfillment and
completes when every shipment is delivered or lost. The code is our own; only the shape of the workflow comes from
Temporal's sample. The parent, the order:

<!-- snippet: sample_event_sourced_parent_saga_order -->
<a id='snippet-sample_event_sourced_parent_saga_order'></a>
```cs
public record PlaceOrder(Guid OrderId, string CustomerId, Fulfillment[] Fulfillments);

// One part of an order that ships on its own, from one warehouse
public record Fulfillment(Guid ShipmentId, string Warehouse, string[] Items);

public record CancelOrder(Guid OrderId, string Reason);

// The order's own events
public record OrderPlaced(string CustomerId, int Fulfillments);
public record FulfillmentDelivered(Guid ShipmentId, string Courier);
public record FulfillmentFailed(Guid ShipmentId, string Reason);

// The order is the parent: one Shipment child saga per fulfillment
[WolverineIgnore] // Kept out of the other tests' handler discovery
public class Order : EventSourcedSaga
{
    public Guid Id { get; set; }
    public string CustomerId { get; set; } = "";
    public List<Guid> Delivered { get; set; } = [];
    public List<Guid> Failed { get; set; } = [];

    // Start is static and returns events: the order's state comes only from its stream. StartChild() still needs an
    // order with its id to start the shipments from
    public static (OrderPlaced, OutgoingMessages) Start(PlaceOrder command)
    {
        var order = new Order { Id = command.OrderId };

        var shipments = new OutgoingMessages();
        shipments.AddRange(command.Fulfillments.Select(f =>
            order.StartChild<Shipment>(new RequestShipment(f.ShipmentId, f.Warehouse, f.Items))));

        // Wolverine appends a wolverine_saga_child_started event per shipment after this one
        return (new OrderPlaced(command.CustomerId, command.Fulfillments.Length), shipments);
    }

    public void Apply(OrderPlaced e) => CustomerId = e.CustomerId;
    public void Apply(FulfillmentDelivered e) => Delivered.Add(e.ShipmentId);
    public void Apply(FulfillmentFailed e) => Failed.Add(e.ShipmentId);

    // child.Child is the shipment's final state, with the events of its last message applied
    public FulfillmentDelivered Handle(ChildSagaCompleted<Shipment> child)
    {
        completeWhenEveryShipmentIsBack();
        return new FulfillmentDelivered(child.Child.Id, child.Child.Courier!);
    }

    // A lost shipment fails its fulfillment, not the whole order
    public FulfillmentFailed Handle(ChildSagaFailed<Shipment> child)
    {
        completeWhenEveryShipmentIsBack();
        return new FulfillmentFailed(child.Child.Id, child.Reason ?? "unknown");
    }

    // Every shipment still on its way is cancelled
    public OutgoingMessages Handle(CancelOrder command)
    {
        MarkCompleted();
        return CancelChildren(command.Reason);
    }

    private void completeWhenEveryShipmentIsBack()
    {
        // Wolverine removed the reporting shipment from the running children before this handler
        if (!HasRunningChildren()) MarkCompleted();
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/MartenTests/Saga/ChildSagaSample/OrderShipments.cs#L9-L76' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_event_sourced_parent_saga_order' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`Start` is static and returns events, as an event-sourced saga's `Start` does. `StartChild()` is called on an order
that has just its id: Wolverine records the children from the messages that go out, not from that instance, which is
never saved.

The child, the shipment, hears from the courier. In Temporal's sample the shipment also forwards each status change to
the order. Here the order only hears the outcome; a child that needs to tell its parent more along the way can send
it a message of its own, addressed by `SagaLinks.Parent.Id`.

<!-- snippet: sample_event_sourced_child_saga_shipment -->
<a id='snippet-sample_event_sourced_child_saga_shipment'></a>
```cs
public record RequestShipment(Guid ShipmentId, string Warehouse, string[] Items);

// What the courier tells us, and what we ask of it
public record BookCourier(Guid ShipmentId, string Warehouse);
public record CourierBooked(Guid ShipmentId, string Courier);
public record CourierDispatched(Guid ShipmentId);
public record CourierDelivered(Guid ShipmentId);
public record CourierLostPackage(Guid ShipmentId, string Reason);

// The shipment's own events
public record ShipmentRequested(string Warehouse, string[] Items);
public record ShipmentBooked(string Courier);
public record ShipmentDispatched;
public record ShipmentDelivered;
public record ShipmentLost(string Reason);

public enum ShipmentStage
{
    Requested,
    Booked,
    Dispatched,
    Delivered,
    Lost
}

// The shipment is the child. It doesn't know about the order: completing is its result
[WolverineIgnore]
public class Shipment : EventSourcedSaga
{
    public Guid Id { get; set; }
    public string Warehouse { get; set; } = "";
    public string? Courier { get; set; }
    public ShipmentStage Stage { get; set; }

    // Wolverine appends a wolverine_saga_parent_linked event after this one, naming the order. Anything an event-sourced
    // saga returns is an event unless it's in an OutgoingMessages, so the message to the courier goes in one
    public static (ShipmentRequested, OutgoingMessages) Start(RequestShipment command)
        => (new ShipmentRequested(command.Warehouse, command.Items), [new BookCourier(command.ShipmentId, command.Warehouse)]);

    public void Apply(ShipmentRequested e) => Warehouse = e.Warehouse;

    public void Apply(ShipmentBooked e)
    {
        Courier = e.Courier;
        Stage = ShipmentStage.Booked;
    }

    public void Apply(ShipmentDispatched _) => Stage = ShipmentStage.Dispatched;
    public void Apply(ShipmentDelivered _) => Stage = ShipmentStage.Delivered;
    public void Apply(ShipmentLost _) => Stage = ShipmentStage.Lost;

    public ShipmentBooked Handle(CourierBooked message) => new(message.Courier);

    public ShipmentDispatched Handle(CourierDispatched _) => new();

    // The order hears ChildSagaCompleted<Shipment>
    public ShipmentDelivered Handle(CourierDelivered _)
    {
        MarkCompleted();
        return new ShipmentDelivered();
    }

    // The order hears ChildSagaFailed<Shipment>, with this reason
    public ShipmentLost Handle(CourierLostPackage message)
    {
        MarkFailed(message.Reason);
        return new ShipmentLost(message.Reason);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/MartenTests/Saga/ChildSagaSample/OrderShipments.cs#L78-L148' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_event_sourced_child_saga_shipment' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

After one shipment is delivered and the other is lost, the two streams hold these events, the order's and the
shipment's own events among Wolverine's:

<!-- snippet: sample_event_sourced_child_saga_streams -->
<a id='snippet-sample_event_sourced_child_saga_streams'></a>
```cs
(await streamOfAsync<Order>(orderId)).ShouldBe([
    "order_placed",
    "wolverine_saga_child_started",  // the delivered shipment
    "wolverine_saga_child_started",  // the lost shipment
    "wolverine_saga_child_finished", // the delivered shipment reported back...
    "fulfillment_delivered",         // ...and the order's own event about it
    "wolverine_saga_child_finished", // the lost shipment reported its failure
    "fulfillment_failed",
    "wolverine_saga_completed"       // no shipment left running
]);

(await streamOfAsync<Shipment>(delivered)).ShouldBe([
    "shipment_requested",
    "wolverine_saga_parent_linked",  // the order that started it
    "shipment_booked",
    "shipment_dispatched",
    "shipment_delivered",
    "wolverine_saga_completed"       // reported to the order in the same unit of work
]);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/MartenTests/Saga/ChildSagaSample/order_shipments_sample_6731.cs#L80-L100' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_event_sourced_child_saga_streams' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A few things to know:

* **The report carries the child's final state.** A child completes in the handler of its last message, whose events
  aren't saved yet when the report goes out. Wolverine applies them to a copy of the child with the event store's own
  aggregation of the saga, so `child.Child` above is the shipment as its snapshot will be, `Stage` of `Delivered` and
  all. The report still goes out in the same unit of work as the child's events. One caveat: those events have no
  timestamps from the store yet, so `CompletedAt` on the reported copy is the time of the report (the time the store
  gave the unsaved event, or now where it gave none), not the timestamp recorded in the child's stream. Read the
  child's snapshot or history for that.
* **The report is recorded before the parent's own events.** `wolverine_saga_child_finished` is appended before the
  report's handler runs, so the parent's stream reads in order: the child reported back, then what the parent made of
  it.
* **Completing with a `SagaCompleted` event counts.** A child that completes by returning `new SagaCompleted()` among
  its events, instead of calling `MarkCompleted()`, reports to its parent the same way. So does a parent that
  completes either way with children still running: it cancels them, and records a `wolverine_saga_child_finished`
  with `Outcome` `Cancelled` for each one before its `wolverine_saga_completed`.
* **`MarkFailed()` isn't an event.** A failed child's stream ends with `wolverine_saga_completed` like a successful
  one. The failure and its reason are in the report, and in the parent's `wolverine_saga_child_finished` event, with
  `Outcome` `Failed` and the `Reason`.
* **Mixing works both ways.** An event-sourced parent can start document sagas as children, and a document parent can
  start event-sourced children. The event-sourced side keeps its links as events, the document side in its document.

## Testing

Parent and child sagas are tested like any other saga. With a [tracked session](/guide/testing), the reports show up
among the executed messages:

```cs
var session = await host.InvokeMessageAndWaitAsync(new DownloadAcknowledged(provisioningId));

var report = session.Executed.SingleMessage<ChildSagaCompleted<DeviceProvisioning>>();
report.Child.DeviceId.ShouldBe("device-1");
```

To start a test in the middle of a workflow, store a parent and its children with their links already set: a
`SagaLinks` with the children's ids on the parent, and one with the parent's id on each child. Bobcat's `GivenSaga<T>()`
does that through the saga's own storage. For an event-sourced saga, give its stream the link events instead, such as
a `SagaChildStarted` for each child among the parent's `GivenEvents<TSaga>()`, and a `SagaParentLinked` among each
child's.

## API reference

| Member | On | What it does |
|---|---|---|
| `StartChild<TChild>(object message)` | `Saga` (protected) | Starts a child saga with one of its starting messages. Returns a `ChildSagaStart` to cascade |
| `HasRunningChildren()` | `Saga` (protected) | Whether any child this saga started hasn't reported back yet |
| `CancelChildren(string? reason = null)` | `Saga` (protected) | A `CancelChildSaga<TChild>` for each running child, as an `OutgoingMessages` |
| `MarkFailed(string? reason = null)` | `Saga` (protected) | Completes the saga as a failure. A child then reports `ChildSagaFailed<TChild>` |
| `SagaLinks` | `Saga` | The saga's parent and running children |
| `ChildSagaCompleted<TChild>(ChildId, Child)` | message | A child completed |
| `ChildSagaFailed<TChild>(ChildId, Child, Reason)` | message | A child failed |
| `CancelChildSaga<TChild>(Reason)` | message | The parent cancelled the child |
| `MapSagaLinks()` | `EntityTypeBuilder<TSaga>` | EF Core: keeps `SagaLinks` as JSON |
| `SagaDescriptor.ChildSagaTypes` / `ParentSagaTypes` | saga descriptions | The child and parent saga types of a saga type |
| `SagaChildStarted(ChildId, SagaType)` | event | An event-sourced parent started a child (`wolverine_saga_child_started`) |
| `SagaChildFinished(ChildId, Outcome) { Reason }` | event | An event-sourced parent heard back from a child or cancelled it (`wolverine_saga_child_finished`) |
| `ChildSagaOutcome` | enum | `Completed`, `Failed` or `Cancelled`, on `SagaChildFinished` |
| `SagaParentLinked(ParentId, SagaType)` | event | An event-sourced child was started by a parent (`wolverine_saga_parent_linked`) |
