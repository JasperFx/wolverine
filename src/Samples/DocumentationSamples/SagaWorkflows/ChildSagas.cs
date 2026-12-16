using JasperFx.Core;
using Wolverine;
using Wolverine.Persistence.Sagas;

namespace SagaWorkflows.ChildSagas;

// GH-5669. CritterStackSamples' SagasVsDurableWorkflows/ChildWorkflows (Durable Functions' sub-orchestrations sample)
// on Wolverine's parent and child saga links

#region sample_parent_saga_starting_children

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

#endregion

#region sample_child_saga_device_provisioning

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

#endregion

public static class DevicePortalHandler
{
    public static PackageCreated Handle(CreateInstallationPackage command)
        => new(command.DeviceProvisioningId, new Uri($"https://packages.example.com/{command.DeviceId}"));

    public static void Handle(SendPackageUrlToDevice command) { }

    public static void Handle(RolloutCompleted completed) { }
}

#region sample_cancelling_child_sagas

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

#endregion

public static class ExportFilesHandler
{
    public static void Handle(DeleteExportFiles command) { }
}
