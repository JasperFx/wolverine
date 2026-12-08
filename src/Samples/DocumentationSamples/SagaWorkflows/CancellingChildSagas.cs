using JasperFx;
using Wolverine;
using Wolverine.Persistence.Sagas;

namespace SagaWorkflows.ChildWorkflows.Cancellation;

// GH-5666. The parent and child sagas pattern of the saga docs, with the one thing DeviceRollout leaves out:
// cancelling the children. The parent makes up each child's id, so it can address a child later, and a cancellation
// is just another message to the child. Each child answers with a result message whatever happened to it, so the
// parent's pending set always empties.

#region sample_cancelling_child_sagas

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

#endregion

public static class FirmwareFlasher
{
    public static FirmwareFlashed Handle(FlashFirmware command) => new(command.DeviceUpdateId);

    public static void Handle(FirmwareRolloutFinished _) { }
}
