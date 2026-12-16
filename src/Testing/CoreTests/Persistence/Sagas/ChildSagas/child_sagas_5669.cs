using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Configuration.Capabilities;
using Wolverine.ErrorHandling;
using Wolverine.Persistence.Sagas;
using Wolverine.Persistence.Sagas.Children;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Xunit;

namespace CoreTests.Persistence.Sagas.ChildSagas;

// GH-5669: parent and child saga links on in-memory saga storage. Each store's own run is SagaChildrenCompliance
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
                    .IncludeType(typeof(DevicePortalHandler))
                    .IncludeType<Expedition>()
                    .IncludeType<Leg>()
                    .IncludeType<Checkpoint>()
                    .IncludeType(typeof(LegLog));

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
    public void the_parent_and_child_saga_types_are_found_from_the_report_handlers()
    {
        var registry = _host.GetRuntime().Handlers.ChildSagas;

        registry.ParentTypes.ShouldBe([typeof(DeviceRollout), typeof(Expedition), typeof(Leg)], ignoreOrder: true);
        registry.ChildTypes.ShouldBe([typeof(DeviceProvisioning), typeof(Leg), typeof(Checkpoint)], ignoreOrder: true);
        registry.ChildTypesOf(typeof(Leg)).ShouldBe([typeof(Checkpoint)]);
        registry.ParentTypesOf(typeof(Leg)).ShouldBe([typeof(Expedition)]);
    }

    [Fact]
    public void the_saga_description_names_its_parent_and_child_saga_types()
    {
        var graph = _host.GetRuntime().Handlers;
        var leg = SagaDescriptorBuilder.Build(graph, typeof(Leg), null);

        leg.ParentSagaTypes.Select(x => x.FullName).ShouldBe([typeof(Expedition).FullName]);
        leg.ChildSagaTypes.Select(x => x.FullName).ShouldBe([typeof(Checkpoint).FullName]);

        // The parent's cancellation and the children's reports are among the leg's messages
        leg.Messages.Select(x => x.MessageType.FullName).ShouldContain(typeof(CancelChildSaga<Leg>).FullName);
        leg.Messages.Select(x => x.MessageType.FullName).ShouldContain(typeof(ChildSagaCompleted<Checkpoint>).FullName);

        var checkpoint = SagaDescriptorBuilder.Build(graph, typeof(Checkpoint), null);
        checkpoint.ChildSagaTypes.ShouldBeEmpty();
        checkpoint.Messages.Single(x => x.MessageType.FullName == typeof(CancelChildSaga<Checkpoint>).FullName)
            .Role.ShouldBe(SagaRole.Orchestrate);
    }

    [Fact]
    public async Task starting_a_child_links_it_to_its_parent()
    {
        var ids = devices(2);
        var rolloutId = Guid.NewGuid();

        var started = await run(new RollOutDevices(rolloutId, ids));
        var packages = started.Executed.MessagesOf<SendPackageUrlToDevice>().ToArray();
        packages.Select(x => x.DeviceId).Order().ShouldBe(ids.Order());

        var rollout = Sagas.Load<DeviceRollout>(rolloutId)!;
        rollout.SagaLinks!.Parent.ShouldBeNull();
        rollout.SagaLinks.Children.Select(x => x.Id).Order()
            .ShouldBe(packages.Select(x => x.DeviceProvisioningId.ToString()).Order());
        rollout.SagaLinks.Children.ShouldAllBe(x => x.SagaType == typeof(DeviceProvisioning).FullName);

        var child = Sagas.Load<DeviceProvisioning>(packages[0].DeviceProvisioningId)!;
        child.SagaLinks!.Parent.ShouldBe(new SagaParentLink(rolloutId.ToString(), typeof(DeviceRollout).FullName!));
        child.SagaLinks.Children.ShouldBeEmpty();

        // The child's starting message went out with its own saga id and the parent's identity
        var start = started.Sent.Envelopes().Single(x => x.Message is ProvisionDevice p && p.DeviceId == ids[0]);
        start.SagaId.ShouldBe(((ProvisionDevice)start.Message!).DeviceProvisioningId.ToString());
        start.Headers[ChildSagaLinks.ParentIdHeader].ShouldBe(rolloutId.ToString());
        start.Headers[ChildSagaLinks.ParentTypeHeader].ShouldBe(typeof(DeviceRollout).FullName);
    }

    [Fact]
    public async Task the_rollout_finishes_when_every_child_has_reported_back()
    {
        var ids = devices(3);
        var rolloutId = Guid.NewGuid();

        var started = await run(new RollOutDevices(rolloutId, ids));
        var packages = started.Executed.MessagesOf<SendPackageUrlToDevice>().ToArray();

        var first = await run(new DownloadAcknowledged(packages[0].DeviceProvisioningId));
        var report = first.Executed.SingleMessage<ChildSagaCompleted<DeviceProvisioning>>();
        report.ChildId.ShouldBe(packages[0].DeviceProvisioningId.ToString());
        report.Child.DeviceId.ShouldBe(packages[0].DeviceId);
        report.Child.IsCompleted().ShouldBeTrue();

        await run(new DownloadAcknowledged(packages[1].DeviceProvisioningId));
        Sagas.Load<DeviceRollout>(rolloutId)!.SagaLinks!.Children.Single().Id
            .ShouldBe(packages[2].DeviceProvisioningId.ToString());

        // The third never acknowledges: an hour later its child gives up, and the parent finishes
        var timedOut = await started.PlayScheduledMessagesAsync(30.Seconds());

        var failed = timedOut.Executed.SingleMessage<ChildSagaFailed<DeviceProvisioning>>();
        failed.Reason.ShouldBe("The device never acknowledged the download");
        failed.Child.DeviceId.ShouldBe(packages[2].DeviceId);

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
        rollout.SagaLinks!.Children.Count.ShouldBe(1);
    }

    [Fact]
    public async Task a_report_for_a_parent_that_has_gone_is_discarded()
    {
        var child = new DeviceProvisioning { Id = Guid.NewGuid(), DeviceId = "gone" };
        var session = await _host.TrackActivity().DoNotAssertOnExceptionsDetected()
            .SendMessageAndWaitAsync(new ChildSagaCompleted<DeviceProvisioning>(child.Id.ToString(), child),
                new DeliveryOptions { SagaId = Guid.NewGuid().ToString() });

        session.AllExceptions().ShouldBeEmpty();
        session.MovedToErrorQueue.Envelopes().ShouldBeEmpty();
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
        var cancellations = cancelled.Executed.MessagesOf<CancelChildSaga<DeviceProvisioning>>().ToArray();
        cancellations.Length.ShouldBe(2);
        cancellations.ShouldAllBe(x => x.Reason == "The rollout was cancelled");
        cancelled.Executed.MessagesOf<ChildSagaReport>().ShouldBeEmpty();

        Sagas.Load<DeviceRollout>(rolloutId).ShouldBeNull();
        foreach (var package in packages) Sagas.Load<DeviceProvisioning>(package.DeviceProvisioningId).ShouldBeNull();
    }

    [Fact]
    public async Task a_parent_that_completes_with_children_still_running_cancels_them()
    {
        var ids = devices(2);
        var rolloutId = Guid.NewGuid();

        var started = await run(new RollOutDevices(rolloutId, ids));
        var packages = started.Executed.MessagesOf<SendPackageUrlToDevice>().ToArray();

        var abandoned = await run(new AbandonRollout(rolloutId));

        var cancellations = abandoned.Executed.MessagesOf<CancelChildSaga<DeviceProvisioning>>().ToArray();
        cancellations.Length.ShouldBe(2);
        cancellations.ShouldAllBe(x => x.Reason == null);
        abandoned.Executed.MessagesOf<ChildSagaReport>().ShouldBeEmpty();
        foreach (var package in packages) Sagas.Load<DeviceProvisioning>(package.DeviceProvisioningId).ShouldBeNull();
    }

    [Fact]
    public async Task grandchildren_report_to_their_parent_and_the_parent_to_the_grandparent()
    {
        var expeditionId = Guid.NewGuid();
        var started = await run(new StartExpedition(expeditionId, 2, 2));

        var legs = started.Executed.MessagesOf<StartLeg>().Select(x => x.LegId).ToArray();
        var checkpoints = started.Executed.MessagesOf<StartCheckpoint>().Select(x => x.CheckpointId).ToArray();
        legs.Length.ShouldBe(2);
        checkpoints.Length.ShouldBe(4);

        // A leg is a child and a parent
        var leg = Sagas.Load<Leg>(legs[0])!;
        leg.SagaLinks!.Parent!.Id.ShouldBe(expeditionId.ToString());
        leg.SagaLinks.Children.Count.ShouldBe(2);

        var legOf = checkpoints.ToDictionary(x => x, x => Guid.Parse(Sagas.Load<Checkpoint>(x)!.SagaLinks!.Parent!.Id));
        var firstLeg = checkpoints.Where(x => legOf[x] == legs[0]).ToArray();
        var secondLeg = checkpoints.Where(x => legOf[x] == legs[1]).ToArray();

        await run(new ReachCheckpoint(firstLeg[0]));
        var legDone = await run(new ReachCheckpoint(firstLeg[1]));
        legDone.Executed.SingleMessage<ChildSagaCompleted<Leg>>().Child.Reached.ShouldBe(2);

        // One missed checkpoint fails the second leg, and cancels its other checkpoint
        var missed = await run(new MissCheckpoint(secondLeg[0]));
        missed.Executed.SingleMessage<ChildSagaFailed<Leg>>().Reason.ShouldBe($"Missed checkpoint {secondLeg[0]}");
        missed.Executed.SingleMessage<CancelChildSaga<Checkpoint>>();
        Sagas.Load<Checkpoint>(secondLeg[1]).ShouldBeNull();

        var finished = missed.Executed.SingleMessage<ExpeditionFinished>();
        finished.LegsCompleted.ShouldBe(1);
        finished.LegsFailed.ShouldBe(1);
        Sagas.Load<Expedition>(expeditionId).ShouldBeNull();
    }

    [Fact]
    public async Task cancelling_the_grandparent_reaches_the_grandchildren()
    {
        var expeditionId = Guid.NewGuid();
        var started = await run(new StartExpedition(expeditionId, 2, 3));
        var legs = started.Executed.MessagesOf<StartLeg>().Select(x => x.LegId).ToArray();
        var checkpoints = started.Executed.MessagesOf<StartCheckpoint>().Select(x => x.CheckpointId).ToArray();

        await run(new ReachCheckpoint(checkpoints[0]));

        var calledOff = await run(new CallOffExpedition(expeditionId, "Storm"));

        // The legs decide what cancelling means for them, and Wolverine cancels their running checkpoints
        calledOff.Executed.MessagesOf<CancelChildSaga<Leg>>().Count().ShouldBe(2);
        calledOff.Executed.MessagesOf<CancelChildSaga<Checkpoint>>().Count().ShouldBe(5);
        calledOff.Executed.MessagesOf<ChildSagaReport>().ShouldBeEmpty();

        foreach (var leg in legs) LegLog.Cancelled[leg].ShouldBe("Storm");
        foreach (var leg in legs) Sagas.Load<Leg>(leg).ShouldBeNull();
        foreach (var checkpoint in checkpoints) Sagas.Load<Checkpoint>(checkpoint).ShouldBeNull();
    }

    [Fact]
    public async Task a_child_saga_started_on_its_own_reports_to_nobody()
    {
        var id = Guid.NewGuid();
        await run(new StartCheckpoint(id));
        Sagas.Load<Checkpoint>(id)!.SagaLinks.ShouldBeNull();

        var reached = await run(new ReachCheckpoint(id));
        reached.Executed.MessagesOf<ChildSagaReport>().ShouldBeEmpty();
        Sagas.Load<Checkpoint>(id).ShouldBeNull();
    }
}

