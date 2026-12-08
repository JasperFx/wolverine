using System.Collections.Concurrent;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Persistence.Sagas;
using Wolverine.Tracking;
using Xunit;

namespace CoreTests.Persistence.Sagas.ChildSagas5669;

/// <summary>Package storage and the channel to the devices, in memory</summary>
public class DevicePortal
{
    public ConcurrentBag<string> BrokenDevices { get; } = [];
}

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

// SPIKE GH-5669: the sample's two tests, plus the cancellation cascade, on in-memory saga storage
public class child_sagas_5669 : IAsyncLifetime
{
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<DeviceRollout>()
                    .IncludeType<DeviceProvisioning>()
                    .IncludeType(typeof(DevicePortalHandler));

                opts.Services.AddSingleton<DevicePortal>();
                opts.OnException<Exception>().RetryTimes(2);
            }).StartAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private DevicePortal Portal => _host.Services.GetRequiredService<DevicePortal>();
    private InMemorySagaPersistor Sagas => _host.Services.GetRequiredService<InMemorySagaPersistor>();

    private Task<ITrackedSession> run(object message) =>
        _host.TrackActivity().DoNotAssertOnExceptionsDetected().Timeout(30.Seconds()).InvokeMessageAndWaitAsync(message);

    private static string[] devices(int count) => Enumerable.Range(1, count).Select(_ => $"dev-{Guid.NewGuid():N}").ToArray();

    [Fact]
    public async Task the_rollout_finishes_when_every_child_has_reported_back()
    {
        var ids = devices(3);
        var rolloutId = Guid.NewGuid();

        var started = await run(new RollOutDevices(rolloutId, ids));

        var packages = started.Executed.MessagesOf<SendPackageUrlToDevice>().ToArray();
        packages.Select(x => x.DeviceId).Order().ShouldBe(ids.Order());

        // Wolverine keeps the parent's pending set, and each child knows its parent
        Sagas.Load<DeviceRollout>(rolloutId)!.RunningChildren!.Count.ShouldBe(3);
        var child = Sagas.Load<DeviceProvisioning>(packages[0].DeviceProvisioningId)!;
        child.ParentSaga.ShouldBe(new SagaParentLink(rolloutId.ToString(), typeof(DeviceRollout).FullName!));

        await run(new DownloadAcknowledged(packages[0].DeviceProvisioningId));
        await run(new DownloadAcknowledged(packages[1].DeviceProvisioningId));
        Sagas.Load<DeviceRollout>(rolloutId)!.RunningChildren!.Single().Id
            .ShouldBe(packages[2].DeviceProvisioningId.ToString());

        // The third never acknowledges: an hour later its child gives up, and the parent finishes
        var timedOut = await started.PlayScheduledMessagesAsync(30.Seconds());

        var failed = timedOut.Executed.SingleMessage<ChildSagaFailed<DeviceProvisioning>>();
        failed.Reason.ShouldBe("The device never acknowledged the download");

        var completed = timedOut.Executed.SingleMessage<RolloutCompleted>();
        completed.Provisioned.Order().ShouldBe(new[] { packages[0].DeviceId, packages[1].DeviceId }.Order());
        completed.Failed.ShouldBe([packages[2].DeviceId]);
        Sagas.Load<DeviceRollout>(rolloutId).ShouldBeNull();
    }

    [Fact]
    public async Task a_child_that_fails_and_compensates_is_a_failure_for_the_parent()
    {
        var ids = devices(2);
        Portal.BrokenDevices.Add(ids[1]);
        var rolloutId = Guid.NewGuid();

        var started = await run(new RollOutDevices(rolloutId, ids));
        started.MovedToErrorQueue.SingleMessage<CreateInstallationPackage>().DeviceId.ShouldBe(ids[1]);
        started.Executed.SingleMessage<ChildSagaFailed<DeviceProvisioning>>().Reason!.ShouldContain("No installation package");

        var package = started.Executed.SingleMessage<SendPackageUrlToDevice>();
        var finished = await run(new DownloadAcknowledged(package.DeviceProvisioningId));

        finished.Executed.SingleMessage<ChildSagaCompleted<DeviceProvisioning>>().Child.DeviceId.ShouldBe(ids[0]);
        var completed = finished.Executed.SingleMessage<RolloutCompleted>();
        completed.Provisioned.ShouldBe([ids[0]]);
        completed.Failed.ShouldBe([ids[1]]);
    }

    [Fact]
    public async Task a_duplicate_report_is_skipped()
    {
        var ids = devices(2);
        var rolloutId = Guid.NewGuid();

        var started = await run(new RollOutDevices(rolloutId, ids));
        var package = started.Executed.MessagesOf<SendPackageUrlToDevice>().First();
        var finished = await run(new DownloadAcknowledged(package.DeviceProvisioningId));
        var report = finished.Executed.SingleMessage<ChildSagaCompleted<DeviceProvisioning>>();

        // The same report again, as an at-least-once transport might deliver it
        await _host.TrackActivity().SendMessageAndWaitAsync(report, new DeliveryOptions { SagaId = rolloutId.ToString() });

        var rollout = Sagas.Load<DeviceRollout>(rolloutId)!;
        rollout.Provisioned.ShouldBe([package.DeviceId]);
        rollout.RunningChildren!.Count.ShouldBe(1);
    }

    [Fact]
    public async Task cancelling_the_parent_cancels_the_running_children()
    {
        var ids = devices(3);
        var rolloutId = Guid.NewGuid();

        var started = await run(new RollOutDevices(rolloutId, ids));
        var packages = started.Executed.MessagesOf<SendPackageUrlToDevice>().ToArray();
        await run(new DownloadAcknowledged(packages[0].DeviceProvisioningId));

        var cancelled = await run(new CancelRollout(rolloutId));

        // Only the two still running are cancelled, and they simply complete: no Handle(CancelChildSaga<T>)
        cancelled.Executed.MessagesOf<CancelChildSaga<DeviceProvisioning>>().Count().ShouldBe(2);
        cancelled.Executed.MessagesOf<ChildSagaReport>().ShouldBeEmpty();

        Sagas.Load<DeviceRollout>(rolloutId).ShouldBeNull();
        foreach (var package in packages) Sagas.Load<DeviceProvisioning>(package.DeviceProvisioningId).ShouldBeNull();
    }
}
