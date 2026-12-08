# Parent and child sagas: draft page for 7.1 (GH-5669)

Pulled out of the #5666 saga docs on 2026-12-08 because all child saga work moved to 7.1 ("Let's bump all work on child
sagas to 7.1"). The samples are on the local branch `docs/gh-5669-parent-child-pattern` in ~/code/wolverine (not
pushed): `src/Samples/DocumentationSamples/SagaWorkflows/{DeviceRollout,DeviceProvisioning,DevicePortal,CancellingChildSagas}.cs`,
copied from CritterStackSamples' SagasVsDurableWorkflows/ChildWorkflows plus a new parent that cancels its children.
They compiled in DocumentationSamples next to the other #5666 samples (the device files need nothing else from that
folder; `FakeExternalSystems.cs` registered `DevicePortal`, and `SagaWorkflowsHost.cs` listed `DeviceProvisioned` /
`DeviceProvisioningFailed` in the fan-in topology). All prose below was marked `<!-- Jeremy to review -->`.

---

## From saga-patterns.md

## Parent and child sagas

<!-- Jeremy to review -->
**When:** one workflow starts other workflows and waits for their results: a rollout that provisions every device,
where provisioning one device is a workflow in its own right. Durable Functions calls these sub-orchestrations, and
Temporal calls them child workflows.

In Wolverine, the parent and the child are each an ordinary saga, and they talk to each other with messages. Here's
the parent from Durable Functions' sub-orchestration sample:

<!-- snippet: sample_parent_saga_device_rollout -->
<a id='snippet-sample_parent_saga_device_rollout'></a>
```cs
public record RollOutDevices(Guid DeviceRolloutId, string[] DeviceIds);

// The child's result, sent to the parent. DeviceRolloutId is how Wolverine finds the parent saga
public record DeviceProvisioned(Guid DeviceRolloutId, string DeviceId);
public record DeviceProvisioningFailed(Guid DeviceRolloutId, string DeviceId, string Reason);

public record RolloutCompleted(Guid RolloutId, string[] Provisioned, string[] Failed);

// The parent: start a child per device, then wait for all of them
public class DeviceRollout : Saga, IRevisioned
{
    public Guid Id { get; set; }

    public List<string> Pending { get; set; } = [];
    public List<string> Provisioned { get; set; } = [];
    public List<string> Failed { get; set; } = [];

    public static (DeviceRollout, OutgoingMessages) Start(RollOutDevices command)
    {
        var rollout = new DeviceRollout { Id = command.DeviceRolloutId, Pending = [..command.DeviceIds] };

        // Starting a child workflow is sending the message that starts the child saga
        var children = new OutgoingMessages();
        children.AddRange(command.DeviceIds.Select(device =>
            new ProvisionDevice(Guid.NewGuid(), command.DeviceRolloutId, device)));

        return (rollout, children);
    }

    public RolloutCompleted? Handle(DeviceProvisioned child)
    {
        if (!Pending.Remove(child.DeviceId)) return null;
        Provisioned.Add(child.DeviceId);
        return completeWhenAllAreBack();
    }

    public RolloutCompleted? Handle(DeviceProvisioningFailed child)
    {
        if (!Pending.Remove(child.DeviceId)) return null;
        Failed.Add(child.DeviceId);
        return completeWhenAllAreBack();
    }

    private RolloutCompleted? completeWhenAllAreBack()
    {
        if (Pending.Count > 0) return null;

        MarkCompleted();
        return new RolloutCompleted(Id, [..Provisioned], [..Failed]);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaWorkflows/DeviceRollout.cs#L17-L69' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_parent_saga_device_rollout' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And the child:

<!-- snippet: sample_child_saga_device_provisioning -->
<a id='snippet-sample_child_saga_device_provisioning'></a>
```cs
// The child workflow
public class DeviceProvisioning : CompensatingSaga, IRevisioned
{
    public Guid Id { get; set; }

    public Guid RolloutId { get; set; }
    public string DeviceId { get; set; } = "";

    public static (DeviceProvisioning, CreateInstallationPackage) Start(ProvisionDevice command)
        => (new DeviceProvisioning { Id = command.DeviceProvisioningId, RolloutId = command.RolloutId, DeviceId = command.DeviceId },
            new CreateInstallationPackage(command.DeviceProvisioningId, command.DeviceId));

    public (SendPackageUrlToDevice, DownloadTimedOut) Handle(PackageCreated created)
        => (new SendPackageUrlToDevice(Id, DeviceId, created.PackageUrl), new DownloadTimedOut(Id));

