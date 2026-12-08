using JasperFx.Core;
using Wolverine;

namespace CoreTests.Persistence.Sagas.ChildSagas5669;

// SPIKE GH-5669. CritterStackSamples' SagasVsDurableWorkflows/ChildWorkflows (DeviceRollout / DeviceProvisioning),
// rebuilt on StartChild / ChildSagaCompleted / ChildSagaFailed. No parent id on any message, no result message types,
// no pending set

public record RollOutDevices(Guid DeviceRolloutId, string[] DeviceIds);
public record RolloutCompleted(Guid RolloutId, string[] Provisioned, string[] Failed);

// The parent: start a child per device, then wait for all of them
public class DeviceRollout : Saga
{
    public Guid Id { get; set; }

    public List<string> Provisioned { get; set; } = [];
    public List<string> Failed { get; set; } = [];

    public static (DeviceRollout, OutgoingMessages) Start(RollOutDevices command)
    {
        var rollout = new DeviceRollout { Id = command.DeviceRolloutId };
        var children = new OutgoingMessages();
        children.AddRange(command.DeviceIds.Select(device =>
            rollout.StartChild<DeviceProvisioning>(new ProvisionDevice(Guid.NewGuid(), device))));

        return (rollout, children);
    }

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
        if (HasRunningChildren()) return null;

        MarkCompleted();
        return new RolloutCompleted(Id, [..Provisioned], [..Failed]);
    }

    // Not in the hand-written sample: the cancellation cascade
    public OutgoingMessages Handle(CancelRollout _)
    {
        MarkCompleted();
        return CancelChildren("The rollout was cancelled");
    }
}

public record CancelRollout(Guid DeviceRolloutId);

public record ProvisionDevice(Guid DeviceProvisioningId, string DeviceId);

public record CreateInstallationPackage(Guid DeviceProvisioningId, string DeviceId);
public record PackageCreated(Guid DeviceProvisioningId, Uri PackageUrl);

public record SendPackageUrlToDevice(Guid DeviceProvisioningId, string DeviceId, Uri PackageUrl);

public record DownloadAcknowledged(Guid DeviceProvisioningId);
public record DownloadTimedOut(Guid DeviceProvisioningId) : TimeoutMessage(1.Hours());

// The child workflow. It doesn't know its parent: Wolverine does
public class DeviceProvisioning : CompensatingSaga
{
    public Guid Id { get; set; }
    public string DeviceId { get; set; } = "";

    public static (DeviceProvisioning, CreateInstallationPackage) Start(ProvisionDevice command)
        => (new DeviceProvisioning { Id = command.DeviceProvisioningId, DeviceId = command.DeviceId },
            new CreateInstallationPackage(command.DeviceProvisioningId, command.DeviceId));

    public (SendPackageUrlToDevice, DownloadTimedOut) Handle(PackageCreated created)
        => (new SendPackageUrlToDevice(Id, DeviceId, created.PackageUrl), new DownloadTimedOut(Id));

    public void Handle(DownloadAcknowledged _) => MarkCompleted();

    public void Handle(DownloadTimedOut _) => MarkFailed("The device never acknowledged the download");

    // The child failing is a result for the parent, not an exception that crosses into it
    public void Compensate(CreateInstallationPackage failed, ExceptionInfo ex) => MarkFailed(ex.Message);

    // An acknowledgement after the child already timed out
    public static void NotFound(DownloadAcknowledged _) { }
}
