using System.Collections.Concurrent;
using JasperFx.Core;
using Wolverine;
using Wolverine.Attributes;

namespace CoreTests.Persistence.Sagas.ChildSagas;

// GH-5669. CritterStackSamples' SagasVsDurableWorkflows/ChildWorkflows (DeviceRollout / DeviceProvisioning), on
// StartChild / ChildSagaCompleted / ChildSagaFailed: no parent id on any message, no result message types, no pending set

public record RollOutDevices(Guid DeviceRolloutId, string[] DeviceIds);
public record RolloutCompleted(Guid RolloutId, string[] Provisioned, string[] Failed);
public record CancelRollout(Guid DeviceRolloutId);
public record AbandonRollout(Guid DeviceRolloutId);

// The parent: start a child per device, then wait for all of them
[WolverineIgnore]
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

    // Cancel the children that are still running, explicitly
    public OutgoingMessages Handle(CancelRollout _)
    {
        MarkCompleted();
        return CancelChildren("The rollout was cancelled");
    }

    // Completing with children still running cancels them too
    public void Handle(AbandonRollout _) => MarkCompleted();
}

public record ProvisionDevice(Guid DeviceProvisioningId, string DeviceId);

public record CreateInstallationPackage(Guid DeviceProvisioningId, string DeviceId);
public record PackageCreated(Guid DeviceProvisioningId, Uri PackageUrl);

public record SendPackageUrlToDevice(Guid DeviceProvisioningId, string DeviceId, Uri PackageUrl);

public record DownloadAcknowledged(Guid DeviceProvisioningId);
public record DownloadTimedOut(Guid DeviceProvisioningId) : TimeoutMessage(1.Hours());

// The child workflow. It doesn't know its parent: Wolverine does
[WolverineIgnore]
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

/// <summary>Package storage and the channel to the devices, in memory</summary>
[WolverineIgnore]
public class DevicePortal
{
    public ConcurrentBag<string> BrokenDevices { get; } = [];
}

[WolverineIgnore]
public static class DevicePortalHandler
{
    public static PackageCreated Handle(CreateInstallationPackage command, DevicePortal portal)
    {
        if (portal.BrokenDevices.Contains(command.DeviceId))
            throw new InvalidOperationException($"No installation package can be built for {command.DeviceId}");

        return new PackageCreated(command.DeviceProvisioningId, new Uri($"https://packages.example.com/{command.DeviceId}"));
    }

    public static void Handle(SendPackageUrlToDevice command) { }

    public static void Handle(RolloutCompleted completed) { }
}