    // Returning to the parent is just another cascaded message
    public DeviceProvisioned Handle(DownloadAcknowledged _)
    {
        MarkCompleted();
        return new DeviceProvisioned(RolloutId, DeviceId);
    }

    public DeviceProvisioningFailed Handle(DownloadTimedOut _)
    {
        MarkCompleted();
        return new DeviceProvisioningFailed(RolloutId, DeviceId, "The device never acknowledged the download");
    }

    // The child failing is a result for the parent, not an exception that crosses into it
    public DeviceProvisioningFailed Compensate(CreateInstallationPackage failed, ExceptionInfo ex)
    {
        MarkCompleted();
        return new DeviceProvisioningFailed(RolloutId, DeviceId, ex.Message);
    }

    // An acknowledgement after the child already timed out
    public static void NotFound(DownloadAcknowledged _) { }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaWorkflows/DeviceProvisioning.cs#L25-L64' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_child_saga_device_provisioning' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

There are four things to get right:

1. **Carry the parent id.** Starting a child is just sending the message that starts the child saga. That message
   carries the parent's id, the child keeps it, and every result it sends back names the parent. That's how Wolverine
   finds the parent saga again.
2. **A result message per outcome.** The child reports how it ended with a message, never an exception: one for
   success (`DeviceProvisioned`), one for failure (`DeviceProvisioningFailed`), and one for cancellation if children
   can be cancelled. A child's own step failing is caught by its `Compensate` method and turned into the failure
   result, so a child that fails still reports back.
3. **The parent's pending set.** The parent knows which children it's waiting for, removes each one as its result
   arrives, and finishes when none are left. Everything in [the fan-in bookkeeping](/guide/durability/saga-fan-in#the-bookkeeping)
   applies, including keeping the results from fighting over the parent: make the parent an actor, or partition its
   result messages by saga id.
4. **Cancel children by message.** There's no cancellation that flows from a parent to its children by itself. If the
   parent can be cancelled, it has to know each child's id, which is easiest when the parent makes the ids up itself,
   and send each child still pending a cancellation message. The child answers with a result like any other outcome,
   so the parent's pending set still empties:

<!-- snippet: sample_cancelling_child_sagas -->
<a id='snippet-sample_cancelling_child_sagas'></a>
```cs
public record StartFirmwareRollout(Guid FirmwareRolloutId, string Version, string[] DeviceIds);
public record CancelFirmwareRollout(Guid FirmwareRolloutId);

// To the child. Every one carries the child's own id; the first carries the parent's too
public record UpdateDevice(Guid DeviceUpdateId, Guid FirmwareRolloutId, string DeviceId, string Version);
public record FlashFirmware(Guid DeviceUpdateId, string DeviceId, string Version);
public record FirmwareFlashed(Guid DeviceUpdateId);
public record CancelDeviceUpdate(Guid DeviceUpdateId);

// Back to the parent: one result message per outcome, each naming the parent
public record DeviceUpdated(Guid FirmwareRolloutId, Guid DeviceUpdateId);
public record DeviceUpdateFailed(Guid FirmwareRolloutId, Guid DeviceUpdateId, string Reason);
public record DeviceUpdateCancelled(Guid FirmwareRolloutId, Guid DeviceUpdateId);

public record FirmwareRolloutFinished(Guid FirmwareRolloutId, int Updated, int Failed, int Cancelled);

// The parent
public class FirmwareRollout : Saga, IRevisioned
{
    public Guid Id { get; set; }

    // The children that haven't reported back yet: child id to device id
    public Dictionary<Guid, string> Pending { get; set; } = new();

    public int Updated { get; set; }
    public int Failed { get; set; }
    public int Cancelled { get; set; }

    public static (FirmwareRollout, OutgoingMessages) Start(StartFirmwareRollout command)
    {
        var rollout = new FirmwareRollout { Id = command.FirmwareRolloutId };
        var children = new OutgoingMessages();

        foreach (var device in command.DeviceIds)
        {
            // The parent picks the child's id, so it can cancel that child later
            var childId = Guid.NewGuid();
            rollout.Pending[childId] = device;
            children.Add(new UpdateDevice(childId, rollout.Id, device, command.Version));
        }

        if (command.DeviceIds.Length == 0) children.Add(rollout.finishWhenAllAreBack()!);

        return (rollout, children);
    }

    // Cancelling the parent asks every child that's still running to stop. The parent stays open until each
    // one answers, so it never finishes while a child is still flashing a device
    public OutgoingMessages Handle(CancelFirmwareRollout _)
    {
        var cancellations = new OutgoingMessages();
        cancellations.AddRange(Pending.Keys.Select(childId => new CancelDeviceUpdate(childId)));
        return cancellations;
    }

    public FirmwareRolloutFinished? Handle(DeviceUpdated result)
    {
        if (!Pending.Remove(result.DeviceUpdateId)) return null;
        Updated++;
        return finishWhenAllAreBack();
    }

    public FirmwareRolloutFinished? Handle(DeviceUpdateFailed result)
    {
        if (!Pending.Remove(result.DeviceUpdateId)) return null;
        Failed++;
        return finishWhenAllAreBack();
    }

    public FirmwareRolloutFinished? Handle(DeviceUpdateCancelled result)
    {
        if (!Pending.Remove(result.DeviceUpdateId)) return null;
        Cancelled++;
        return finishWhenAllAreBack();
    }

    private FirmwareRolloutFinished? finishWhenAllAreBack()
    {
        if (Pending.Count > 0) return null;

        MarkCompleted();
        return new FirmwareRolloutFinished(Id, Updated, Failed, Cancelled);
    }
}

// The child. A cancellation for a child that already finished, or a reply for one that was cancelled, finds no saga
// and is dropped quietly: the parent already has that child's result
[SagaMissing(SagaMissingBehavior.Discard)]
public class DeviceUpdate : Saga, IRevisioned
{
    public Guid Id { get; set; }
    public Guid FirmwareRolloutId { get; set; }

    public static (DeviceUpdate, FlashFirmware) Start(UpdateDevice command)
        => (new DeviceUpdate { Id = command.DeviceUpdateId, FirmwareRolloutId = command.FirmwareRolloutId },
            new FlashFirmware(command.DeviceUpdateId, command.DeviceId, command.Version));

    public DeviceUpdated Handle(FirmwareFlashed _)
    {
        MarkCompleted();
        return new DeviceUpdated(FirmwareRolloutId, Id);
    }

    public DeviceUpdateCancelled Handle(CancelDeviceUpdate _)
    {
        MarkCompleted();
        return new DeviceUpdateCancelled(FirmwareRolloutId, Id);
    }

    // The flash failed for good: that's a result for the parent, not an exception that crosses into it
    public DeviceUpdateFailed Compensate(FlashFirmware failed, ExceptionInfo ex)
    {
        MarkCompleted();
        return new DeviceUpdateFailed(FirmwareRolloutId, Id, ex.Message);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaWorkflows/CancellingChildSagas.cs#L12-L131' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_cancelling_child_sagas' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`[SagaMissing(SagaMissingBehavior.Discard)]` on the child takes care of the races: a cancellation for a child that
already finished, or the reply to a step of a child that was cancelled, finds no saga and is dropped quietly. The
parent already has that child's result.

The upside of all this plumbing is that each child is a first-class saga: you can query it on its own, start it
without a parent, keep it after it completes, and compensate it on its own. The downside is that it's about three
times the code of a sub-orchestration call, and it's all bookkeeping. Built-in parent and child links that would do
that bookkeeping for you are planned for a later release
([GH-5669](https://github.com/JasperFx/wolverine/issues/5669)); for now, this is a pattern you write by hand.

---

## From saga-tutorial.md

## 6. Child sagas: a device rollout

<!-- Jeremy to review -->
Durable Functions' sub-orchestrations sample provisions a batch of devices, where provisioning one device is a workflow
of its own. In Wolverine the parent and the child are both ordinary sagas. The parent starts a child per device by
sending the message that starts it, and the child reports back with a result message that names the parent:

<!-- snippet: sample_parent_saga_device_rollout -->
<a id='snippet-sample_parent_saga_device_rollout'></a>
```cs
public record RollOutDevices(Guid DeviceRolloutId, string[] DeviceIds);

// The child's result, sent to the parent. DeviceRolloutId is how Wolverine finds the parent saga
public record DeviceProvisioned(Guid DeviceRolloutId, string DeviceId);
public record DeviceProvisioningFailed(Guid DeviceRolloutId, string DeviceId, string Reason);

public record RolloutCompleted(Guid RolloutId, string[] Provisioned, string[] Failed);

// The parent: start a child per device, then wait for all of them
public class DeviceRollout : Saga, IRevisioned
{
    public Guid Id { get; set; }

    public List<string> Pending { get; set; } = [];
    public List<string> Provisioned { get; set; } = [];
    public List<string> Failed { get; set; } = [];

    public static (DeviceRollout, OutgoingMessages) Start(RollOutDevices command)
    {
        var rollout = new DeviceRollout { Id = command.DeviceRolloutId, Pending = [..command.DeviceIds] };

        // Starting a child workflow is sending the message that starts the child saga
        var children = new OutgoingMessages();
        children.AddRange(command.DeviceIds.Select(device =>
            new ProvisionDevice(Guid.NewGuid(), command.DeviceRolloutId, device)));

        return (rollout, children);
    }

    public RolloutCompleted? Handle(DeviceProvisioned child)
    {
        if (!Pending.Remove(child.DeviceId)) return null;
        Provisioned.Add(child.DeviceId);
        return completeWhenAllAreBack();
    }

    public RolloutCompleted? Handle(DeviceProvisioningFailed child)
    {
        if (!Pending.Remove(child.DeviceId)) return null;
        Failed.Add(child.DeviceId);
        return completeWhenAllAreBack();
    }

    private RolloutCompleted? completeWhenAllAreBack()
    {
        if (Pending.Count > 0) return null;

        MarkCompleted();
        return new RolloutCompleted(Id, [..Provisioned], [..Failed]);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaWorkflows/DeviceRollout.cs#L17-L69' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_parent_saga_device_rollout' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- snippet: sample_child_saga_device_provisioning -->
<a id='snippet-sample_child_saga_device_provisioning'></a>
```cs
// The child workflow
public class DeviceProvisioning : CompensatingSaga, IRevisioned
{
    public Guid Id { get; set; }

    public Guid RolloutId { get; set; }
    public string DeviceId { get; set; } = "";

    public static (DeviceProvisioning, CreateInstallationPackage) Start(ProvisionDevice command)
        => (new DeviceProvisioning { Id = command.DeviceProvisioningId, RolloutId = command.RolloutId, DeviceId = command.DeviceId },
            new CreateInstallationPackage(command.DeviceProvisioningId, command.DeviceId));

    public (SendPackageUrlToDevice, DownloadTimedOut) Handle(PackageCreated created)
        => (new SendPackageUrlToDevice(Id, DeviceId, created.PackageUrl), new DownloadTimedOut(Id));

    // Returning to the parent is just another cascaded message
    public DeviceProvisioned Handle(DownloadAcknowledged _)
    {
        MarkCompleted();
        return new DeviceProvisioned(RolloutId, DeviceId);
    }

    public DeviceProvisioningFailed Handle(DownloadTimedOut _)
    {
        MarkCompleted();
        return new DeviceProvisioningFailed(RolloutId, DeviceId, "The device never acknowledged the download");
    }

    // The child failing is a result for the parent, not an exception that crosses into it
    public DeviceProvisioningFailed Compensate(CreateInstallationPackage failed, ExceptionInfo ex)
    {
        MarkCompleted();
        return new DeviceProvisioningFailed(RolloutId, DeviceId, ex.Message);
    }

    // An acknowledgement after the child already timed out
    public static void NotFound(DownloadAcknowledged _) { }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaWorkflows/DeviceProvisioning.cs#L25-L64' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_child_saga_device_provisioning' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

[Parent and child sagas](/guide/durability/saga-patterns#parent-and-child-sagas) covers the pattern, including
cancelling the children.

---

## From sagas-for-workflow-users.md (vocabulary row, samples row, "reads better" bullet)

| Child workflow, sub-orchestration | A second saga, started by a message and reporting back with one ([parent and child sagas](/guide/durability/saga-patterns#parent-and-child-sagas)) |
| [Child workflows](https://github.com/JasperFx/CritterStackSamples/tree/main/SagasVsDurableWorkflows/SagaWorkflows/ChildWorkflows) | Durable Functions' [sub-orchestrations](https://learn.microsoft.com/en-us/azure/durable-task/common/durable-task-sub-orchestrations) | A rollout saga starts a provisioning saga per device and waits for them all |
* **Child workflows.** Calling a sub-orchestration and awaiting it is one line. As sagas, the parent and child need a

* **Child workflows.** Calling a sub-orchestration and awaiting it is one line. As sagas, the parent and child need a
  result message per outcome, a pending set and the parent's id on every message: about three times the code, all of
  it bookkeeping. Built-in parent and child links are planned for a later release
  ([GH-5669](https://github.com/JasperFx/wolverine/issues/5669)).

---

## From saga-fan-in.md (sizing, linked version)

**Split it into child sagas.** Break the work into chunks of a few hundred items each, start a
[child saga](/guide/durability/saga-patterns#parent-and-child-sagas) per chunk, and have the parent wait for the
chunks instead of for the items. The parent's state is now proportional to the number of chunks, and each child is a
small fan-in of its own. Cancelling the whole thing is a message per chunk rather than per item.