public class child_saga_validation_5669
{
    private static Task<IHost> hostAsync(params Type[] types) => Host.CreateDefaultBuilder()
        .UseWolverine(opts =>
        {
            var discovery = opts.Discovery.DisableConventionalDiscovery();
            foreach (var type in types) discovery.IncludeType(type);
        }).StartAsync(TestContext.Current.CancellationToken);

    [Fact]
    public async Task a_parent_must_handle_both_reports_of_a_child()
    {
        var ex = await Should.ThrowAsync<InvalidSagaException>(() => hostAsync(typeof(HalfListeningParent), typeof(Checkpoint)));
        ex.Message.ShouldContain("does not handle ChildSagaFailed<Checkpoint>");
    }

    [Fact]
    public async Task a_child_cannot_be_started_by_a_saga_that_does_not_hear_back_from_it()
    {
        using var host = await hostAsync(typeof(DeafParent), typeof(Checkpoint), typeof(Expedition), typeof(Leg),
            typeof(LegLog));

        var ex = await Should.ThrowAsync<InvalidSagaException>(() => host.TrackActivity().DoNotAssertOnExceptionsDetected()
            .InvokeMessageAndWaitAsync(new StartDeafParent(Guid.NewGuid())));

        ex.Message.ShouldContain("does not handle ChildSagaCompleted<Checkpoint> and ChildSagaFailed<Checkpoint>");
    }

    [Fact]
    public void the_child_id_must_be_on_its_starting_message()
    {
        var parent = new DeafParent { Id = Guid.NewGuid() };
        Should.Throw<InvalidOperationException>(() => parent.StartWithoutAnId())
            .Message.ShouldContain("has no saga identity member");
    }

    [Fact]
    public void the_parent_needs_its_own_id_first()
    {
        Should.Throw<InvalidOperationException>(() => new DeafParent().StartCheckpoint())
            .Message.ShouldContain("has no identity yet");
    }
}

public record HalfListeningStart(Guid HalfListeningParentId);

[WolverineIgnore]
public class HalfListeningParent : Saga
{
    public Guid Id { get; set; }

    public static HalfListeningParent Start(HalfListeningStart command) => new() { Id = command.HalfListeningParentId };

    public void Handle(ChildSagaCompleted<Checkpoint> _) { }
}

public record StartDeafParent(Guid DeafParentId);
public record NoIdOnThis(string Name);

[WolverineIgnore]
public class DeafParent : Saga
{
    public Guid Id { get; set; }

    public static (DeafParent, ChildSagaStart) Start(StartDeafParent command)
    {
        var parent = new DeafParent { Id = command.DeafParentId };
        return (parent, parent.StartCheckpoint());
    }

    public ChildSagaStart StartCheckpoint() => StartChild<Checkpoint>(new StartCheckpoint(Guid.NewGuid()));

    public ChildSagaStart StartWithoutAnId() => StartChild<Checkpoint>(new NoIdOnThis("nope"));
}
